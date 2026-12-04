using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using GalaxyCoreCommon;
using GalaxyCoreCommon.InternalMessages;
using GalaxyCoreServer;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Clients;
using NetworkCommon.Messages.Game;
using NetworkCommon.Messages.Units;
using BaProto.Generated;
using BaProto.Wire;
using BaServer.World;
using NetworkCommon.Messages.Clients;
using NetworkCommon.Messages.GameModes;
using NetworkCommon.Messages.Lobby;

namespace BaServer.Room;

// 房间控制器（Skirmish M1）：相位序列 + 计时器 + 出兵 + 转发。
// 时序依据（全 A 级，出处见各注释）：
//   进房 202#1 Type=20 FrameRate=1 → WaitingRoom（官方抓包 room-layer.jsonl）
//   154(加载完) → 152=1 + 208（gen2 真机：提前发 =1 会错过等待态 ⇒ 遮罩不撤）
//   155(房主全就绪) → 54 VotingEnd（proto_room §3：唯一进图开关）
//   154(二次加载完) → 0.35s 后 202#2 Type=21 FrameRate=10 → GameRoom（官方抓包）
//   152=10 + 部署计时器(20) + 31/33（官方：部署阶段就在发）
//   部署到点 → 152=20 + 对局时钟(1, 首帧 freeze=1) + 1Hz 心跳(81 f1=12)
//   81 计时器帧形状 = 08 14 12 0a [id][f32][freeze][00×4]（36,636 条抓包样本）
//   218→219 框架原生处理（GalaxyCoreServer.cs:13702），⛔ 不重复实现。
//   ── 场景房（官方抓包 _work\capture-scenario\20261204-122650\conn2-match.jsonl，逐帧读数）──
//     与遭遇战**同一条**进房路：154(加载完) → 152=1 → 0.35s 后 202#2(拆遮罩) → 准备倒计时 id=10 从 ~20.0 递减
//     → 到点 152=20 + timer id=1（本局时长）+ timer id=10 = -1.000（收掉准备计时器）；**无 152=10 部署阶段**。
//     官方读数：154@13.030 → 202#2@13.403 → 152=1@13.789 → id=10 19.900@15.789 → 152=20@35.791（1→20 = 22.0s）。
//     ⛔ 进房就搬 GameRoom ⇒ 客户端在新实例里加载、154 之后没有"拆遮罩的切换" ⇒ 遮罩图不消失（2026-12-04 真机）。
public sealed class RoomController
{
    private readonly Host _host;
    private BaInstance _inst;
    private BaInstance _battle;
    private readonly PhaseMachine _phase = new();
    private int _gen;
    private int _seed;
    private long _fightId;
    private int _netIdSeq = 1000;
    private bool _votingEndSent;
    private bool _battleSwitched;
    private bool _85Sent;
    private readonly HashSet<int> _loaded1 = new();
    private readonly HashSet<int> _loaded2 = new();
    private static readonly Random Rng = new();

    // 计时器（帧线程 Tick 驱动；Lidgren 非线程安全）
    private sealed class Cd
    {
        public byte Id; public long Deadline; public long NextAt; public bool Started; public bool FreezeFirst; public bool FirstSent;
    }
    private readonly Cd _prepare = new() { Id = 10 };
    private readonly Cd _deploy = new() { Id = 20 };
    private readonly Cd _match = new() { Id = 1 };   // ★ freeze 恒 0（官方 44532 帧全 freeze=0；首帧 freeze=1 会冻住客户端时钟⇒占领分不涨/倒计时不动，2026-11-27 真机实证）
    private readonly Cd _obj31 = new() { Id = 31 };
    private readonly Cd _obj33 = new() { Id = 33 };
    private readonly Cd _sudden = new() { Id = 2 };
    private TeamSide? _suddenWinner;   // ★ 突然死亡胜者＝统治队（⛔ vp 查表，早期 vp=0/0 会误判 Neutral→敌我都史诗大捷）
    private long _hbNextAt;
    private long _roster120NextAt;
    private int _matchFrameCount;

    // ── M2 WarGoals 裁决（规格-WarGoals裁决.md）──
    private WarGoalsConfig _wg;                 // 81:1 客户端上报捕获（B：载荷形状机会性验证）
    private int[] _thresholds;
    private int _phaseIdx;
    private readonly float[] _vp = new float[2];
    private readonly Dictionary<int, (int owner, TeamSide team, int cost)> _spawnRec = new();
    private readonly HashSet<int> _surrenderVotes = new();
    private int _surrenderInitiator;
    private TeamSide _surrenderTeam = TeamSide.NotDefined;
    private bool _kLogged;
    private int K
    {
        get
        {
            int k = int.TryParse(Environment.GetEnvironmentVariable("BA_WG_K"), out int v) && v > 0 ? v : 1;
            if (!_kLogged) { _kLogged = true; Diag.Info("WarGoals K=" + k + "（⚠ 服务身份未验证，规格 §7-1；默认 1）"); }
            return k;
        }
    }
    private int MatchMs() => _timerMinutes > 0 ? _timerMinutes * 60000 : EnvMs("BA_MATCH_MS", 1800000);

    private static int EnvMs(string name, int def)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) && v > 0 ? v : def;

    // ── 真机 A/B 开关（默认全关 = 现在的行为一个字节都不改）────────────────────
    // 背景（实测，官方回放包 127,078 帧 + 38 个 checkpoint 全查）：70 / 122 / 154 这三条
    // **官方一条都不发**，是我们自己加的补丁。要不要留，只有真机能判 —— 所以给三个开关：
    //   BA_NO_RELAY_70=1   不再把客户端卡组(70)中继给旁人
    //   BA_NO_RELAY_122=1  不再把客户端经济(122:4)中继给旁人（仍照常记账）
    //   BA_NO_154=1        不再广播 154（ReadyToPlay；2026-11-27 清头像 Loading 的修法）
    // 测法：每个开关单开一局，看对应 UI（对方国家/卡组 · 点数收入 · 头像 Loading）还正不正常。
    private static readonly bool NoRelay70 = Environment.GetEnvironmentVariable("BA_NO_RELAY_70") == "1";
    private static readonly bool NoRelay122 = Environment.GetEnvironmentVariable("BA_NO_RELAY_122") == "1";
    private static readonly bool NoBroadcast154 = Environment.GetEnvironmentVariable("BA_NO_154") == "1";

    // ── 85 BuildingSync 的发送频率（2026-12-03 真机 A/B 已定案）────────────────────
    // 基线（每兵发一次）：客户端同一秒吐 **44 条** `Reconnect sync. Something goes wrong with building. Id: …`。
    // 改后（只在进 InProcess 发一次）：**1 条**（就是那一次 85 引出来的），出兵/占点/结算全部正常。
    // 官方回放包主流量 85 = 0 条（只在 checkpoint 批次里），也不支持"每兵开闸"。
    //   ⇒ 默认 = **一次**；要回退老行为设 `BA_85_EVERY_SPAWN=1`。
    private static readonly bool Once85 = Environment.GetEnvironmentVariable("BA_85_EVERY_SPAWN") != "1";

    public RoomController(Host host) { _host = host; }
    public PhaseMachine Phase => _phase;
    public BaInstance CurrentInstance => _inst;
    public readonly WorldState World = new();
    public int Seed => _seed;
    public long FightId => _fightId;

    // 对局交接（lobby → room）
    public ScenarioMeta MatchMeta;
    public Map MatchMap;
    public LobbyType MatchType = LobbyType.Skirmish;
    public List<MatchBot> MatchBots;
    public Dictionary<int, (TeamSide team, int slot, ClientShortDeck deck, TeamSide spec)> Seats = new();
    private int _timerMinutes;

    public void SetMatchData(ScenarioMeta meta, Map map, LobbyType lt,
        Dictionary<int, (TeamSide team, int slot, ClientShortDeck deck, TeamSide spec)> seats, List<MatchBot> bots, int timerMinutes)
    {
        MatchMeta = meta; MatchMap = map; MatchType = lt; MatchBots = bots; _timerMinutes = timerMinutes;
        if (seats != null) Seats = seats;
    }

    // ── 进房：202#1 + 152=0 + 70 回显 + 208 ──
    public void OnEntered(BaClient c, BaInstance inst)
    {
        _inst = inst;
        if (_gen == 0) NewMatch();
        Diag.Info("room enter: client=" + c.Id + " phase=" + _phase.Phase + " seed=" + _seed + " fightId=" + _fightId);
        // ⛔ 进房不许搬 GameRoom（2026-12-04 12:5x 真机：搬早了 ⇒ 客户端在 GameRoom 里加载、遮罩图不消失）。
        //   遮罩由「客户端先加载完(154) → 0.35s 后切 GameRoom」拆掉＝遭遇战实证路径（SwitchToBattle 注释）。
        //   场景房与遭遇战在这里完全同路；区别只在相位到点之后（准备到点直接进对局，没有部署阶段）。
        // 补发当前相位（中途加入也收得到；只发不写状态）
        c.SendMessage(MsgCodes.RoomChangedStatus, new[] { (byte)_phase.Phase }, GalaxyDeliveryType.reliableOrdered);
        EchoDecks();
        Send208();
    }

    public void NewMatch()
    {
        _gen++;
        _phase.BeginMatch(_gen);
        _seed = Rng.Next(1, int.MaxValue);
        _fightId = Rng.Next(1000000, 9999999);
        _votingEndSent = false;
        _battleSwitched = false;
        _85Sent = false;
        _loaded1.Clear(); _loaded2.Clear();
        _prepare.Started = _deploy.Started = _match.Started = _obj31.Started = _obj33.Started = false;
        _match.FirstSent = false;
        _netIdSeq = 1000;
        World.Reset();
        _wg = null; _thresholds = null; _phaseIdx = 0; _vp[0] = 0; _vp[1] = 0;
        _spawnRec.Clear(); _sudden.Started = false;
        _roster120NextAt = 0;
        _surrenderVotes.Clear(); _surrenderInitiator = 0; _surrenderTeam = TeamSide.NotDefined;
        Diag.Info("room: new match gen=" + _gen + " seed=" + _seed + " fightId=" + _fightId);
    }

    public void RebuildState()
    {
        if (_inst == null || _host.Roster.Count == 0) return;
        _inst.CustomDataBytes = RoomModel.Build(_host.HostId, _host.Roster, _seed, _fightId, _phase.Phase, MatchMeta, MatchMap, MatchType, MatchBots).Serialize();
    }

    private void EchoDecks()
    {
        // 70 回显必须带 ClientId 前缀（ClientShortDeck.ClientId），否则接收端查不到人静默丢弃。
        // ★ 2026-12-01 1.3.0 真机：回显给自己会触发 OnClientChangeDeck → `Deck set to: null` + NRE
        //   （20:52 日志：WaitingRoom entered 后立刻 Deck set to: null）。官方房间抓包 0 条 70 ⇒
        //   只发给**同房其他人**，卡组本人保持本地那份。
        foreach (var c in _host.Roster)
        {
            if (c.ShortDeck == null) { Diag.Info("70 echo skip (no deck yet) client=" + c.Id); continue; }
            var sd = c.ShortDeck;
            byte[] data = sd.Serialize();
            foreach (var t in _host.Roster)
                if (t.Id != c.Id) t.SendMessage(MsgCodes.ClientChangeDeck, data, GalaxyDeliveryType.reliableOrdered);
            Diag.Tx("-> 70 deck echo to peers client=" + c.Id + " len=" + data.Length);
        }
    }

    private void Send208()
    {
        if (_inst == null || _host.Roster.Count == 0) return;
        var host = _host.Roster.FirstOrDefault(c => c.Id == _host.HostId);
        if (host != null)
        {
            _inst.ChangeOwner(host);   // 公共 API：置 Owner 并广播 208（int32 LE，官方 4B 形状）
            Diag.Tx("-> 208 owner=" + _host.HostId + " (ChangeOwner)");
        }
    }

    private void SendStatus(RoomStatus s)
    {
        _inst?.SendMessageToAll(MsgCodes.RoomChangedStatus, new[] { (byte)s }, GalaxyDeliveryType.reliableOrdered);
        Diag.Tx("-> 152 status=" + (byte)s + " (" + s + ")");
    }

    private void Advance(RoomStatus s, string why)
    {
        if (_phase.AdvanceTo(s, _gen, why)) SendStatus(s);
    }

    // ── 消息分发 ──
    public void OnMessage(byte code, byte[] data, BaseClient client)
    {
        var c = client as BaClient;
        switch (code)
        {
            case MsgCodes.RoomClientReadyToPlay:   // 154：我加载完了（载荷空）
                Broadcast154(client.Id);
                // ★ 场景房与遭遇战走同一条「加载完才切 GameRoom」的路（遮罩靠这次切换拆掉）。
                //   ⛔ 之前场景房在进房时就切 ⇒ 客户端在新实例里加载，154 之后没有切换 ⇒ 遮罩图不消失（2026-12-04 12:5x 真机）。
                if (!_battleSwitched)
                {
                    _loaded1.Add(client.Id);
                    if (AllLoaded(_loaded1) && !_phase.AtLeast(RoomStatus.AllClientsConnected))
                    {
                        Advance(RoomStatus.AllClientsConnected, "all loaded (round1)");
                        Send208();
                        // ★ Skirmish 官方时序（抓包 A 级）：154 后 0.35s 切 Battle 实例拆遮罩，
                        //   ⛔ 不等 155/54（那是 Custom 投票流；Skirmish 客户端 post-load 后即等 GameRoom，
                        //   2026-11-27 02:07 真机证：等 155 会死锁——遮罩盖住没人能点开始）。
                        int gen = _gen;
                        System.Threading.Timer t = null;
                        t = new System.Threading.Timer(_ =>
                        {
                            t?.Dispose();
                            if (gen != _gen || _host.Roster.Count == 0) return;
                            SwitchToBattle();
                        }, null, 350, -1);
                    }
                }
                break;

            case MsgCodes.RoomAllClientsReadyToPlay:   // 155：Custom 投票流；Skirmish 客户端不发（官方 155=0），收到也忽略
                if (MatchType == LobbyType.Custom && !_votingEndSent) SendVotingEnd();
                else Diag.Info("155 ignored (Skirmish has no voting, official 155=0)");
                break;

            case MsgCodes.ClientChangeDeck:   // 70：只存不校验（⛔ 永不发 72）
            {
                int origLen = data?.Length ?? 0;
                try
                {
                    var sd = BaseMessage.Deserialize<ClientShortDeck>(data);
                    if (c != null && sd != null)
                    {
                        sd.ClientId = client.Id;   // ★ 客户端省略 ClientId(=0)；转发必须补发送者 id（坑#4：查不到人静默丢弃）
                        c.ShortDeck = sd;
                        data = sd.Serialize();
                    }
                    Diag.Info("70 deck stored client=" + client.Id + " country=" + sd?.Country + "（只存不校验）");
                }
                catch (Exception ex) { Diag.Warn("70 decode: " + ex.Message); }
                // ★ 不回给发送者：1.3.0 客户端把回给它的 70 当成卡组变更，空 70 会把本地 deck 置 null
                //   （20:52 真机 `Deck set to: null` + OnClientChangeDeck NRE）。空载荷也不转给其他人。
                if (origLen > 0 && !NoRelay70) Relay(code, data, client.Id);
                else if (origLen > 0) Diag.Info("70 relay skipped (BA_NO_RELAY_70=1) client=" + client.Id);
                break;
            }

            case MsgCodes.SpawnUnit:   // 80：不校验单位 id ⇒ mod 新单位能出兵
                AcceptSpawn(data, client);
                break;

            case MsgCodes.ScenarioCommand:   // 81：解码记账（占点/初始点位）＋原样中继
                {
                    var w = ScenarioCodec.DecodeWrapper(data);
                    if (w != null)
                    {
                        if (w.Value.code == 1)
                        {
                            // SetGameMode：客户端上报 WarGoalsModeData ⇒ 捕获 goals（B：形状机会性验证）
                            try
                            {
                                var md = BaseMessage.Deserialize<WarGoalsModeData>(w.Value.payload);
                                // 官方 81:1 payload 可能再套一层 wrapper（{1:1,2:bytes}），WarGoalsModeData 在内层（21:5x 实读）
                                if (md == null || md.ConquestGoals == null || md.ConquestGoals.Length < 2)
                                {
                                    var inner = ScenarioCodec.DecodeWrapper(w.Value.payload);
                                    if (inner != null)
                                        try { var md2 = BaseMessage.Deserialize<WarGoalsModeData>(inner.Value.payload); if (md2?.ConquestGoals?.Length >= 2) md = md2; } catch { }
                                }
                                if (md != null)
                                {
                                    // goals 解析无效（读成[1]/乱码）时回退官方默认阈值，⛔ 占点分恒1（22:5x 根因）
                                    // 场景节点实读（Airport_Skirmish nodes.bam）：goal1/2/3=200/400/600、dGoal1/2/3=200/400/600
                                    if (md.ConquestGoals == null || md.ConquestGoals.Length < 2) md.ConquestGoals = new[] { 200, 400, 600 };
                                    if (md.DestructionGoals == null || md.DestructionGoals.Length < 2) md.DestructionGoals = new[] { 200, 400, 600 };
                                    _wg = WarGoalsConfig.FromData(md);
                                    _thresholds = WarGoalsRules.PhaseThresholds(MatchMs() / 1000, _wg.N);
                                    Diag.Info("81:1 WarGoalsModeData captured: goals=[" + string.Join(",", _wg.ConquestGoals)
                                        + "] desGoals=[" + string.Join(",", _wg.DestructionGoals) + "] time=" + _wg.TimeLimitSec
                                        + " thresholds=[" + string.Join(",", _thresholds) + "]");
                                }
                            }
                            catch (Exception ex) { Diag.Warn("81:1 parse: " + ex.Message); }
                        }
                        else if (w.Value.code == 3)
                        {
                            var cap = ScenarioCodec.ParseCapture(w.Value.payload);
                            if (cap?.Data != null)
                            {
                                int by = cap.ClientId != 0 ? cap.ClientId : client.Id;
                                World.RecordCapture(cap.Data.ZoneUID, cap.Data.TeamUID, by, cap.Status);
                                Diag.Info("81:3 capture zone=" + cap.Data.ZoneUID + " team=" + cap.Data.TeamUID + " status=" + cap.Status + " by=" + by);
                                CheckSuddenDeath();
                            }
                        }
                        else if (w.Value.code == 4)
                        {
                            var zi = ScenarioCodec.ParseZonesInfo(w.Value.payload);
                            if (zi?.Data != null) World.RecordInitialZones(zi.Data.Keys);
                            if (zi?.TeamUIDTeamSide != null)
                                foreach (var kv in zi.TeamUIDTeamSide) World.TeamUidToSide[kv.Key] = (int)kv.Value;
                            Diag.Info("81:4 initial zones=" + (zi?.Data?.Count ?? 0) + " teamUidMap=" + World.TeamUidToSide.Count);
                        }
                    }
                    // ★ 占点(81:3)必须广播给所有人**含发送者**：占点客户端发 81:3 后要等服务端回 broadcast 才确认占领；
                    //   排除发送者⇒占点方收不到确认⇒占不下来（2026-11-27 真机：单人能占/多人不能，根因在此）。
                    Relay(code, data, (w != null && w.Value.code == 3) ? -1 : client.Id);
                    break;
                }

            case MsgCodes.UserRoomStateCommand:   // 122：经济记账（客户端上报、服务端权威）＋中继
                {
                    var w = ScenarioCodec.DecodeWrapper(data);
                    if (w != null && (w.Value.code == 3 || w.Value.code == 4))
                    {
                        var eco = ScenarioCodec.ParseEconomy(w.Value.payload);
                        if (eco != null) World.RecordEconomy(client.Id, eco.Value.points, eco.Value.income);
                    }
                    if (NoRelay122) Diag.Info("122 relay skipped (BA_NO_RELAY_122=1) client=" + client.Id);
                    else Relay(code, data, client.Id);
                    break;
                }

            case MsgCodes.VoteSurrender:   // 55：投降投票（同队简单多数 ceil(n/2)＝③ 任务口径，官方阈值未验证 规格 §7-8）
                {
                    var vc = client as BaClient;
                    if (vc == null || _phase.AtLeast(RoomStatus.End)) break;
                    if (MatchType == LobbyType.Scenario)
                    {
                        // 官方场景房：55 直接生效（抓包 65.174 c2s 55 → 65.595 s2c 55+56，无时间限制）
                        _surrenderVotes.Add(vc.Id);
                        var vd0 = new NetworkCommon.Messages.VotingData
                        {
                            Initiator = vc.Id,
                            TeamSide = vc.Team,
                            AcceptedVotes = new ConcurrentBag<int>(_surrenderVotes),
                            RefusedVotes = new ConcurrentBag<int>(),
                            VotersCount = _host.Roster.Count(x => x.Team == vc.Team),
                            VotesRequired = 1,
                        };
                        _inst?.SendMessageToAll(MsgCodes.VoteSurrender, vd0.Serialize(), GalaxyDeliveryType.reliableOrdered);
                        _inst?.SendMessageToAll(MsgCodes.VotingSurrenderEnd, new byte[] { (byte)vc.Team, 1 }, GalaxyDeliveryType.reliableOrdered);
                        var winner0 = vc.Team == TeamSide.Alpha ? TeamSide.Bravo : TeamSide.Alpha;
                        Diag.Info("55 scenario surrender immediate team=" + vc.Team);
                        EndMatch("surrender (scenario immediate)", EndMatchReason.Surrender, winner0);
                        break;
                    }
                    bool vote = data != null && data.Length > 0 && (data[0] & 1) != 0;   // BitGalaxy bool bit0
                    if (!vote) { Diag.Info("55 surrender refusal from=" + vc.Id + " (not tracked)"); break; }
                    _surrenderVotes.Add(vc.Id);
                    _surrenderTeam = vc.Team;
                    if (_surrenderInitiator == 0) _surrenderInitiator = vc.Id;
                    int teamCount = _host.Roster.Count(x => x.Team == vc.Team);
                    int required = Math.Max(1, (teamCount + 1) / 2);
                    var vd = new NetworkCommon.Messages.VotingData
                    {
                        Initiator = _surrenderInitiator,
                        TeamSide = vc.Team,
                        AcceptedVotes = new ConcurrentBag<int>(_surrenderVotes),
                        RefusedVotes = new ConcurrentBag<int>(),
                        VotersCount = teamCount,
                        VotesRequired = required,
                    };
                    _inst?.SendMessageToAll(MsgCodes.VoteSurrender, vd.Serialize(), GalaxyDeliveryType.reliableOrdered);
                    Diag.Info("55 surrender vote=" + _surrenderVotes.Count + "/" + required + " team=" + vc.Team);
                    if (_surrenderVotes.Count >= required)
                    {
                        // 56 = BitGalaxy byte team + bool true → 2B（gen2 A 级：9bit→2B）
                        byte[] b56 = { (byte)vc.Team, 1 };
                        _inst?.SendMessageToAll(MsgCodes.VotingSurrenderEnd, b56, GalaxyDeliveryType.reliableOrdered);
                        var winner = vc.Team == TeamSide.Alpha ? TeamSide.Bravo : TeamSide.Alpha;
                        EndMatch("surrender", EndMatchReason.Surrender, winner);
                    }
                    break;
                }

            case MsgCodes.EndFight:   // 82：客户端剧本节点判胜负（从机不发）
                Diag.Info("82 EndFight from=" + client.Id + " hex=" + Diag.Hex(data, 16));
                Relay(code, data, client.Id);
                EndMatch("client EndFight", EndMatchReason.EndTime);
                break;

            case MsgCodes.RoomUnitsHealthPackage:   // 180：补血/补员**增量**（Health 是 diff，⛔ 绝对值）→ var1+=diff 推送
                HandleHealthPackage(data);
                break;   // ⛔ 180 不回声（官方 s2c=0，服务端消费→var1 经 221 推）

            case MsgCodes.RoomUnitsAmmoPackage:   // 181：弹药快照→广播含发送者（己方收 181 画绿色弹药图标 ShowResupplyStatus）
            case MsgCodes.RoomUnitsWeaponAmmoStatePackage:   // 182：弹药类型开关→同广播
                // ★ ⛔ 走 default Relay(client.Id) 排除发送者⇒单客户端局无人收⇒绿弹药图标永不出现（真机 RX181=41/relay=0）。
                //   官方回声含 origin（s2c 209 内层 181=278 载荷逐位相同）。接收侧 IsMy 闸只画图标不再发网⇒⛔ 无循环。研究-弹药绿色图标.md。
                Relay(code, data, -1);
                break;

            default:
                // 转发层：不认识的码原样广播（除发送者）——对局同步客户端互发（计划-房间层对齐 §3.4）
                Relay(code, data, client.Id);
                break;
        }
    }

    // ★ 码 180 UnitGetHealthPackage{NetId,Health(diff)}：补给回血/修车/步兵补员都走这里（二代 UnitPackages.cs 同款）。
    //   ⛔ 漏处理⇒补给点橙圈出但不补血不补员（2026-11-27 用户实证）。Health 是增量，var1+=diff 夹到上限，框架经 221 推 var1。
    private void HandleHealthPackage(byte[] data)
    {
        if (data == null || data.Length == 0 || _inst == null) return;
        try
        {
            var pkg = BaseMessage.Deserialize<NetworkCommon.Messages.Units.UnitGetHealthPackage>(data);
            if (pkg?.Data == null) return;
            int applied = 0;
            foreach (var d in pkg.Data)
            {
                if (d.NetId <= 0 || float.IsNaN(d.Health) || float.IsInfinity(d.Health) || d.Health <= 0f || d.Health > 1000000f) continue;
                var ent = _inst.Entities.GetById(d.NetId) as UnitEntity;
                if (ent == null || ent.Vars == null || ent.DeadSent) continue;
                ent.Vars.Health = Math.Min(1000000f, ent.Vars.Health + d.Health);
                applied++;
            }
            if (applied > 0) Diag.Tx("<- 180 health applied=" + applied);
        }
        catch (Exception ex) { Diag.Warn("180 health: " + ex.Message); }
    }

    private bool AllLoaded(HashSet<int> set)
    {
        // ★ 观察者不加载战斗场景/不发154，⛔ 计入会永远不齐→不切Battle→全员进不了场景。只算参战玩家。
        //   两条排除：候补/观察者队（22 移队口径）＋ SpectatorMode≠NotDefined（16 字段口径，官方语义）。
        int players = 0;
        foreach (var c in _host.Roster)
        {
            if (c.Team == TeamSide.Spectators || c.Team == TeamSide.NotDefined) continue;
            if (c.SpectatorMode != TeamSide.NotDefined) continue;
            players++;
            if (!set.Contains(c.Id)) return false;
        }
        return players > 0;
    }

    private void Broadcast154(int clientId)
    {
        if (NoBroadcast154) { Diag.Info("154 broadcast skipped (BA_NO_154=1) client=" + clientId); return; }
        byte[] b = BitConverter.GetBytes(clientId);   // BitGalaxy ReadInt（LE）
        _inst?.SendMessageToAll(MsgCodes.RoomClientReadyToPlay, b, GalaxyDeliveryType.reliableOrdered);
        Diag.Tx("-> 154 ready client=" + clientId);
    }

    private void SendVotingEnd()
    {
        // ★ 闸：Skirmish/Scenario 永不发 54（官方抓包 54=0；客户端 OnVotingEnd 在 Skirmish 会 NRE＋二次加载遮罩）
        if (MatchType != LobbyType.Custom)
        {
            Diag.Info("54 suppressed: room type=" + MatchType + " (official Skirmish 54=0)");
            return;
        }
        _votingEndSent = true;
        _loaded2.Clear();
        _inst?.SendMessageToAll(MsgCodes.VotingEnd, Array.Empty<byte>(), GalaxyDeliveryType.reliableOrdered);
        Diag.Tx("-> 54 VotingEnd（进图总开关）");
    }

    // ── Battle 实例切换（202#2 Type=21 FrameRate=10）──
    private void SwitchToBattle()
    {
        if (_battleSwitched || _inst == null || _host.Roster.Count == 0) return;
        _battleSwitched = true;
        try
        {
            var rs = RoomModel.Build(_host.HostId, _host.Roster, _seed, _fightId, RoomStatus.AllClientsConnected, MatchMeta, MatchMap, MatchType, MatchBots);
            var battle = new BaInstance
            {
                Role = "room",
                Name = "Battle",
                Type = 21,                    // 官方抓包钉死：21=GameRoom（20=WaitingRoom）
                MaxClients = int.MaxValue,
                AutoUpdateClientsInfo = true,
                AutoChangeOwner = true,
                AutoClose = true,
                Visible = false,
                CustomDataBytes = rs.Serialize(),
            };
            battle.SetFrameRate(10);
            battle.Owner = _host.HostId;
            GalaxyCore.Instances.Create(battle);
            foreach (var c in _host.Roster.ToArray()) battle.AddClient(c);
            _battle = battle;
            _inst = battle;
            Diag.Info("switch -> Battle instance id=" + battle.Id + " type=21 clients=" + _host.Roster.Count);
            // ★ GameRoom 新实例里客户端重置了"已进对局"态，头像会显示 Loading（=没进对局的人）。
            //   重发 154（已加载信号）给所有已加载玩家，清掉自己头像的 Loading（2026-11-27 用户真机点名）。
            foreach (var c in _host.Roster) Broadcast154(c.Id);
            // ★ 切换后**停留在准备阶段（status=1）**＋准备倒计时（官方实测 01→0a 间隔 21.5s，timerId=10 走 ~20s）。
            //   ⛔ 切换即进部署＝吞掉准备阶段（2026-11-27 02:28 用户点名）。到点才进部署。
            // 场景房同一条准备倒计时（id=10，秒数从 20.0 递减＝官方 19.900 帧），只是到点后不进部署直接开打。
            StartCd(_prepare, EnvMs("BA_PREPARE_MS", 20000));
            // 官方场景房 85@13.890 落在准备阶段（客户端在准备期就把起始单位吐出来）⇒ 场景房这里就开闸。
            if (MatchType == LobbyType.Scenario && Once85) SendBuildingSyncOnce();
        }
        catch (Exception ex) { Diag.Err("switch battle: " + ex); }
    }

    // ── 出兵：80 → 85 闸 → 框架实体 → 210（继承二代真机验证路径，归档 BaHost.Room.cs:329）──
    private int _uidSeq = 1;
    private int _spawnSeq = 1000000;   // 官方 UID 基值（抓包实证 1000000 起递增）
    private static readonly byte[] BuildingSyncPayload = { 0x0a, 0x02, 0x12, 0x00 };   // 二代用游戏程序集实测：开 IsBuildingInitSync 闸的唯一有效载荷

    // ★ 出兵根因（二代 A 级真机实证）：客户端 SpawnRemote 第一句 await WaitUntil(IsBuildingInitSync)，
    //   该 bool 只有服务端发 BuildingSync(85) 才置真。不发 85 ⇒ 单位永不生成、不报错、日志一行都没有。
    private void SendBuildingSync()
    {
        foreach (var c in _host.Roster)
        {
            c.SendMessage(MsgCodes.BuildingSync, BuildingSyncPayload, GalaxyDeliveryType.reliable);
        }
        Diag.Tx("-> 85 BuildingSync (开 IsBuildingInitSync 闸) -> " + _host.Roster.Count + " client(s)");
    }

    // 85 只发一次（场景房在准备阶段就发：官方 85@13.890 = 152=1 后 0.1s）
    private void SendBuildingSyncOnce()
    {
        if (_85Sent) return;
        _85Sent = true;
        SendBuildingSync();
    }

    // 81 计时器帧直发（用于 -1.000 收计时器；官方 35.791 id=10 = -1.000）
    private void SendTimerRaw(byte id, float sec)
    {
        _inst?.SendMessageToAll(MsgCodes.ScenarioCommand, CountdownBody(id, sec, false), GalaxyDeliveryType.reliable);
        Diag.Tx("-> 81 timer id=" + id + " sec=" + sec.ToString("F3"));
    }

    // 官方 210.Data = 客户端 80 原载荷 + 在 f10 后插入 f19(UID)（二代 InsertSpawnField19，逐字节保真）
    private static byte[] InsertSpawnField19(byte[] src, int value)
    {
        int i = 0, insertAt = -1;
        while (i < src.Length)
        {
            int tagStart = i, tag = 0, shift = 0; byte b;
            do { b = src[i++]; tag |= (b & 0x7f) << shift; shift += 7; } while ((b & 0x80) != 0);
            int field = tag >> 3, wt = tag & 7;
            if (wt == 0) { do { b = src[i++]; } while ((b & 0x80) != 0); }
            else if (wt == 2) { int len = 0; shift = 0; do { b = src[i++]; len |= (b & 0x7f) << shift; shift += 7; } while ((b & 0x80) != 0); i += len; }
            else if (wt == 5) i += 4;
            else if (wt == 1) i += 8;
            else return src;
            if (field == 10) { insertAt = i; break; }
            if (i <= tagStart) return src;
        }
        if (insertAt < 0) return src;
        var extra = new List<byte> { 0x98, 0x01 };   // f19 tag
        uint u = (uint)value;
        while (u >= 0x80) { extra.Add((byte)(u | 0x80)); u >>= 7; }
        extra.Add((byte)u);
        byte[] outb = new byte[src.Length + extra.Count];
        Array.Copy(src, 0, outb, 0, insertAt);
        extra.CopyTo(outb, insertAt);
        Array.Copy(src, insertAt, outb, insertAt + extra.Count, src.Length - insertAt);
        return outb;
    }

    // ★ 补给点 spawn 走框架内部码 210（⛔ 不是 code 80），由 GalaxyEvents.OnNetEntityInstantiate 钩子接 name=="Supply"。
    //   证据：研究-补给系统.md Q1（NetworkSupplySpawner:323→NetEntityManager:1089 发210；GalaxyCoreServer:16688 钩子）。
    //   位置由框架从 message.Position 照收（客户端已贴地），var3=Points 服务端权威（客户端 var3 只收）。
    public NetEntity CreateSupplyEntity(byte[] data, BaseClient client)
    {
        try
        {
            var sid = BaseMessage.Deserialize<NetworkCommon.Messages.SupplyInitData>(data);
            if (sid == null) return null;
            int ownerId = sid.OwnerId != 0 ? sid.OwnerId : client.Id;
            var team = ResolveOwnerTeam(ownerId, client);
            var entity = new UnitEntity(_inst, default(GalaxyVector3), default(GalaxyQuaternion))
            {
                PrefabName = "Supply",
                IsSupply = true,
                UnitId = 0,
                UnitCost = 0,
                OwnerTeam = team,
                GameOwnerId = ownerId,
                Controller = this,
                initData = data,
            };
            entity.SVars = new SupplyVars { SupplyPoints = sid.Points };   // ★ 210 直接带 var3=Points：⛔ 初始 0 会让客户端判耗尽发 255 销毁（真机实证放下就消失）
            entity.SupplyPointsTarget = sid.Points;
            entity.SupplyInfinity = sid.InfinityPoints;   // 永不耗尽旗标→var3≤0 不销毁
            // ⛔ 不设 SendPosition=false：官方其实推 transform（s2c 214=8146，旧测 s2c=0 是头格式解析错）。
            //   粘住真因是移动令没回发 origin（UnitEntity.InMessage 已修），⛔ 靠关 transform 治粘住（研究-补给粘住根因.md）。
            entity.GalaxyVars.RegistrationClass(entity.SVars);   // ⛔ 只注册 var3（补给点），⛔ 给单位注册 var3 会自锁
            Diag.Tx("-> supply entity owner=" + ownerId + " team=" + team + " points=" + sid.Points + " resupply=" + sid.CanResupply + " heal=" + sid.CanTreatment + " repair=" + sid.CanRepair);
            return entity;
        }
        catch (Exception ex) { Diag.Err("CreateSupplyEntity: " + ex); return null; }
    }

    private void AcceptSpawn(byte[] data, BaseClient client)
    {
        // ⛔ 对局结束（End）之后不许再出兵。
        //   实测（2026-12-03 真机 14:25）：14:25:33 投降 → 82 EndFight 已发 → 14:25:41/42 客户端仍发 80，
        //   服务端照收并回 210（netId=54/55），客户端那边战场容器已 Dispose ⇒
        //   `Error: Spawn unit remote: System.ObjectDisposedException`（3 条）。这不是客户端问题，是我们没设闸。
        if (_phase.AtLeast(RoomStatus.End))
        {
            Diag.Warn("80 spawn rejected: match already ended (phase=" + _phase.Phase + ") from=" + client?.Id);
            return;
        }
        try
        {
            if (!Once85) SendBuildingSync();   // ⛔ 默认不再每兵发（见 Once85 注释）；BA_85_EVERY_SPAWN=1 时回到老行为
            if (data == null || data.Length == 0) { Diag.Warn("80: empty"); return; }
            // ★ code 80 恒为 UnitInitData（运直/运输机/运输车/步战车都是 "Unit"）。
            //   补给点（Supply）走框架内部码 210，由 OnNetEntityInstantiate 钩子接（CreateSupplyEntity），⛔ 不走 code 80。
            //   证据：研究-补给系统.md Q1（全客户端只有 NetworkUnitSpawner 发 80，载荷恒 UnitInitData）。
            var uid = BaseMessage.Deserialize<UnitInitData>(data);
            if (uid == null) { Diag.Warn("80: UnitInitData null"); return; }
            // ★ 归属用 UnitInitData.OwnerId（AI 单位 OwnerId=bot id≠发送者）；⛔ 用发送者会把 AI 全算玩家头上。
            int ownerId = uid.OwnerId != 0 ? uid.OwnerId : client.Id;
            var team = ResolveOwnerTeam(ownerId, client);
            float hp0 = uid.Health > 0f ? uid.Health : 20f;
            var entity = new UnitEntity(_inst, uid.Position, uid.Rotation)
            {
                PrefabName = "Unit",   // 运直/运输机/运输车/步战车都是 "Unit"（自带补给的由客户端 AddResupplyAbility）
                UnitId = uid.UnitId,
                UnitCost = uid.Cost,
                OwnerTeam = team,
                GameOwnerId = ownerId,
                Controller = this,
                initData = InsertSpawnField19(data, _spawnSeq++),   // 官方 Data 形状
            };
            // ★ 变量用 UnitInitData 真实值初始化；RegistrationClass 在 Init 后（210 不带初值，⛔ 推 0 覆盖客户端）。
            entity.Vars = new UnitVars
            {
                Health = hp0,
                SupplyWeight = uid.SupplyWeight,
                Fuel = uid.Fuel,
                Stress = uid.Stress,
                StressLimit = 1000f,
            };
            entity.ChangeOwner(client);
            entity.Init();
            // ⛔ 不设 SendPosition=false：官方其实推 transform（s2c 214=8146，旧测 s2c=0 是头格式解析错）。
            //   粘住真因＝移动令没回发 origin（UnitEntity.InMessage 移动码 10/31-40 已补回发），⛔ 靠关 transform 治粘住。
            entity.GalaxyVars.RegistrationClass(entity.Vars);   // ★ Init 后注册（二代时序）：210 不带变量初值⇒不覆盖客户端燃油/限速
            // ★ OwnerClientId 必须=发送连接 id：框架 SyncVars 校验 OwnerClientId==发送者才应用血量变量（补给回血）。
            entity.OwnerClientId = client.Id;
            _spawnRec[entity.NetId] = (ownerId, team, (int)entity.UnitCost);
            Diag.Tx("-> 210 spawn netId=" + entity.NetId + " unitId=" + uid.UnitId + " owner=" + ownerId + " team=" + team + " cost=" + uid.Cost + " hp=" + hp0 + " fuel=" + uid.Fuel);
        }
        catch (Exception ex)
        {
            Diag.Err("80 accept: " + ex);
            try
            {
                var uid = BaseMessage.Deserialize<UnitInitData>(data);
                if (uid != null)
                {
                    var bg = new BitGalaxy();
                    bg.WriteValue(uid.ClientRequestId);
                    byte[] b = bg.Data;
                    if (b.Length != bg.LengthBytes) Array.Resize(ref b, bg.LengthBytes);
                    client.SendMessage(MsgCodes.WrongSpawn, b, GalaxyDeliveryType.reliableOrdered);
                    Diag.Tx("-> 87 WrongSpawn reqId=" + uid.ClientRequestId);
                }
            }
            // ⚠ 原来空 catch：WrongSpawn 发不出去 = 客户端永远不知道自己出兵失败（无错报、无日志）。
            catch (Exception wsex) { Diag.Warn("87 WrongSpawn 回复失败: " + wsex.Message); }
        }
    }

    // 退兵记账（code 18，入向空载荷，靠实体记的 UnitId）——M1 先记日志，损失列扣减待 Tab 精修
    public void NotifyRefund(int ownerClientId, int unitId)
    {
        Diag.Info("refund: client=" + ownerClientId + " unitId=" + unitId);
    }

    // 归属 id → 队伍：人类 roster 客户→其队伍；其余（AI bot id）→房主对面队（遭遇战 vs AI）
    private TeamSide ResolveOwnerTeam(int ownerId, BaseClient sender)
    {
        foreach (var c in _host.Roster)
            if (c.Id == ownerId) return c.Team;
        // AI bot id → 其所在 meta 槽的队伍（⛔ 一律判房主对面：Alpha 也有 bot 时错，17:59 真机 owner=3 应 Alpha）
        if (MatchMeta?.Slots != null)
            foreach (var kv in MatchMeta.Slots)
                foreach (var s in kv.Value)
                    if (s != null && s.BotId == ownerId) return kv.Key;
        var hostTeam = _host.Roster.Count > 0 ? _host.Roster[0].Team : TeamSide.Alpha;
        return hostTeam == TeamSide.Alpha ? TeamSide.Bravo : TeamSide.Alpha;
    }

    // Tab/结算的行集合＝人类 roster ∪ 场上单位的归属 id（含 AI）——⛔ 只遍历 roster 会漏 AI 行
    private List<int> StatRowIds()
    {
        var ids = new List<int>();
        foreach (var c in _host.Roster) if (!ids.Contains(c.Id)) ids.Add(c.Id);
        foreach (var kv in _spawnRec) if (!ids.Contains(kv.Value.owner)) ids.Add(kv.Value.owner);
        // 双保险：并入 RoomState 里 AI client id（与 RoomModel 按 b.Slot 取 meta 同口径），
        // 保证 82 Data 键 ⊇ 客户端 AllClientsWithBots，ScoresTab OrderBy get_Item 永不 KeyNotFound
        if (MatchBots != null && MatchMeta?.Slots != null)
            foreach (var b in MatchBots)
                if (MatchMeta.Slots.TryGetValue((TeamSide)b.Team, out var ms) && b.Slot >= 0 && b.Slot < ms.Count)
                { int aid = ms[b.Slot].BotId; if (!ids.Contains(aid)) ids.Add(aid); }
        return ids;
    }

    // 全占 ⇒ 突然死亡（谓词=All 为 B，规格 §7-3；在线等服务器发 timerId=2，WG:9218-9270）
    private void CheckSuddenDeath()
    {
        if (_wg == null || _sudden.Started || World.ZoneOrder.Count == 0) return;
        int first = -2; bool all = true;
        foreach (var z in World.ZoneOrder)
        {
            int o = World.ZoneTeam.TryGetValue(z, out int v) ? v : -1;
            if (o < 0) { all = false; break; }
            if (first == -2) first = o;
            else if (o != first) { all = false; break; }
        }
        if (all && first >= 0)
        {
            // ★ 突然死亡胜者＝统治队（官方实证 winner=统治队与 vp 无关；⛔ vp 查表早期 0/0 误判 Neutral）。
            _suddenWinner = World.TeamUidToSide.TryGetValue(first, out int sw) && sw == 1 ? TeamSide.Bravo : TeamSide.Alpha;
            StartCd(_sudden, _wg.SuddenDeathTime * 1000);
            Diag.Info("sudden death armed: all zones teamUid=" + first + " winner=" + _suddenWinner + " timer=" + _wg.SuddenDeathTime + "s");
        }
    }

    // 判死记账（规格 §4：des[1−死亡队] += Cost；killer 取不到只记阵亡，⛔ 不编）
    public void OnUnitDeath(UnitEntity dead, int killerNetId)
    {
        int deadTeamIndex = dead.OwnerTeam == TeamSide.Alpha ? 0 : dead.OwnerTeam == TeamSide.Bravo ? 1 : -1;
        int killerClient = 0;
        if (killerNetId > 0 && _spawnRec.TryGetValue(killerNetId, out var kr)) killerClient = kr.owner;
        World.RecordDeath(dead.GameOwnerId, deadTeamIndex, killerClient, (int)dead.UnitCost);
        Diag.Info("death ledger: dead=" + dead.GameOwnerId + " team=" + dead.OwnerTeam + " cost=" + dead.UnitCost
            + " killer=" + killerClient + " des=[" + World.Des[0] + "," + World.Des[1] + "]");
    }

    // 相位结算（时钟越阈值；在线算好→81:11 下发绝对 vp＋comp，规格 §1/§2/§6）
    private void EndPhase()
    {
        // 官方算式（规格§2）：con(阈值)+des(净毁灭)×m＋补偿 → vp 累加，81:11 下发绝对值。
        var zones = World.ZoneCounts();
        var conPts = new[] { (int)World.ConquestPts[0], (int)World.ConquestPts[1] };
        var r = WarGoalsRules.CalculateEndPhase(_phaseIdx, conPts, World.Des, _wg, K);
        _vp[0] += r.GainAlpha + r.CompAlpha;
        _vp[1] += r.GainBravo + r.CompBravo;
        byte[] inner = WarGoalsRules.PhaseEnd11Bytes((int)_vp[0], (int)_vp[1], r.CompAlpha, r.CompBravo);
        // ★ 官方真机对拍（00_14 抓包）：WarGoals 阶段结算(胜利点)走子码13，⛔11（11客户端不消费⇒中心恒0）。
        _inst?.SendMessageToAll(MsgCodes.ScenarioCommand, ScenarioCodec.EncodeWrapper(13, inner), GalaxyDeliveryType.reliable);
        Diag.Tx("-> 81:13 phase " + _phaseIdx + " end vp=" + (int)_vp[0] + "/" + (int)_vp[1]
            + " gain=" + r.GainAlpha + "/" + r.GainBravo + " zones=[" + zones[0] + "," + zones[1] + "] des=" + World.Des[0] + "/" + World.Des[1]);
        World.ResetDes();   // 击杀毁灭分每相位清零（WG:7306-7324 / 8363-8381）
        _phaseIdx++;
    }

    private void Relay(byte code, byte[] data, int exceptId)
    {
        int n = 0;
        foreach (var c in _host.Roster)
        {
            if (exceptId >= 0 && c.Id == exceptId) continue;
            c.SendMessage(code, data, GalaxyDeliveryType.reliableOrdered);
            n++;
        }
        if (n > 0) Diag.Tx("-> relay " + code + " to " + n + " peer(s)");
    }

    // ── 计时器 ──
    private void StartCd(Cd cd, int ms)
    {
        cd.Deadline = Environment.TickCount64 + ms;
        cd.NextAt = 0;
        cd.Started = true;
        cd.FirstSent = false;
        Diag.Info("timer " + cd.Id + " started " + ms + "ms");
    }

    // 81 计时器帧：08 14 12 0a [id][f32 LE][freeze][00×4]（14B，抓包 36,636 条形状）
    public static byte[] CountdownBody(byte timerId, float seconds, bool freeze)
    {
        byte[] b = new byte[14];
        b[0] = 0x08; b[1] = 0x14; b[2] = 0x12; b[3] = 0x0a; b[4] = timerId;
        BitConverter.GetBytes(seconds).CopyTo(b, 5);
        b[9] = freeze ? (byte)1 : (byte)0;
        return b;
    }

    public static byte[] HeartbeatBody() => new byte[] { 0x08, 0x0C, 0x12, 0x08, 0, 0, 0, 0, 0, 0, 0, 0 };

    // ★ code 12 占点分内层＝两个 int32 LE [alphaPts][bravoPts]（二代 ZoneEmitter.Code12Bytes；官方样本 a=89,b=7）。
    //   客户端 ConquestMode.OnRemoteConquestPoints 直接把它设成占点分 UI。⛔ 恒 0 ⇒ 占点分恒 0（用户点名）。
    //   二代 WorldHost:47-59 实证：发胜利点（与 81:11/120 同一本账），⛔ 发"占点数×秒数"是假数。
    public static byte[] Score12Body(int alphaPts, int bravoPts)
    {
        byte[] b = new byte[12];
        b[0] = 0x08; b[1] = 0x0C; b[2] = 0x12; b[3] = 0x08;
        BitConverter.GetBytes(alphaPts).CopyTo(b, 4);
        BitConverter.GetBytes(bravoPts).CopyTo(b, 8);
        return b;
    }

    private void TickCd(Cd cd, Action onExpire)
    {
        if (!cd.Started || _inst == null) return;
        long now = Environment.TickCount64;
        if (now < cd.NextAt) return;
        cd.NextAt = now + 100;
        float left = (cd.Deadline - now) / 1000f;
        if (left < 0f) left = 0f;
        bool freeze = cd.FreezeFirst && !cd.FirstSent;
        cd.FirstSent = true;
        _inst.SendMessageToAll(MsgCodes.ScenarioCommand, CountdownBody(cd.Id, left, freeze), GalaxyDeliveryType.reliable);
        if (cd.Id == 1 && (++_matchFrameCount % 50 == 1))   // 诊断：对局时钟每 ~5s 记一帧（确认发出且 left 递减）
            Diag.Info("timer1 frame #" + _matchFrameCount + " left=" + left.ToString("F1") + " freeze=" + (freeze ? 1 : 0));
        if (left <= 0f)
        {
            cd.Started = false;
            Diag.Info("timer " + cd.Id + " reached 0");
            onExpire?.Invoke();
        }
    }

    // 帧线程入口（BaInstance.Update）
    public void Tick()
    {
        if (_inst == null || _host.Roster.Count == 0) return;
        // WarGoals 相位推进必须在时钟到点结算**之前**（末相位 vp 要进 82）
        if (_match.Started && _wg != null && _thresholds != null)
        {
            float left = (_match.Deadline - Environment.TickCount64) / 1000f;
            while (_phaseIdx < _wg.N && _phaseIdx < _thresholds.Length && left <= _thresholds[_phaseIdx])
                EndPhase();
        }
        TickCd(_prepare, () =>
        {
            if (MatchType == LobbyType.Scenario)
            {
                // 官方 35.791：152=20 + id=1=2700.0（本局时长）+ id=10=-1.000（收掉准备计时器）。
                // ⛔ 中间没有 152=10 部署阶段（用户原话「场景房有准备阶段！没部署阶段！」）。
                Advance(RoomStatus.InProcess, "scenario: prepare elapsed -> InProcess (no deployment)");
                SendTimerRaw(10, -1f);
                StartCd(_match, MatchMs());
                if (Once85) SendBuildingSyncOnce();
                return;
            }
            // 准备到点 → 部署阶段（官方：01→0a 间隔 ~20s）
            Advance(RoomStatus.DeploymentPhase, "prepare elapsed");
            StartCd(_deploy, EnvMs("BA_DEPLOY_MS", 60000));
            int objMs = EnvMs("BA_OBJ_MS", 300000);
            StartCd(_obj31, objMs);
            StartCd(_obj33, objMs);
        });
        TickCd(_deploy, () =>
        {
            Advance(RoomStatus.InProcess, "deploy elapsed");
            StartCd(_match, MatchMs());
            if (Once85) SendBuildingSync();   // 见 Once85 注释：只在进对局时开一次闸
        });
        TickCd(_match, () => EndMatch("match clock 0", EndMatchReason.EndTime));
        TickCd(_obj31, null);
        TickCd(_obj33, null);
        TickCd(_sudden, () => EndMatch("sudden death", EndMatchReason.SuddenDeath));
        if (_phase.AtLeast(RoomStatus.InProcess))
        {
            long now = Environment.TickCount64;
            if (now >= _hbNextAt)
            {
                _hbNextAt = now + 1000;
                // ★ 用户裁定（22:5x）：每秒加分＝比敌方多占的点数(可负)，直至归0；上限＝1000×己方占点比例。
                var zc = World.ZoneCounts();
                int Z = World.ZoneOrder.Count;
                for (int t = 0; t < 2; t++)
                {
                    float cap = Z > 0 ? 1000f * zc[t] / Z : 0f;
                    float rate = zc[t] - zc[1 - t];
                    World.ConquestPts[t] = Math.Max(0f, Math.Min(cap, World.ConquestPts[t] + rate));
                }
                _inst.SendMessageToAll(MsgCodes.ScenarioCommand, Score12Body((int)World.ConquestPts[0], (int)World.ConquestPts[1]), GalaxyDeliveryType.reliable);
            }
        }
        // 120 Tab 六列整包快照（~6s；空值会清零客户端列 ⇒ 必须整包，规格 §5.3/②）
        if (_phase.AtLeast(RoomStatus.AllClientsConnected) && Environment.TickCount64 >= _roster120NextAt)
        {
            _roster120NextAt = Environment.TickCount64 + 6000;
            SendRoster120();
        }
    }

    private void SendRoster120()
    {
        if (_inst == null) return;
        var data = new Dictionary<int, ClientStatisticShort>();
        foreach (var id in StatRowIds())   // ★ 含 AI 行（⛔ 只遍历 roster 会只剩玩家一行）
        {
            World.KillCost.TryGetValue(id, out int kc);
            World.LossCost.TryGetValue(id, out int lc);
            World.Captures.TryGetValue(id, out int cap);
            World.Economy.TryGetValue(id, out var eco);
            data[id] = new ClientStatisticShort
            {
                DestructionScore = kc,          // Cost 模式（用户裁定：击杀/死亡=代价分）
                LossesScore = lc,
                ObjectivesCaptured = cap,       // Count（占领次数）
                DLRatio = lc > 0 ? (float)kc / lc : 0f,   // 代价比；分母 0 省略（官方样本）
                Points = eco.points,
                Income = eco.income,
            };
        }
        var fs = new FightStatisticShort { Data = data };
        _inst.SendMessageToAll(MsgCodes.UserShortStatistics, fs.Serialize(), GalaxyDeliveryType.reliableOrdered);
        Diag.Tx("-> 120 roster snapshot clients=" + data.Count);
    }

    private void EndMatch(string why, EndMatchReason reason, TeamSide? forcedWinner = null)
    {
        if (_phase.AtLeast(RoomStatus.End)) return;
        Advance(RoomStatus.End, why);
        // 细结算（规格 §5）：vp 降序取首/平 Neutral/diff 查表；伤害/经验五列无源=0（⛔ 不编常量冒充官方）
        var (winner, diff, level) = WarGoalsRules.GetWinner((int)_vp[0], (int)_vp[1]);
        if (reason == EndMatchReason.SuddenDeath) { level = VictoryLevelType.TotalVictory; winner = _suddenWinner ?? winner; }   // ★ winner=统治队（⛔ vp 查表早期 0/0 误判 Neutral→敌我都史诗大捷）；官方 f3=70 f4=1
        if (reason == EndMatchReason.Surrender) { level = VictoryLevelType.TotalVictory; winner = forcedWinner ?? winner; }   // ② f3=70 f4=3
        if (forcedWinner.HasValue) winner = forcedWinner.Value;
        long leftMs = Math.Max(0L, _match.Deadline - Environment.TickCount64);
        int playSec = (int)((MatchMs() - leftMs) / 1000);
        var data = new Dictionary<int, ClientStatistic>();
        foreach (var id in StatRowIds())   // ★ 含 AI 行
        {
            World.KillCost.TryGetValue(id, out int kc);
            World.LossCost.TryGetValue(id, out int lc);
            World.Kills.TryGetValue(id, out int kills);
            World.Deaths.TryGetValue(id, out int deaths);
            World.Captures.TryGetValue(id, out int cap);
            int ti = ResolveOwnerTeam(id, null) == TeamSide.Alpha ? 0 : 1;
            // ★ 经验（官方 Lua 公式移植，ExpCalculator）：⛔ 98/99/100 恒 0 ⇒ 结算经验字样错（用户点名）
            var expModel = new ExpCalculator.Model
            {
                UnitsKilledScore = kc, UnitsLostScore = lc,
                ZonesCapturedCount = cap, ZonesCount = World.ZoneOrder.Count,
            };
            int rawExp = ExpCalculator.RawExp(expModel);
            int expWithMult = ExpCalculator.WithMultipliers(rawExp, (int)level, (int)MatchType);
            data[id] = new ClientStatistic
            {
                // ★ 二代 RoomSync:288-310 A 级映射：Destruction/Losses=次数；DestructionScore(17)/LossesScore(18)=代价分。
                //   结算画面读 17/18（与 Tab 一致）；⛔ 只填 1/2 且填成代价、17/18=0 ⇒ 结算不显示击杀死亡（用户点名）。
                Destruction = kills,
                Losses = deaths,
                DestructionScore = kc,
                LossesScore = lc,
                VictoryPoints = (int)_vp[ti],
                ObjectivesCaptured = cap,
                RawExp = rawExp,                       // 99 公式原值
                RawExpWithMultipliers = expWithMult,   // 98 ×胜利倍率×大厅倍率
                TotalExp = expWithMult,                // 100
                // 5/6 伤害量无数据源（规格 §5.3）⇒ 0
            };
        }
        var fs = new FightStatistic
        {
            Data = data,
            WinnerTeam = winner,
            VictoryLevel = level,
            EndMatchReason = reason,
            TotalPlayTimeInSec = playSec,
            TeamMatchPoints = new Dictionary<TeamSide, int> { { TeamSide.Alpha, 0 }, { TeamSide.Bravo, 0 } },   // 语义未验证（规格 §7-6），官方两局 0/0
        };
        _inst?.SendMessageToAll(MsgCodes.EndFight, fs.Serialize(), GalaxyDeliveryType.reliableOrdered);
        Diag.Tx("-> 82 EndFight winner=" + winner + " level=" + (int)level + " reason=" + reason + " play=" + playSec + "s vp=" + (int)_vp[0] + "/" + (int)_vp[1] + " why=" + why);
    }

    public void OnClientGone()
    {
        if (_host.Roster.Count == 0)
        {
            try { _inst?.Sleep(); } catch { }
            _inst = null;
            _battle = null;
            NewMatch();
            Diag.Info("room empty -> state discarded");
        }
        else RebuildState();
    }
}