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

    private readonly List<BaClient> _roster = new();
    private readonly HashSet<int> _liveIds = new();
    private readonly HashSet<int> _entered = new();
    private int _nextFallbackId = 1;
    private int _hostId;
    private LobbyModel _lobby;
    private BaInstance _instance;
    public RoomNS.RoomController Room;
    public IReadOnlyList<BaClient> Roster => _roster;
    public int HostId => _hostId;
    public LobbyModel Lobby => _lobby;
    public readonly List<BaBot> Bots = new();
    private int _nextBotId = 1001;
    public int NextBotId() => _nextBotId++;
    public byte LobbyTypeByte => _roster.Count > 0 ? _roster[0].LobbyTypeByte : (byte)LobbyType.Skirmish;
    public int LobbyTimerMinutes;
    public BaClient FindClient(int id) => _roster.Find(c => c.Id == id);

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
        catch { return null; }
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
        catch { return null; }
    }

    public static string StateDir()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string d = Path.Combine(root, "state");
        Directory.CreateDirectory(d);
        return d;
    }

    public void RebuildLobby()
    {
        if (_lobby == null || _instance == null) return;
        _lobby.StampAllowedCountries();
        _instance.CustomDataBytes = _lobby.State.Serialize();
    }

    public void BroadcastLobby(byte code, byte[] data)
    {
        foreach (var c in _roster) c.SendMessage(code, data, GalaxyDeliveryType.reliableOrdered);
    }

    public void Send150ToAll()
    {
        if (_instance == null) return;
        foreach (var c in _roster)
        {
            byte[] b = RoomCreationBytes(RoomHostFor(c), RoomPort, 0, _instance.Id);
            c.SendMessage(MsgCodes.RoomCreation, b, GalaxyDeliveryType.reliableOrdered);
        }
        Diag.Tx("-> 150 RoomCreation to " + _roster.Count + " client(s) (Launching, per-client host)");
    }

    // 本机回环客户端→127.0.0.1（Porthole 不支持自己连自己的虚拟IP/hairpin）；外部→RoomHost。
    private string RoomHostFor(BaClient c)
    {
        string ip = c.IP ?? "";
        return (ip == "127.0.0.1" || ip == "::1" || ip.StartsWith("127.")) ? "127.0.0.1" : RoomHost;
    }

    public void RemoveClient(BaClient c)
    {
        try { _instance?.RemoveClient(c); } catch (Exception ex) { Diag.Warn("RemoveClient: " + ex.Message); }
        _roster.Remove(c);
        _entered.Remove(c.Id);
        _liveIds.Remove(c.Id);
        _lobby?.RemoveHuman(c.Id);
        if (_hostId == c.Id)
        {
            _hostId = _roster.Count > 0 ? _roster[0].Id : 0;
            if (_hostId != 0) _lobby?.SetHost(_hostId, _roster[0].Name);
        }
        RebuildLobby();
    }

    // 对局交接：lobby 落盘 → room 读（跨进程唯一口径）
    public void WriteMatchFile()
    {
        try
        {
            var mt = new MatchTransfer
            {
                ScenarioMeta = _lobby?.State?.ScenarioMeta?.Serialize(),
                Map = _lobby?.State?.Options?.Map?.Serialize(),
                LobbyType = LobbyTypeByte,
                LobbyTimerMinutes = LobbyTimerMinutes,
            };
            foreach (var c in _roster)
            {
                // ★ 观察者转队（客户端硬闸，A 级）：SpectatorPanel.Initialize(ISIL120) 与
                //   NetworkCameraService.IsCameraAvailable 都要求本机 TeamSide==Spectators(100) 才启用观战 UI/相机；
                //   NotDefined(255)=候补席（官方 22 处理器语义）≠观察者。SpectatorMode≠NotDefined ⇒ 交接进 Spectators 队。
                //   官方主机构建房间的代码不在客户端 dump（服务器侧），转换点落 match 交接＝服务端裁决（推断口径，真机验）。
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
        if (Role == "lobby") HttpStatus.Start(5001);   // G3 跨机活厅查询口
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

    private void EnterLobby(BaClient c)
    {
        Register(c);
        if (_lobby == null)
        {
            _lobby = LobbyModel.Build(_hostId, c.Name, c.LobbyName ?? "local lobby",
                (LobbyType)c.LobbyTypeByte);
        }
        // 1v1 默认：首个真人 Alpha，第二个真人 Bravo（否则同队无法互相对战，2026-11-30 两机实测）
        var want = _roster.Count > 1 ? TeamSide.Bravo : TeamSide.Alpha;
        var seat = _lobby.MoveHuman(c.Id, c.Name, want, 0);
        c.Team = seat.team; c.Slot = seat.slot;
        // 官方口径：房主默认就绪（房主只有开始按钮），客人手动准备（20:3x 用户点名A房主无法准备）
        c.Ready = c.Id == _hostId;
        _lobby.SetReady(c.Id, (byte)(c.Ready ? ClientLobbyStatus.Ready : ClientLobbyStatus.NotReady));

        byte[] custom = _lobby.State.Serialize();
        if (_instance == null)
        {
            _instance = new BaInstance
            {
                Role = Role,
                Name = "Lobby",
                Id = InstanceId,
                Type = 11,                    // 官方抓包：大厅 202 f6=11
                MaxClients = 16,
                AutoUpdateClientsInfo = true,
                AutoChangeOwner = true,
                AutoClose = true,
                Visible = false,
                CustomDataBytes = custom,
            };
            GalaxyCore.Instances.Create(_instance);   // 注册＋初始化（AutoClose 才生效）
        }
        // 客户端大厅按本地队伍翻转友敌标签（A/B字母固定），⛔ 不交换队伍（交换=双重翻转）。
        _instance.CustomDataBytes = custom;
        _instance.Owner = _hostId;            // ★ 必须在 AddClient 之前（AddClient 立即触发 202）
        _instance.AddClient(c);
        Diag.Info("lobby join: id=" + c.Id + " seat=" + c.Team + "[" + c.Slot + "] ip=" + c.IP + " 202len=" + custom.Length + " instId=" + _instance.Id);

        // 27 = 当前状态那份 Options（⛔ 发默认份会把客户端 State.Options 覆盖回 Custom）
        byte[] o27 = _lobby.State.Options.Serialize();
        c.SendMessage(MsgCodes.LobbyOptions, o27, GalaxyDeliveryType.reliableOrdered);
        Diag.Tx("-> 27 LobbyOptions len=" + o27.Length + " lobbyType=" + _lobby.State.Options.LobbyType);

        // 150 = RoomCreation：真实触发 = 房主 152(Launching)（LobbyCommands）；
        //   BA_LOBBY_AUTO150=1 仅供探针（进厅即发）。
        if (Environment.GetEnvironmentVariable("BA_LOBBY_AUTO150") == "1")
        {
            byte[] b150 = RoomCreationBytes(RoomHostFor(c), RoomPort, 0, _instance.Id);
            c.SendMessage(MsgCodes.RoomCreation, b150, GalaxyDeliveryType.reliableOrdered);
            Diag.Tx("-> 150 RoomCreation (auto) len=" + b150.Length + " hex=" + Diag.Hex(b150));
        }
    }

    private void EnterRoom(BaClient c)
    {
        if (Room == null) Room = new RoomNS.RoomController(this);   // ★ 必须在座位交接之前
        // 首个客户端：读 lobby 落盘的对局交接（场景/地图/房型/座位/AI）
        if (_roster.Count == 0)
        {
            var mt = ReadMatchFile();
            if (mt != null)
            {
                ScenarioMeta meta = mt.ScenarioMeta != null ? BaseMessage.Deserialize<ScenarioMeta>(mt.ScenarioMeta) : null;
                Map map = mt.Map != null ? BaseMessage.Deserialize<Map>(mt.Map) : null;
                var seats = new Dictionary<int, (TeamSide team, int slot, ClientShortDeck deck, TeamSide spec)>();
                foreach (var p in mt.Players)
                    seats[p.Id] = ((TeamSide)p.Team, p.Slot, p.Deck != null ? BaseMessage.Deserialize<ClientShortDeck>(p.Deck) : null, (TeamSide)p.SpectatorMode);
                Room?.SetMatchData(meta, map, (LobbyType)mt.LobbyType, seats, mt.Bots, mt.LobbyTimerMinutes);
                Diag.Info("room: match file loaded players=" + mt.Players.Count + " bots=" + mt.Bots.Count + " type=" + mt.LobbyType);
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
        // 框架 SendInternalMessageToAll 为 internal，反射调用（202 需走 internal 通道）
        var m = typeof(Instance).GetMethod("SendInternalMessageToAll",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
            null, new[] { typeof(byte), typeof(byte), typeof(byte[]), typeof(GalaxyDeliveryType), typeof(bool), typeof(int), typeof(bool) }, null);
        if (m != null) m.Invoke(_instance, new object[] { (byte)202, (byte)0, data, GalaxyDeliveryType.reliableOrdered, false, 20, false });
        else Diag.Warn("refresh202: SendInternalMessageToAll not found");
        Diag.Info("room: refresh 202 to " + _roster.Count + " client(s)");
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
        _liveIds.Remove(c.Id);
        _roster.Remove(c);
        _entered.Remove(c.Id);
        _lobby?.RemoveHuman(c.Id);
        if (_hostId == c.Id)
        {
            _hostId = _roster.Count > 0 ? _roster[0].Id : 0;
            if (_hostId != 0) _lobby?.SetHost(_hostId, _roster[0].Name);
        }
        Diag.Info("roster after leave: " + _roster.Count + " host=" + _hostId);
        if (Role == "room") { Room?.OnClientGone(); if (_roster.Count == 0) _instance = null; return; }
        if (_roster.Count == 0)
        {
            // 房空 ⇒ 丢状态丢实例（下一个客户端必须拿全新实例，否则转圈不回 199）
            try { _instance?.Sleep(); } catch (Exception ex) { Diag.Warn("instance sleep: " + ex.Message); }
            _instance = null;
            _lobby = null;
            Diag.Info("roster empty -> state discarded");
        }
        else if (_instance != null)
        {
            _instance.CustomDataBytes = _lobby.State.Serialize();
        }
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
        if (_lobby != null) LobbyCommands.Handle(this, code, data, client);
    }

    // 帧线程（BaInstance.Update）
    public void OnInstanceUpdate()
    {
        try { Room?.Tick(); } catch (Exception ex) { Diag.Err("room tick: " + ex); }
    }
}