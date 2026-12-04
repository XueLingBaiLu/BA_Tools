using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GalaxyCoreCommon;
using GalaxyCoreCommon.InternalMessages;
using GalaxyCoreServer;
using GalaxyCoreServer.Api;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Clients;
using NetworkCommon.Messages.Game;
using NetworkCommon.Messages.Lobby;
using NetworkCommon.Messages.Server;
using BaProto;
using BaProto.Generated;
using BaProto.Wire;
using BaServer.Lobby;
using RoomNS = BaServer.Room;

namespace BaServer;

// 宿主：SDK Config / 审批 / 进厅 / 断连。
public sealed class Host : IIncomingMessage
{
    public static Host Instance;
    public string Role = "lobby";
    public int Port = 30298;
    public string RoomHost = "127.0.0.1";
    public int RoomPort = 30299;
    public int InstanceId = 1;

    private readonly List<BaClient> _roster = new();          // room 角色 roster（lobby 用会话表）
    private readonly HashSet<int> _liveIds = new();
    private readonly HashSet<int> _entered = new();           // room 角色 entered
    private int _nextFallbackId = 1;
    private int _hostId;                                      // room 角色 host
    private BaInstance _instance;                             // room 角色实例
    public RoomNS.RoomController Room;
    private DateTime _matchStamp = DateTime.MinValue;         // match.bin 时间戳：变了=新一局
    // ★ 2026-12-01 多厅：lobby 角色＝会话表（instId→会话）；create hail 开新会话、join hail 按 InstanceId 进。
    public readonly Dictionary<int, LobbySession> Sessions = new();
    private readonly Dictionary<int, LobbySession> _sessionOf = new();   // lobby：clientId→会话
    public IReadOnlyList<BaClient> Roster => Role == "room" ? _roster : AllLobbyClients();
    public int HostId => Role == "room" ? _hostId : (Sessions.Count > 0 ? Sessions.Values.First().HostId : 0);
    public LobbyModel Lobby => Sessions.Count > 0 ? Sessions.Values.First().Lobby : null;
    public LobbySession SessionOf(int clientId) => _sessionOf.TryGetValue(clientId, out var s) ? s : null;
    public LobbyModel LobbyFor(int clientId) => SessionOf(clientId)?.Lobby;
    public List<BaClient> AllLobbyClients()
    {
        var l = new List<BaClient>();
        foreach (var s in Sessions.Values) l.AddRange(s.Roster);
        return l;
    }
    public readonly List<BaBot> Bots = new();
    private int _nextBotId = 1001;
    public int NextBotId() => _nextBotId++;
    public byte LobbyTypeByte => Role == "room"
        ? (_roster.Count > 0 ? _roster[0].LobbyTypeByte : (byte)LobbyType.Skirmish)
        : (AllLobbyClients().FirstOrDefault()?.LobbyTypeByte ?? (byte)LobbyType.Skirmish);
    public int LobbyTimerMinutes;
    public BaClient FindClient(int id)
    {
        if (Role == "room") return _roster.Find(c => c.Id == id);
        foreach (var s in Sessions.Values) { var c = s.Roster.Find(x => x.Id == id); if (c != null) return c; }
        return null;
    }

    // hybrid：读 gate 写的 token→官方昵称 表（auth-name.json）。无→null。
    private static string ReadAuthName(string token)
    {
        try
        {
            if (string.IsNullOrEmpty(token)) return null;
            string path = Path.Combine(StateDir(), "auth-name.json");
            if (!File.Exists(path)) return null;
            var map = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            return map != null && map.TryGetValue(token, out var v) ? v : null;
        }
        // ⚠ 2026-12-03：原来这里是空 catch —— 文件在但**读坏/写一半**时和"文件不存在"一样静默回退，
        //   症状是账号显示回退、事后从日志里完全看不出。文件不存在仍静默，**解析失败必须留痕**。
        catch (Exception ex) { Diag.Warn("auth-name.json 读取失败（回退无名）: " + ex.Message); return null; }
    }

    // hybrid：读 gate 写的 token→官方Id 表（auth-map.json）。无/坏→null（回退 FNV）。
    private static int? ReadAuthId(string token)
    {
        try
        {
            if (string.IsNullOrEmpty(token)) return null;
            string path = Path.Combine(StateDir(), "auth-map.json");
            if (!File.Exists(path)) return null;
            var map = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path));
            return map != null && map.TryGetValue(token, out int v) ? v : (int?)null;
        }
        // ⚠ 同上：解析失败必须留痕，否则"官方 id 读不到 → 回退 FNV"这条会无声发生。
        catch (Exception ex) { Diag.Warn("auth-map.json 读取失败（回退 FNV）：" + ex.Message); return null; }
    }

    public static string StateDir()
    {
        // 2026-12-01：state 默认落 exe 旁——旧 5 级上溯启发式在浅 release 目录落到 D:\，
        // CreateDirectory 被拒 ⇒ auth-map/match.bin 全废 ⇒ 建房转圈（15:13 局实测）。
        // env BA_STATE_DIR 可覆盖；lobby/room/gate 同目录自然共享同一 state。
        string ov = Environment.GetEnvironmentVariable("BA_STATE_DIR");
        string d = string.IsNullOrEmpty(ov) ? Path.Combine(AppContext.BaseDirectory, "state") : ov;
        Directory.CreateDirectory(d);
        return d;
    }

    // 会话状态同步：每会话实例的 CustomData 用本会���绝对视图（加入时刻按客户端视角覆盖）。
    public void RebuildLobby()
    {
        foreach (var s in Sessions.Values) SyncSession(s);
    }

    public void SyncSession(LobbySession s)
    {
        if (s?.Instance == null) return;
        s.Lobby.StampAllowedCountries();
        s.Instance.CustomDataBytes = s.Lobby.State.Serialize();
    }


    // ── 场景房（LobbyType.Scenario）：28 到达后把槽位摊进本会话 LobbyState + 登记场景声明的 bot ──
    // 客户端收到 28 会在本地摊一遍，但 202 是服务端写的：我们不摊，下一份 202 就把它的 bot 槽抹掉
    // ⇒ ValidateScenarioSlots 判「Mandatory 槽没人」→ 开不了局。
    public void ApplyScenarioMeta(LobbyModel lobby, NetworkCommon.Messages.Game.ScenarioMeta meta)
    {
        if (lobby?.State == null || meta == null) return;
        var lt = lobby.State.Options?.LobbyType ?? LobbyType.Custom;
        if (lt != LobbyType.Scenario) { Diag.Info("scenario slots: skip (lobbyType=" + lt + ")"); return; }

        var evicted = new List<(TeamSide team, int slot, int clientId)>();
        BaServer.Lobby.ScenarioSlots.Apply(lobby.State, meta, (team, slot, id) => evicted.Add((team, slot, id)));

        int removed = Bots.RemoveAll(b => b.FromScenario);
        var add = BaServer.Lobby.ScenarioSlots.BotsFromMeta(lobby.State, meta);
        Bots.AddRange(add);

        LobbySession sess = null;
        foreach (var x in Sessions.Values) if (ReferenceEquals(x.Lobby, lobby)) { sess = x; break; }
        foreach (var e in evicted)
        {
            var seat = WaitListSeat(lobby, e.clientId);
            var bc = sess?.Roster.Find(r => r.Id == e.clientId);
            if (bc != null) { bc.Team = seat.team; bc.Slot = seat.slot < 0 ? 0 : seat.slot; }
            Diag.Info("scenario slots: " + e.team + "[" + e.slot + "] 不可用 ⇒ client=" + e.clientId + " 挪候补 " + seat.team + "[" + seat.slot + "]");
        }

        foreach (var kv in meta.Slots)
        {
            if (kv.Key != TeamSide.Alpha && kv.Key != TeamSide.Bravo) continue;
            Country? pick = null;
            if (kv.Value != null)
                foreach (var ms in kv.Value)
                    if (ms?.AllowedCountries != null && ms.AllowedCountries.Length > 0 && ms.AllowedCountries[0] != Country.Random)
                    { pick = ms.AllowedCountries[0]; break; }
            if (pick == null) continue;
            if (lobby.State.Options.AllowedCountries == null)
                lobby.State.Options.AllowedCountries = new Dictionary<TeamSide, Country[]>();
            lobby.State.Options.AllowedCountries[kv.Key] = new[] { pick.Value };
            if (lobby.State.Teams.TryGetValue(kv.Key, out var tm))
            {
                tm.Country = pick.Value;
                if (tm.Slots != null) foreach (var sl in tm.Slots) sl.Country = pick.Value;
                if (tm.Clients != null) foreach (var ci in tm.Clients.Values) ci.Country = pick.Value;
            }
            Diag.Info("scenario team country: " + kv.Key + " = " + pick.Value + "（meta 声明）");
        }
        Diag.Info("scenario slots: applied name=" + meta.Name + " bots=" + add.Count + " stale=" + removed + " evicted=" + evicted.Count);
    }

    private static (TeamSide team, int slot) WaitListSeat(LobbyModel lobby, int clientId)
    {
        lobby.RemoveHuman(clientId);
        if (lobby.State.Teams.TryGetValue(TeamSide.NotDefined, out var t) && t.Slots != null)
            for (int i = 0; i < t.Slots.Length; i++)
            {
                var s = t.Slots[i];
                if (s == null || s.Status != LobbySlotStatus.Free) continue;
                s.Status = LobbySlotStatus.Occupied;
                s.ClientId = clientId;
                t.Clients[clientId] = lobby.InfoOf(clientId, "client" + clientId, TeamSide.NotDefined, i, false);
                return (TeamSide.NotDefined, i);
            }
        return (TeamSide.NotDefined, -1);
    }

    // 出站广播：逐客户端按视角翻译（22/24/21/205 的队字节）。
    public void BroadcastLobby(byte code, byte[] data) => BroadcastLobby(null, code, data);

    public void BroadcastLobby(LobbySession s, byte code, byte[] data)
    {
        var targets = s != null ? s.Roster : AllLobbyClients();
        // 2026-12-04 排障：「选完卡组弹回默认」需要知道服务端回了什么 ⇒ 每个下行都留一行 Tx（只加日志）。
        Diag.Tx("lobby-> code=" + code + " len=" + (data?.Length ?? 0) + " targets=" + targets.Count
                + " hex=" + Diag.Hex(data, 64));
        foreach (var c in targets) c.SendMessage(code, data, GalaxyDeliveryType.reliableOrdered);
    }

    // 广播给会话内**除 exceptId 以外**的人。70 专用。
    // 依据（2026-12-04，两条独立读数）：
    //   ① 官方抓包单人房 c2s 70 ×13 / s2c 70 ×9 ⇒ 官方**不把 70 回给发送者**；
    //   ② probe-duo 的 `lobby: 70 不回声给发送者` 在基线是 FAIL：回给发送者后客户端
    //      SetDeckInfo→ChangeClientDeck 会再发一次 ⇒ 真机日志里两张卡组 ~2s 一轮乒乓。
    // ⛔ 24 不走这里：官方抓包 20 上 / 20 下 ⇒ 24 是要回声给发送者的。
    public void BroadcastLobbyExcept(LobbySession s, int exceptId, byte code, byte[] data)
    {
        var targets = s != null ? s.Roster : AllLobbyClients();
        foreach (var c in targets)
        {
            if (c.Id == exceptId) continue;
            c.SendMessage(code, data, GalaxyDeliveryType.reliableOrdered);
        }
    }

    public void Send150ToAll() => Send150ToAll(null);

    public void Send150ToAll(LobbySession only)
    {
        foreach (var s in Sessions.Values)
        {
            if (only != null && s != only) continue;
            foreach (var c in s.Roster)
            {
                byte[] b = RoomCreationBytes(RoomHostFor(c), RoomPort, 0, s.InstanceId);
                c.SendMessage(MsgCodes.RoomCreation, b, GalaxyDeliveryType.reliableOrdered);
            }
        }
        Diag.Tx("-> 150 RoomCreation to session clients");
    }

    // 本机回环客户端→127.0.0.1（Porthole 不支持自己连自己的虚拟IP/hairpin）；外部→RoomHost。
    private string RoomHostFor(BaClient c)
    {
        string ip = c.IP ?? "";
        return (ip == "127.0.0.1" || ip == "::1" || ip.StartsWith("127.")) ? "127.0.0.1" : RoomHost;
    }

    public void RemoveClient(BaClient c)
    {
        if (Role == "lobby") { RemoveFromSession(c); return; }
        try { _instance?.RemoveClient(c); } catch (Exception ex) { Diag.Warn("RemoveClient: " + ex.Message); }
        _roster.Remove(c);
        _entered.Remove(c.Id);
        _liveIds.Remove(c.Id);
        if (_hostId == c.Id)
        {
            _hostId = _roster.Count > 0 ? _roster[0].Id : 0;
        }
        RebuildLobby();
    }

    // lobby：从所在会话摘除；会话空 → 实例 Sleep＋会话销毁。
    private void RemoveFromSession(BaClient c)
    {
        if (!_sessionOf.Remove(c.Id, out var s)) { _liveIds.Remove(c.Id); return; }
        try { s.Instance?.RemoveClient(c); } catch (Exception ex) { Diag.Warn("session RemoveClient: " + ex.Message); }
        s.Roster.Remove(c);
        s.Lobby.RemoveHuman(c.Id);
        _entered.Remove(c.Id);
        _liveIds.Remove(c.Id);
        if (s.HostId == c.Id)
        {
            s.HostId = s.Roster.Count > 0 ? s.Roster[0].Id : 0;
            if (s.HostId != 0) s.Lobby.SetHost(s.HostId, s.Roster[0].Name);
        }
        if (s.Roster.Count == 0)
        {
            try { s.Instance?.Sleep(); } catch (Exception ex) { Diag.Warn("session sleep: " + ex.Message); }
            Sessions.Remove(s.InstanceId);
            Diag.Info("session " + s.InstanceId + " empty -> discarded");
        }
        else SyncSession(s);
    }

    // 对局交接：lobby 落盘 → room 读（跨进程唯一口径；多厅同时开战时 match.bin 为最后发起者，room 单局限制）。
    public void WriteMatchFile() => WriteMatchFile(null);

    public void WriteMatchFile(LobbySession only)
    {
        try
        {
            var s = only ?? (Sessions.Count > 0 ? Sessions.Values.First() : null);
            if (s == null) return;
            var mt = new MatchTransfer
            {
                ScenarioMeta = s.Lobby?.State?.ScenarioMeta?.Serialize(),
                Map = s.Lobby?.State?.Options?.Map?.Serialize(),
                LobbyType = s.Roster.Count > 0 ? s.Roster[0].LobbyTypeByte : LobbyTypeByte,
                LobbyTimerMinutes = LobbyTimerMinutes,
            };
            foreach (var c in s.Roster)
            {
                // ★ 观察者转队（客户端硬闸，A 级）：SpectatorPanel.Initialize(ISIL120) 与
                //   NetworkCameraService.IsCameraAvailable 都要求本机 TeamSide==Spectators(100) 才启用观战 UI/相机；
                //   NotDefined(255)=候补席（官方 22 处理器语义）≠观察者。SpectatorMode≠NotDefined ⇒ 交接进 Spectators 队。
                bool spectating = c.SpectatorMode != TeamSide.NotDefined;
                int team = spectating ? (int)TeamSide.Spectators : (int)c.Team;
                if (spectating) Diag.Info("match handoff: client=" + c.Id + " spectating(mode=" + (int)c.SpectatorMode + ") team " + c.Team + " -> Spectators");
                mt.Players.Add(new MatchPlayer { Id = c.Id, Name = c.Name, Team = team, Slot = c.Slot, Deck = c.ShortDeck?.Serialize(), SpectatorMode = (int)c.SpectatorMode });
            }
            foreach (var b in Bots)
                mt.Bots.Add(new MatchBot { Team = (int)b.Team, Slot = b.Slot, BotId = b.BotId, Preset = b.Preset, NameIdx = b.NameIdx, Country = (int)b.Country });
            string path = Path.Combine(StateDir(), "match.bin");
            using var ms = new MemoryStream();
            ProtoBuf.Serializer.Serialize(ms, mt);
            File.WriteAllBytes(path, ms.ToArray());
            Diag.Info("match file written: " + path + " players=" + mt.Players.Count + " bots=" + mt.Bots.Count);
        }
        catch (Exception ex) { Diag.Err("WriteMatchFile: " + ex); }
    }

    public static MatchTransfer ReadMatchFile()
    {
        try
        {
            string path = Path.Combine(StateDir(), "match.bin");
            if (!File.Exists(path)) return null;
            using var ms = new MemoryStream(File.ReadAllBytes(path));
            return ProtoBuf.Serializer.Deserialize<MatchTransfer>(ms);
        }
        catch (Exception ex) { Diag.Warn("ReadMatchFile: " + ex.Message); return null; }
    }

    private static DateTime MatchFileStamp()
    {
        try
        {
            string path = Path.Combine(StateDir(), "match.bin");
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch { return DateTime.MinValue; }
    }

    public void Start()
    {
        Instance = this;
        GalaxyEvents.OnGalaxyConnect += OnGalaxyConnect;
        GalaxyEvents.OnGalaxyDisconnect += c => Diag.Info("disconnect id=" + c.Id);
        // ★ 补给点 spawn 走框架内部码 210（⛔ code 80），框架 CreateNetEntity 先调此钩子（GalaxyCoreServer:16688）。
        //   name=="Supply"→建补给实体（var3 服务端权威）；其余返回 null→框架默认 NetEntityStandard。
        GalaxyEvents.OnNetEntityInstantiate += OnNetEntityInstantiate;
        var config = new Config
        {
            IncomingMessage = this,
            // ★ Lidgren AppIdentifier 必须 == 客户端 Config.AppName = "BrokenArrowGameServer"
            //   （A 级三源：isil_1216 GalaxyNetworkController.txt:2113 ＋ AdaptiveRouting 两处＋官方抓包首报）。
            //   写 "BrokenArrow" 被 Lidgren 静默丢包（01:10 真机：Attempt 1/2/3，服务端 0 HAIL）。
            ServerName = "BrokenArrowGameServer",
            ListenPort = Port,
            AutoFlushSend = true,
            NetFrameRate = 20,
            DebugMode = true,
            SendBufferSize = 65536,
            ReceiveBufferSize = 131071,
            TransmissionUnitMax = 1200,
        };
        GalaxyCore.Start(config);
        Diag.Info("GalaxyCore started role=" + Role + " udp=" + Port + " (framework " + GalaxyCore.Version + ")");
        // ★ 2026-12-04：状态口 5001 与用户正在跑的服务端**必然冲突**（我起第二个 lobby 时实测：
        //   `SocketException 10048` 未捕获 ⇒ 整个 lobby 进程当场退出，探针以为"连不上"，看着像 22 条功能全坏）。
        //   ⇒ ① `BA_STATUS_PORT` 可改口；② 起不来只报错不退出（lobby 主链路照常服务）。
        if (Role == "lobby")
        {
            int statusPort = int.TryParse(Environment.GetEnvironmentVariable("BA_STATUS_PORT"), out int sp) && sp > 0 ? sp : 5001;
            try { HttpStatus.Start(statusPort); }
            catch (Exception ex)
            {
                Diag.Err("http-status 起不来（" + statusPort + "）: " + ex.Message
                    + " ⇒ 跨机 /lobby-status 不可用，大厅主链路继续");
            }
        }
    }

    // ── 审批：hail = ServerAuthMessage（protobuf，契约 127/572 已对官方样本验证）──
    private void OnGalaxyConnect(ApprovalConnection conn, byte[] data)
    {
        try
        {
            Diag.Info("HAIL from " + conn.GetIpPort() + " len=" + (data?.Length ?? 0) + " hex=" + Diag.Hex(data, 96));
            var auth = BaseMessage.Deserialize<ServerAuthMessage>(data);
            string token = auth?.Token;
            string lobbyName = auth?.CreationData?.Name;
            LobbyType lt = auth?.CreationData?.Type ?? LobbyType.Custom;
            Diag.Info("  hail: token=" + (token == null ? "(none)" : token.Length + "ch")
                + " lobbyName=" + (lobbyName ?? "(none)") + " lobbyType=" + (int)lt
                + " puid=" + (auth?.ProductUserId ?? "(none)") + " app=" + (auth?.AppVersion ?? "(none)"));

            // ★ id 必须 == /auth 的 Id（PlayerIds 注释里的 NRE 证据）
            // hybrid：official-auth 模式下 gate 已记 token→官方Id，优先查表（真实账号）；查不到回退 FNV（合成/探针）。
            int pid = ReadAuthId(token) is int mapped && mapped > 0 ? mapped : PlayerIds.FromToken(token);
            int id;
            if (pid > 0 && _liveIds.Add(pid)) id = pid;
            else { do { id = _nextFallbackId++; } while (!_liveIds.Add(id)); }

            var client = new BaClient
            {
                Role = Role,
                Hail = data,
                Token = token,
                LobbyName = lobbyName,
                LobbyTypeByte = (byte)lt,
            };
            client.Name = lobbyName ?? ReadAuthName(token) ?? ("player" + id);
            var approve = new ServerAuthApprove { ServerCompileData = "P2P 5.9.2", MutedUntil = 0 };
            conn.Approve(id, approve.Serialize(), client);
            Diag.Info("  approved id=" + id + " (token-derived=" + pid + ")");
        }
        catch (Exception ex) { Diag.Err("OnGalaxyConnect: " + ex); }
    }

    // 框架内部码 210 spawn 钩子：补给点（name=="Supply"）建自定义实体；其余 null→框架默认。
    private NetEntity OnNetEntityInstantiate(string name, byte[] data, BaseClient baseClient)
    {
        if (name == "Supply" && Role == "room" && Room != null)
            return Room.CreateSupplyEntity(data, baseClient);
        // ★ 导弹等框架实体默认 AlwaysVisible=false 被 octree 裁剪→远端看不到导弹。
        //   设 AlwaysVisible=true 保证全员收到 210/transform（21:24 真机互看不到导弹）。
        if (Role == "room" && Room?.CurrentInstance != null)
            return new NetEntityStandard(Room.CurrentInstance, default, default) { AlwaysVisible = true, initData = data };
        return null;
    }

    // ── internal=5 之后：进厅 / 进房 ──
    public void OnClientConfirmed(BaClient c)
    {
        if (!_entered.Add(c.Id)) { Diag.Warn("client " + c.Id + " confirmed twice"); return; }
        try
        {
            if (Role == "lobby") EnterLobby(c);
            else EnterRoom(c);
        }
        catch (Exception ex) { Diag.Err("Enter: " + ex); }
    }

    private void Register(BaClient c)
    {
        if (!_roster.Contains(c)) _roster.Add(c);
        if (_hostId == 0) _hostId = c.Id;
        Diag.Info("roster: " + _roster.Count + " client(s), host=" + _hostId);
    }

    // ★ 多厅：create hail（CreationData）→ 开新会话；join hail（JoinData.InstanceId）→ 进对应会话。
    //   2026-12-01 真机：A 已建房时 B 点创建被塞进 A 厅（旧实现单实例），官方样本即 B 自建厅。
    private void EnterLobby(BaClient c)
    {
        LobbySession s = null;
        int joinId = 0;
        try
        {
            var auth = c.Hail != null ? BaseMessage.Deserialize<ServerAuthMessage>(c.Hail) : null;
            joinId = auth?.JoinData?.InstanceId ?? 0;
        }
        catch (Exception ex) { Diag.Warn("hail decode (session): " + ex.Message); }
        if (joinId > 0 && Sessions.TryGetValue(joinId, out var js)) s = js;
        if (s == null)
        {
            s = NewSession(c);
            Diag.Info("lobby: new session inst=" + s.InstanceId + " name=" + s.Lobby.State.Name);
        }
        else
        {
            s.Roster.Add(c);
            Diag.Info("lobby: join session inst=" + s.InstanceId + " roster=" + s.Roster.Count);
        }
        _sessionOf[c.Id] = s;
        // 1v1 默认：首个真人 Alpha，第二个真人 Bravo（否则同队无法互相对战，2026-11-30 两机实测）
        var want = s.Roster.Count > 1 ? TeamSide.Bravo : TeamSide.Alpha;
        var seat = s.Lobby.MoveHuman(c.Id, c.Name, want, 0);
        c.Team = seat.team; c.Slot = seat.slot;
        // 官方口径：房主默认就绪（房主只有开始按钮），客人手动准备（20:3x 用户点名A房主无法准备）
        c.Ready = c.Id == s.HostId;
        s.Lobby.SetReady(c.Id, (byte)(c.Ready ? ClientLobbyStatus.Ready : ClientLobbyStatus.NotReady));
        SyncSession(s);

        // ★ 绝对座位（用户 2026-12-01 裁定：官方就是绝对座位）——202/27 一律绝对视图，不做视角交换。
        s.Instance.CustomDataBytes = s.Lobby.State.Serialize();
        s.Instance.Owner = s.HostId;            // ★ 必须在 AddClient 之前
        s.Instance.AddClient(c);
        Diag.Info("lobby join: id=" + c.Id + " seat=" + c.Team + "[" + c.Slot + "] ip=" + c.IP
            + " view=abs instId=" + s.InstanceId);

        // 27 = 当前状态那份 Options（绝对视图；⛔ 发默认份会把客户端 State.Options 覆盖回 Custom）
        byte[] o27 = s.Lobby.State.Options.Serialize();
        c.SendMessage(MsgCodes.LobbyOptions, o27, GalaxyDeliveryType.reliableOrdered);
        Diag.Tx("-> 27 LobbyOptions len=" + o27.Length + " lobbyType=" + s.Lobby.State.Options.LobbyType);

        // ★ 2026-12-01 真机 B 机国家面板反：202 的 Teams/AllowedCountries 是 map，客户端按枚举顺序配对
        //   会把两队国家错行；主机在线时靠 21（带显式 TeamSide）校正，但后进客户端收不到历史 21。
        //   ⇒ 新客进厅补发两只队的当前国家 21（绝对值，不带视角），让面板走 21 校正路径。
        SendCountriesTo(c, s);

        // 150 = RoomCreation：真实触发 = 房主 152(Launching)（LobbyCommands）；
        //   BA_LOBBY_AUTO150=1 仅供探针（进厅即发）。
        if (Environment.GetEnvironmentVariable("BA_LOBBY_AUTO150") == "1")
        {
            byte[] b150 = RoomCreationBytes(RoomHostFor(c), RoomPort, 0, s.InstanceId);
            c.SendMessage(MsgCodes.RoomCreation, b150, GalaxyDeliveryType.reliableOrdered);
            Diag.Tx("-> 150 RoomCreation (auto) len=" + b150.Length + " hex=" + Diag.Hex(b150));
        }
    }

    // 给单个客户端补发两只队的当前国家（21，显式 TeamSide，绝对值）。只补非 Random 的队。
    private static void SendCountriesTo(BaClient c, LobbySession s)
    {
        var opts = s?.Lobby?.State?.Options;
        if (opts?.AllowedCountries == null) return;
        foreach (var team in new[] { TeamSide.Alpha, TeamSide.Bravo })
        {
            if (!opts.AllowedCountries.TryGetValue(team, out var pool) || pool == null || pool.Length == 0) continue;
            if (pool[0] == Country.Random) continue;
            var msg = new LobbyTeamCountriesFilter { TeamSide = team, Countries = new[] { pool[0] } };
            var bytes = msg.Serialize();
            c.SendMessage(MsgCodes.LobbyChangeTeamCountriesFilter, bytes, GalaxyDeliveryType.reliableOrdered);
            Diag.Tx("-> 21 LobbyTeamCountriesFilter team=" + team + " country=" + pool[0] + " (join sync)");
        }
    }

    private LobbySession NewSession(BaClient c)
    {
        int id = InstanceId;
        InstanceId++;
        var s = new LobbySession
        {
            Lobby = LobbyModel.Build(c.Id, c.Name, c.LobbyName ?? "local lobby", (LobbyType)c.LobbyTypeByte),
            HostId = c.Id,
        };
        s.Roster.Add(c);
        s.Instance = new BaInstance
        {
            Role = Role,
            Name = "Lobby",
            Id = id,
            Type = 11,                    // 官方抓包：大厅 202 f6=11
            MaxClients = 16,
            AutoUpdateClientsInfo = true,
            AutoChangeOwner = true,
            AutoClose = true,
            Visible = false,
            CustomDataBytes = s.Lobby.State.Serialize(),
        };
        GalaxyCore.Instances.Create(s.Instance);   // 注册＋初始化（AutoClose 才生效）
        Sessions[id] = s;
        return s;
    }

    private void EnterRoom(BaClient c)
    {
        if (Room == null) Room = new RoomNS.RoomController(this);   // ★ 必须在座位交接之前
        // ★ 2026-12-01 单人+AI 第二局遮罩不撤：上一局的人还在 roster 时，room 不重建、phase/_battleSwitched
        //   还是上一局的 ⇒ 154 被 `!_battleSwitched` 挡掉、永远不发 152=1。改：match.bin 时间戳一变就重开一局。
        DateTime stamp = MatchFileStamp();
        bool newMatch = stamp != _matchStamp;
        if (newMatch) _matchStamp = stamp;
        if (_roster.Count == 0 || newMatch)
        {
            var mt = ReadMatchFile();
            if (mt != null)
            {
                if (newMatch && _instance != null) Room?.NewMatch();   // 第二局起：清 phase/_battleSwitched/_loaded1
                ScenarioMeta meta = mt.ScenarioMeta != null ? BaseMessage.Deserialize<ScenarioMeta>(mt.ScenarioMeta) : null;
                Map map = mt.Map != null ? BaseMessage.Deserialize<Map>(mt.Map) : null;
                var seats = new Dictionary<int, (TeamSide team, int slot, ClientShortDeck deck, TeamSide spec)>();
                foreach (var p in mt.Players)
                    seats[p.Id] = ((TeamSide)p.Team, p.Slot, p.Deck != null ? BaseMessage.Deserialize<ClientShortDeck>(p.Deck) : null, (TeamSide)p.SpectatorMode);
                Room?.SetMatchData(meta, map, (LobbyType)mt.LobbyType, seats, mt.Bots, mt.LobbyTimerMinutes);
                Diag.Info("room: match file loaded players=" + mt.Players.Count + " bots=" + mt.Bots.Count + " type=" + mt.LobbyType + " newMatch=" + newMatch);
            }
        }
        if (Room != null && Room.Seats.TryGetValue(c.Id, out var seat))
        {
            c.Team = seat.team; c.Slot = seat.slot; c.ShortDeck = seat.deck; c.SpectatorMode = seat.spec;
        }
        Register(c);
        if (_instance == null)
        {
            Room.NewMatch();
            var rs = RoomNS.RoomModel.Build(_hostId, _roster, RoomSeedOf(), RoomFightIdOf(), RoomStatus.WaitClients, Room.MatchMeta, Room.MatchMap, Room.MatchType, Room.MatchBots);
            _instance = new BaInstance
            {
                Role = Role,
                Name = "Battle",
                Type = 20,                    // 官方抓包：进房 202 Type=20（WaitingRoom）
                MaxClients = 16,
                AutoUpdateClientsInfo = true,
                AutoChangeOwner = true,
                AutoClose = true,
                Visible = false,
                CustomDataBytes = rs.Serialize(),
            };
            _instance.SetFrameRate(1);        // 官方：进房 FrameRate=1
            GalaxyCore.Instances.Create(_instance);
        }
        else
        {
            // ★ 对称完整状态：成员变化时重建实例，人人拿唯一一份含全员的202。
            //   增量发RoomState会使先到者玩家表缺后到者（A看不到B/B经济错/显示错），违反房主/成员对称性。
            //   重建后每个客户端在新实例只收一次202（无重入双发），玩家表一致。
            var rs = RoomNS.RoomModel.Build(_hostId, _roster, RoomSeedOf(), RoomFightIdOf(), RoomStatus.WaitClients, Room.MatchMeta, Room.MatchMap, Room.MatchType, Room.MatchBots);
            var old = _instance;
            _instance = new BaInstance
            {
                Role = Role, Name = "Battle", Type = 20, MaxClients = 16,
                AutoUpdateClientsInfo = true, AutoChangeOwner = true, AutoClose = true, Visible = false,
                CustomDataBytes = rs.Serialize(),
            };
            _instance.SetFrameRate(1);
            GalaxyCore.Instances.Create(_instance);
            _instance.Owner = _hostId;
            foreach (var rc in _roster.ToArray()) { _instance.AddClient(rc); Room.OnEntered(rc, _instance); }
            try { old.Sleep(); } catch (Exception ex) { Diag.Warn("old inst sleep: " + ex.Message); }
            Diag.Info("room: instance rebuilt (symmetric state) clients=" + _roster.Count);
            return;
        }
        _instance.Owner = _hostId;
        _instance.AddClient(c);
        Room.OnEntered(c, _instance);
        Diag.Info("room join: id=" + c.Id + " instId=" + _instance.Id + " roster=" + _roster.Count);
    }

    // 仿框架 SussesIncoming（GalaxyCoreServer:2280-2307）向所有在房客户端重发 enterInInstance(202)，
    // 携带最新 RoomState，使先到者重建 player 字典（LoadTeamsAndPlayers）。
    public void RefreshRoomClients(int skipId = 0)
    {
        if (_instance == null) return;
        var info = new InstanceInfo
        {
            Id = _instance.Id,
            MaxClients = _instance.MaxClients,
            Name = _instance.Name,
            Type = _instance.Type,
            FrameRate = (byte)_instance.FrameRate,
            Clients = _roster.Count,
            Owner = _instance.Owner,
            InstanceConnectionHealthSupported = true,
            CustomData = _instance.InstanceInfo(),
        };
        var confirm = new MessEnterInstanceConfirm { InstanceInfo = info };
        byte[] data = confirm.Serialize();
        if (!TryResolve202Api(out var mi, out string why))
        {
            Diag.Err("refresh202: " + why + " ⇒ 成员变化后 202 不会重建（客户端玩家表会不同步）");
            return;
        }
        try { mi.Invoke(_instance, new object[] { (byte)202, (byte)0, data, GalaxyDeliveryType.reliableOrdered, false, 20, false }); }
        catch (Exception ex) { Diag.Err("refresh202: 反射调用失败: " + ex.Message); return; }
        Diag.Info("room: refresh 202 to " + _roster.Count + " client(s)");
    }

    // 202（enterInInstance confirm）只能走 internal 通道，而 SDK 里这条通道**没有 public 入口**：
    //   · `BaseClient` 只有 public `SendMessage`（会包成 `MessRouteNetEntity` ⇒ 走 internal=2，不是 202）；
    //   · `BaseClient.Transport` 是 **internal**（`galaxycore_src:260`），`IClientTransport.SendInternalMessage`
    //     也拿不到；`Instance.SendInternalMessageToAll` 同样 internal（`:2548`）。
    // ⇒ 只能反射。⚠ 但反射的失败模式很坏：原来拿不到方法只打一条 `Diag.Warn` 就**静默不发**，
    //   SDK 一改签名，"成员变化→重建 202"这条链会无声失效。这里改成：**缓存解析结果 + 失败打 Err**，
    //   并给 `SelfTest` 一条闸（`SDK 内部 202 通道可解析`），让它红在明面上。
    private static System.Reflection.MethodInfo _miSend202;
    private static bool _miSend202Resolved;

    public static bool TryResolve202Api(out System.Reflection.MethodInfo mi, out string why)
    {
        if (!_miSend202Resolved)
        {
            _miSend202 = typeof(Instance).GetMethod("SendInternalMessageToAll",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
                null,
                new[] { typeof(byte), typeof(byte), typeof(byte[]), typeof(GalaxyDeliveryType), typeof(bool), typeof(int), typeof(bool) },
                null);
            _miSend202Resolved = true;
        }
        mi = _miSend202;
        why = mi == null ? "Instance.SendInternalMessageToAll(byte,byte,byte[],GalaxyDeliveryType,bool,int,bool) 在 SDK 里找不到" : "";
        return mi != null;
    }

    // 控制器私有状态的只读桥（首份 202 用）
    private int RoomSeedOf() => Room != null ? Room.Seed : 0;
    private long RoomFightIdOf() => Room != null ? Room.FightId : 0;

    public static byte[] RoomCreationBytes(string host, int port, int proxyPort, int instanceId)
    {
        var bg = new BitGalaxy();
        bg.WriteValue(host);
        bg.WriteValue(port);
        bg.WriteValue(proxyPort);
        bg.WriteValue(instanceId);
        byte[] arr = bg.Data;
        if (arr.Length != bg.LengthBytes) Array.Resize(ref arr, bg.LengthBytes);
        return arr;
    }

    public void OnClientGone(BaClient c)
    {
        if (Role == "lobby") { RemoveFromSession(c); return; }
        _liveIds.Remove(c.Id);
        _roster.Remove(c);
        _entered.Remove(c.Id);
        if (_hostId == c.Id)
            _hostId = _roster.Count > 0 ? _roster[0].Id : 0;
        Diag.Info("roster after leave: " + _roster.Count + " host=" + _hostId);
        if (Role == "room") { Room?.OnClientGone(); if (_roster.Count == 0) _instance = null; return; }
    }

    public void OnClientEntered(BaseClient bc) => Diag.Info("enter confirmed (199): client=" + bc.Id);

    // internal=0 游戏层消息（routeServer）
    public void IncomingMessage(byte code, byte[] data, BaseClient client)
    {
        Diag.Rx("<- game(internal=0) code=" + code + " len=" + (data?.Length ?? 0) + " hex=" + Diag.Hex(data, 96) + " from=" + client.Id);
    }

    // routeInstance(1) 消息入口
    public void OnInstanceMessage(BaInstance inst, byte code, byte[] data, BaseClient client)
    {
        Diag.Rx("<- inst code=" + code + " len=" + (data?.Length ?? 0) + " hex=" + Diag.Hex(data, 256) + " from=" + client.Id);
        if (Role == "room") { Room?.OnMessage(code, data, client); return; }
        LobbyCommands.Handle(this, code, data, client);
    }

    // 帧线程（BaInstance.Update）
    public void OnInstanceUpdate()
    {
        try { Room?.Tick(); } catch (Exception ex) { Diag.Err("room tick: " + ex); }
    }
}