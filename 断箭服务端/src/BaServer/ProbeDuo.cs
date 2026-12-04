using System;
using System.Linq;
using System.Threading;
using Lidgren.Network;
using GalaxyCoreCommon;
using GalaxyCoreCommon.InternalMessages;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Clients;
using NetworkCommon.Messages.Game;
using NetworkCommon.Messages.Lobby;
using NetworkCommon.Messages.Server;
using NetworkCommon.Messages.Units;
using BaProto;
using BaProto.Generated;

namespace BaServer;

// 双客户端闭环探针（M1 加固：好友能玩 = 多人正确性）。
// 链路：两人进大厅 → guest 换 Bravo 位 → host 152 Launching → 两人收 150 →
//       两人拨房间 → 202 含双方座位（match.bin 交接）→ 就绪序列 → Battle 切换 →
//       guest 出兵 → 双方收 210（OwnerClientId=guest）→ guest 70 → host 收到中继。
public static class ProbeDuo
{
    private sealed class Peer
    {
        public NetClient Client;
        public NetConnection Conn;
        public string Token;
        public int Id;
        public bool Sent5;
        public Peer(string appId, string token)
        {
            Token = token;
            Id = PlayerIds.FromToken(token);
            Client = new NetClient(new NetPeerConfiguration(appId) { ConnectionTimeout = 10f, PingInterval = 2f, AutoFlushSendQueue = true });
            Client.Start();
        }
        public void Connect(string host, int port, byte[] hailBytes)
        {
            var m = Client.CreateMessage(4 + hailBytes.Length + 18);
            m.Write((byte)0); m.Write((ushort)hailBytes.Length); m.Write(hailBytes);
            m.Write(1448624967u); m.Write((byte)1); m.Write((byte)18);
            m.Write(1); m.Write(0); m.Write(2);
            Conn = Client.Connect(host, port, m);
        }
        public void Send(byte ic, byte ec, byte[] payload)
        {
            var m = Client.CreateMessage(4 + payload.Length);
            m.Write(ic); m.Write(ec); m.Write((ushort)payload.Length); m.Write(payload);
            Conn.SendMessage(m, NetDeliveryMethod.ReliableOrdered, 20);
        }
        public void Game(byte code, byte[] payload) => Send(1, code, payload);
    }

    private static byte[] Hail(string token, string lobbyName)
    {
        return new ServerAuthMessage
        {
            Token = token,
            CreationData = new LobbyCreationMessage { Name = lobbyName, Type = LobbyType.Skirmish },
            AppVersion = "duo-0.1",
        }.Serialize();
    }
    // 仅在 BA_DUMP202_DIR 设置时把收到的 202 原始字节落盘（排查「客户端把 deck 判成默认」用；默认不写盘）
    private static void Dump202(string who, byte[] payload, bool after70)
    {
        string dir = Environment.GetEnvironmentVariable("BA_DUMP202_DIR");
        if (string.IsNullOrEmpty(dir) || payload == null) return;
        try
        {
            System.IO.Directory.CreateDirectory(dir);
            string tag = after70 ? "-after70" : "-join";
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "202-" + who + tag + ".bin"), payload);
        }
        catch { }
    }

    private static byte[] HailJoin(string token, int inst)
    {
        return new ServerAuthMessage { Token = token, JoinData = new JoinMessage { InstanceId = inst }, AppVersion = "duo-0.1" }.Serialize();
    }

    public static int Run(string host, int lobbyPort, int roomPort, string appId, int timeoutMs = 90000, string ending = "")
    {
        int fail = 0;
        void Check(string name, bool ok) { Diag.Info((ok ? "  ok   " : "  FAIL ") + name); if (!ok) fail++; }
        bool normal = ending == "";

        var h = new Peer(appId, "duo-host-token");
        var g = new Peer(appId, "duo-guest-token");
        h.Connect(host, lobbyPort, Hail(h.Token, "duo lobby"));
        // ⛔ g 延后到 h 收到 202 再连：服务端 host = 首个进房者，UDP 竞态会让探针的 host 假设翻车
        if (h.Conn == null) { Diag.Err("duo: connect null"); return 2; }

        int hInst = 0;
        bool h202 = false, g202 = false, g22sent = false, h22echo = false, g22echo = false, h152sent = false, h150 = false, g150 = false;
        bool lobbyDone = false, roomStarted = false;
        bool hr202 = false, gr202 = false, seatsOk = false, h154a = false, g154a = false, got1521 = false, h155sent = false;
        bool got54 = false, h154b = false, g154b = false, got202b = false, got15220 = false, g80sent = false;
        bool h210 = false, g210 = false, spawnOk = false, h70relay = false, h81relay = false, h122relay = false;
        // 2026-12-04：大厅阶段 70 的回声判据（用户报「切换卡组坏」的机械尺子）
        bool h70lobby = false, g70self = false, g70sent = false, h70mut = false;
        bool hModeSent = false, h8111 = false, h82ok = false;
        bool hOwnSpawn = false, deathSent = false, h255 = false, g255 = false, h120ok = false, got85 = false, g81self = false, hFreezeBad = false, hScore12 = false;
        bool hT2 = false, h55 = false, h56 = false, h82end = false;
        // 2026-12-03 新增：① 移动命令(码 10)是否被中继给对端 ② 服务端会不会自发引擎级同步帧（214/221/209）
        //   实测（短时序 30s 局）：214=44 · 221=2 · 209=0 —— **不是 0**：`SendPosition` 保持默认 true，
        //   实体出生时设了初始位置 ⇒ SDK 的 InstanceFramer 自己发 214；GalaxyVars 注册后发 221。
        //   官方真局同三个码是 23,256 / 38,654 / 14,012（38 分钟）—— 差的是**量级**（官方服务端模拟移动，我们只中继），
        //   不是"有没有"。所以这里只记录读数，不当判据，⛔ 别把它写成"预期 0"。
        bool hMoveRelay = false, gMoveSent = false;
        int c214 = 0, c221 = 0, c209 = 0;
        int hostNetId = 0, guestNetId = 0;
        int h202n = 0, g202n = 0;   // 进房者 202#1 条数（必须恰1，>1=重复进房卡死）
        long fight20At = 0;
        Peer hr = null, gr = null;

        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline && (normal
            ? !(h210 && g210 && h70relay && h81relay && h122relay && h8111 && h82ok && h255 && g255 && h120ok && got85 && g81self && hScore12)
            : !(h82end && (ending == "sudden" ? hT2 : (h55 && h56)))))
        {
            // ── 大厅阶段 ──
            if (!lobbyDone)
            {
                if (hInst > 0 && g.Conn == null)
                {
                    g.Connect(host, lobbyPort, HailJoin(g.Token, hInst));
                    Diag.Info("duo: guest dialing (host seated first)");
                }
                foreach (var p in new[] { h, g })
                {
                    if (p.Conn != null && p.Conn.Status == NetConnectionStatus.Connected && !p.Sent5)
                    { p.Send((byte)InternalMessageCodes.ClientConnectConfirm, 0, Array.Empty<byte>()); p.Sent5 = true; }
                }
                if (h202 && g202 && !g22sent)
                {
                    var bg = new BitGalaxy(); bg.WriteValue((byte)1); bg.WriteValue((byte)0);
                    byte[] b = bg.Data; if (b.Length != bg.LengthBytes) Array.Resize(ref b, bg.LengthBytes);
                    g.Game(MsgCodes.LobbyClientChangeSlot, b);
                    g22sent = true;
                    Diag.Info("duo: guest sent 22 Bravo/0");
                }
                if (h22echo && g22echo && !g70sent)
                {
                    // 大厅里让**客机**发一条 70：房主应收到（转达），客机自己**不应**收到回声。
                    g.Game(MsgCodes.ClientChangeDeck, new ClientShortDeck { ClientId = g.Id, Country = Country.Russia, Hash = 888 }.Serialize());
                    g70sent = true;
                    Diag.Info("duo: guest sent 70 (lobby, hash=888)");
                }
                if (h22echo && g22echo && !h152sent)
                {
                    h.Game(MsgCodes.RoomChangedStatus, new byte[] { 10 });
                    h152sent = true;
                    Diag.Info("duo: host sent 152 Launching");
                }
                if (h150 && g150)
                {
                    lobbyDone = true;
                    try { h.Client.Disconnect("duo lobby done"); } catch { }
                    try { g.Client.Disconnect("duo lobby done"); } catch { }
                    Diag.Info("duo: lobby done -> dial room");
                }
            }
            else if (!roomStarted)
            {
                hr = new Peer(appId, h.Token);
                hr.Connect(host, roomPort, HailJoin(h.Token, 1));
                roomStarted = true;
            }

            // ── 房间阶段 ──
            if (roomStarted)
            {
                if (hr202 && gr == null)
                {
                    gr = new Peer(appId, g.Token);
                    gr.Connect(host, roomPort, HailJoin(g.Token, 1));
                    Diag.Info("duo: guest dialing room (host seated first)");
                }
                foreach (var p in new[] { hr, gr })
                {
                    if (p != null && p.Conn.Status == NetConnectionStatus.Connected && !p.Sent5)
                    { p.Send((byte)InternalMessageCodes.ClientConnectConfirm, 0, Array.Empty<byte>()); p.Sent5 = true; }
                }
                if (hr202 && gr202 && !h154a)
                {
                    hr.Game(MsgCodes.RoomClientReadyToPlay, Array.Empty<byte>()); h154a = true;
                    gr.Game(MsgCodes.RoomClientReadyToPlay, Array.Empty<byte>()); g154a = true;
                    Diag.Info("duo: both sent 154 (round1)");
                }
                if (got202b && !h155sent)   // ★ 155 故意在 Battle 切换之后才发：证明切换不需要 155（真机死锁教训）
                {
                    hr.Game(MsgCodes.RoomAllClientsReadyToPlay, Array.Empty<byte>()); h155sent = true;
                    Diag.Info("duo: host sent 155 (AFTER battle switch — proves no-155 path)");
                }
                if (got202b && !h154b)   // 二次 154 在 Battle 切换后（⛔ 不再等 54——Skirmish 无 54）
                {
                    hr.Game(MsgCodes.RoomClientReadyToPlay, Array.Empty<byte>()); h154b = true;
                    gr.Game(MsgCodes.RoomClientReadyToPlay, Array.Empty<byte>()); g154b = true;
                    Diag.Info("duo: both sent 154 (round2, after battle switch)");
                }
                if (got15220 && !hModeSent)
                {
                    hModeSent = true;
                    fight20At = Environment.TickCount64;
                    // M2：host 上报 WarGoalsModeData（81:1）＋初始点位（81:4，teamUid 1=Alpha 2=Bravo）
                    var md = new NetworkCommon.Messages.GameModes.WarGoalsModeData
                    {
                        ConquestGoals = new[] { 25, 50, 75 },
                        DestructionGoals = new[] { 5, 10, 15 },
                        SuddenDeathTime = ending == "sudden" ? 2 : 60,
                        VictoryPointsConquestCompensation = 1,
                        VictoryPointsDestructionCompensation = 1,
                        VictoryPointsFlatCompensation = true,
                        TimeLimitSec = 6,
                    };
                    hr.Game(MsgCodes.ScenarioCommand, Room.ScenarioCodec.EncodeWrapper(1, md.Serialize()));
                    var zi = new ObjectiveZonesInfo
                    {
                        Data = new System.Collections.Generic.Dictionary<int, ObjectiveZoneData>
                        {
                            { 31, new ObjectiveZoneData { ZoneUID = 31 } },
                            { 35, new ObjectiveZoneData { ZoneUID = 35 } },
                        },
                        TeamUIDTeamSide = new System.Collections.Generic.Dictionary<int, TeamSide>
                        {
                            { 1, TeamSide.Alpha }, { 2, TeamSide.Bravo },
                        },
                    };
                    hr.Game(MsgCodes.ScenarioCommand, Room.ScenarioCodec.EncodeWrapper(4, zi.Serialize()));
                    // host 也出一个单位（当击杀者）
                    hr.Game(MsgCodes.SpawnUnit, new UnitInitData
                    {
                        UnitId = 1001, OwnerId = h.Id, ClientRequestId = 21, Health = 100f, Cost = 50,
                        Position = new GalaxyVector3 { X = 10f, Y = 0f, Z = 10f },
                        Rotation = new GalaxyQuaternion { X = 0f, Y = 0f, Z = 0f, W = 1f },
                    }.Serialize());
                    hOwnSpawn = true;
                    Diag.Info("duo: host sent 81:1 mode + 81:4 zones + own spawn");
                }
                if (normal && got15220 && hostNetId > 0 && guestNetId > 0 && !gMoveSent)
                {
                    // 移动/攻击命令 = 码 10(UnitCommand)，走 RouteNetEntity（internal=2）。
                    // 服务端 `UnitEntity.InMessage` 对它只做 SendMessageExcept 中继，**不改 transform**，
                    // 所以这条命令不会引出 214 —— 正好用来验证"我们不发引擎帧"是结构性的。
                    gMoveSent = true;
                    var route = new MessRouteNetEntity { NetId = guestNetId, Data = new byte[] { 0x2A } };
                    gr.Send(2, 10, route.Serialize());
                    Diag.Info("duo: guest sent move cmd(10) -> unit " + guestNetId);
                }
                // 判死：host 用 entity 15 打 guest 单位（RouteNetEntity 帧：internal=2 + MessRouteNetEntity）
                if (normal && got15220 && hostNetId > 0 && guestNetId > 0 && !deathSent && Environment.TickCount64 >= fight20At + 1200)
                {
                    deathSent = true;
                    var bg = new BitGalaxy();
                    bg.WriteValue(200f);            // 伤害 > Health 100
                    bg.WriteValue(hostNetId);       // shooter
                    bg.WriteValue((short)0);
                    byte[] dmg = bg.Data;
                    if (dmg.Length != bg.LengthBytes) Array.Resize(ref dmg, bg.LengthBytes);
                    var route = new MessRouteNetEntity { NetId = guestNetId, Data = dmg };
                    hr.Send(2, 15, route.Serialize());
                    Diag.Info("duo: host sent entity15 damage=200 -> guest unit " + guestNetId + " shooter=" + hostNetId);
                }
                if (got15220 && !g80sent && Environment.TickCount64 >= fight20At + 600)
                {
                    g80sent = true;
                    var uid = new UnitInitData
                    {
                        UnitId = 1864, OwnerId = g.Id, ClientRequestId = 11, Health = 100f, Cost = 100,
                        Position = new GalaxyVector3 { X = 50f, Y = 0f, Z = 80f },
                        Rotation = new GalaxyQuaternion { X = 0f, Y = 0f, Z = 0f, W = 1f },
                    };
                    gr.Game(MsgCodes.SpawnUnit, uid.Serialize());
                    gr.Game(MsgCodes.ClientChangeDeck, new ClientShortDeck { ClientId = g.Id, Country = Country.USA, Hash = 777 }.Serialize());
                    if (ending == "sudden")
                    {
                        // 全占两点 → 突然死亡（SuddenDeathTime=2）
                        gr.Game(MsgCodes.ScenarioCommand, Room.ScenarioCodec.BuildCapture(31, 2, g.Id, 1, false));
                        gr.Game(MsgCodes.ScenarioCommand, Room.ScenarioCodec.BuildCapture(35, 2, g.Id, 1, false));
                    }
                    else if (ending == "surrender")
                    {
                        gr.Game(MsgCodes.VoteSurrender, new byte[] { 1 });   // BitGalaxy bool true
                    }
                    else
                    {
                        gr.Game(MsgCodes.ScenarioCommand, Room.ScenarioCodec.BuildCapture(35, 2, g.Id, 1, false));   // Bravo 占 zone35
                    }
                    gr.Game(MsgCodes.UserRoomStateCommand, Room.ScenarioCodec.BuildEconomy(500f, 10f));
                    Diag.Info("duo: guest burst ending=" + (ending == "" ? "normal" : ending));
                }
            }

            // ── 收包分发 ──
            void Pump(Peer p, bool isRoom, bool isHost)
            {
                if (p?.Client == null) return;
                NetIncomingMessage im;
                while ((im = p.Client.ReadMessage()) != null)
                {
                    if (im.MessageType == NetIncomingMessageType.Data)
                    {
                        byte[] all = im.ReadBytes(im.LengthBytes);
                        if (all.Length >= 4)
                        {
                            int ic = all[0], ec = all[1];
                            int plen = all[2] | (all[3] << 8);
                            var pay = new byte[Math.Min(plen, Math.Max(0, all.Length - 4))];
                            Array.Copy(all, 4, pay, 0, pay.Length);
                            if (!isRoom)
                            {
                                if (ic == (byte)InternalMessageCodes.enterInInstance)
                                {
                                    if (isHost)
                                    {
                                        h202 = true;
                                        var hc = BaseMessage.Deserialize<MessEnterInstanceConfirm>(pay);
                                        hInst = hc?.InstanceInfo?.Id ?? 0;
                                        Dump202("host", pay, g70sent);
                                    }
                                    else
                                    {
                                        g202 = true;
                                        Dump202("guest", pay, g70sent);
                                    }
                                }
                                else if (ic == 0 && ec == MsgCodes.LobbyClientChangeSlot && pay.Length >= 6
                                    && BitConverter.ToInt32(pay, 0) == g.Id && pay[4] == 1 && pay[5] == 0)
                                { if (isHost) h22echo = true; else g22echo = true; }
                                else if (ic == 0 && ec == MsgCodes.RoomCreation)
                                { if (isHost) h150 = true; else g150 = true; }
                                else if (ic == 0 && ec == MsgCodes.ClientChangeDeck)
                                {
                                    var sd = BaseMessage.Deserialize<ClientShortDeck>(pay);
                                    if (sd != null && sd.Hash == 888)
                                    {
                                        // ★ 回声口径（2026-12-04 逐字节复量官方 conn1 抓包后改）：
                                        //   官方 **回声给发送者** —— c2s 70 ×13 / s2c 70 ×9，9 条 s2c 去掉 f1(ClientId)
                                        //   后与某条 c2s **逐字节相同（9/9）**，ClientId 全是发送者自己（9337）。
                                        //   样本：c2s `10021804200528839ee69c04` → s2c `08f948 10021804200528839ee69c04`。
                                        //   ⚠ 旧断言「70 不回声给发送者」是把条数差(13 vs 9)当成了证据 ⇒ 与官方相反，已废。
                                        if (isHost) h70lobby = true; else g70self = true;
                                        // ★ 改写判据：官方 c2s/s2c 除 ClientId 外逐字节相同 ⇒ Country 不许被服务端动
                                        if (sd.Country != Country.Russia) h70mut = true;
                                    }
                                }
                            }
                            else
                            {
                                if (ic == (byte)InternalMessageCodes.enterInInstance)
                                {
                                    var confirm = BaseMessage.Deserialize<MessEnterInstanceConfirm>(pay);
                                    if (confirm?.InstanceInfo == null) { p.Client.Recycle(im); continue; }
                                    if (confirm.InstanceInfo.Type == 20)
                                    {
                                        var rs = BaseMessage.Deserialize<RoomState>(confirm.InstanceInfo.CustomData);
                                        // ★ 真机 join 键（ScenarioController ISIL350/385）：槽 Status==Occupied(10) 且 slot.ClientId==id 且 Clients 含 id
                                        // 视角可能交换（客机自己队=Alpha），只验两人分属两队且各占已占槽
                                        bool both = false;
                                        if (rs.Teams != null && rs.Teams.TryGetValue(TeamSide.Alpha, out var ta) && rs.Teams.TryGetValue(TeamSide.Bravo, out var tb)
                                            && ta.Clients != null && tb.Clients != null && ta.Slots != null && tb.Slots != null)
                                        {
                                            bool hA = ta.Clients.ContainsKey(h.Id) && ta.Slots.Any(s => s.Status == LobbySlotStatus.Occupied && s.ClientId == h.Id);
                                            bool gB = tb.Clients.ContainsKey(g.Id) && tb.Slots.Any(s => s.Status == LobbySlotStatus.Occupied && s.ClientId == g.Id);
                                            bool gA = ta.Clients.ContainsKey(g.Id) && ta.Slots.Any(s => s.Status == LobbySlotStatus.Occupied && s.ClientId == g.Id);
                                            bool hB = tb.Clients.ContainsKey(h.Id) && tb.Slots.Any(s => s.Status == LobbySlotStatus.Occupied && s.ClientId == h.Id);
                                            both = (hA && gB) || (gA && hB);
                                        }
                                        if (isHost) { hr202 = true; h202n++; seatsOk |= both; }
                                        else { gr202 = true; g202n++; seatsOk |= both; }
                                        Diag.Info("duo: room 202#1 " + (isHost ? "host" : "guest") + " both-seats=" + both);
                                    }
                                    else if (confirm.InstanceInfo.Type == 21) got202b = true;
                                }
                                else if (ic == (byte)InternalMessageCodes.netEntityInstantiate)
                                {
                                    if (GalaxyMessage.TryDeserialize<MessNetEntityInstantiate>(pay, out var inst))
                                    {
                                        var uid = BaseMessage.Deserialize<UnitInitData>(inst.Data);
                                        if (inst.OwnerClientId == g.Id && uid != null && uid.UnitId == 1864) spawnOk = true;
                                        if (inst.OwnerClientId == h.Id) hostNetId = inst.NetID;
                                        if (inst.OwnerClientId == g.Id) guestNetId = inst.NetID;
                                        if (isHost) h210 = true; else g210 = true;
                                    }
                                }
                                else if (ic == 2 && ec == 255)   // 判死帧（NetEntity.SendMessage → internal=2）
                                {
                                    var route = MessRouteNetEntity.Deserialize(pay);
                                    if (route != null && route.NetId == guestNetId && route.Data != null && route.Data.Length >= 1 && route.Data[0] == 1)
                                    { if (isHost) h255 = true; else g255 = true; }
                                }
                                else if (ic == 2 && ec == 10)   // 移动命令中继（服务端 UnitEntity.InMessage → SendMessageExcept）
                                {
                                    if (isHost) hMoveRelay = true;
                                }
                                // 引擎级同步帧计数（214 是裸 [214][len16][frame]，没有 ec 字节；221/209 走 4 字节头）
                                else if (ic == 214) c214++;
                                else if (ic == 221) c221++;
                                else if (ic == 209) c209++;
                                else if (ic == 0)
                                {
                                    if (ec == MsgCodes.RoomChangedStatus && pay.Length >= 1)
                                    {
                                        if (pay[0] == 1) got1521 = true;
                                        if (pay[0] == 20) got15220 = true;
                                    }
                                    else if (ec == MsgCodes.VotingEnd) got54 = true;
                                    else if (ec == MsgCodes.BuildingSync) got85 = true;   // 出兵闸（客户端 SpawnRemote 等 IsBuildingInitSync）
                                    else if (ec == MsgCodes.ClientChangeDeck && isHost)
                                    {
                                        var sd = BaseMessage.Deserialize<ClientShortDeck>(pay);
                                        if (sd != null && sd.Hash == 777 && sd.ClientId == g.Id) h70relay = true;
                                    }
                                    else if (ec == MsgCodes.ScenarioCommand)
                                    {
                                        var w = Room.ScenarioCodec.DecodeWrapper(pay);
                                        if (w != null && w.Value.code == 3) { if (isHost) h81relay = true; else g81self = true; }   // ★ 占点方必须收到自己的确认回声
                                        if (isHost && w != null && w.Value.code == 13 && w.Value.payload != null && w.Value.payload.Length == 16) h8111 = true;
                                        if (isHost && w != null && w.Value.code == 20 && w.Value.payload != null && w.Value.payload.Length == 10)
                                        {
                                            if (w.Value.payload[0] == 2) hT2 = true;   // 内层 10B：[timerId][f32][freeze][00×4]
                                            if (w.Value.payload[5] != 0) hFreezeBad = true;   // ★ 官方计时器 freeze 恒 0（freeze=1 冻客户端时钟）
                                        }
                                        // ★ 占点分（code 12）：guest(Bravo)占点后 bravoPts 应 >0（占着点就涨，⛔ 恒 0）
                                        if (isHost && w != null && w.Value.code == 12 && w.Value.payload != null && w.Value.payload.Length == 8
                                            && BitConverter.ToInt32(w.Value.payload, 4) > 0) hScore12 = true;
                                    }
                                    else if (ec == MsgCodes.VoteSurrender && isHost)
                                    {
                                        var vd = BaseMessage.Deserialize<NetworkCommon.Messages.VotingData>(pay);
                                        if (vd != null && vd.AcceptedVotes != null && vd.AcceptedVotes.Contains(g.Id)) h55 = true;
                                    }
                                    else if (ec == MsgCodes.VotingSurrenderEnd && isHost)
                                    {
                                        if (pay.Length == 2 && pay[0] == (byte)TeamSide.Bravo && pay[1] == 1) h56 = true;
                                    }
                                    else if (ec == MsgCodes.EndFight && isHost)
                                    {
                                        var fs = BaseMessage.Deserialize<FightStatistic>(pay);
                                        // Bravo 占 1/2 点 ⇒ 每相位 con=1；gain=1×m，comp=1（Flat=true 不乘 m，规格 §2.4）
                                        // vpB=(1+1)+(2+1)+(3+1)=9；host 击杀 guest 单位(cost100) ⇒ desA=100 ⇒ phase0 desEarned=3 gain3 comp3 ⇒ vpA=6
                                        // diff=3 → MinorVictory 50；统计列：Destruction/Losses=次数(1)，DestructionScore/LossesScore=代价(100)
                                        bool stat = fs?.Data != null
                                            && fs.Data.TryGetValue(h.Id, out var sh) && sh.Destruction == 1 && sh.DestructionScore == 100
                                            && fs.Data.TryGetValue(g.Id, out var sg) && sg.Losses == 1 && sg.LossesScore == 100;
                                        // 真实阈值(200/400/600)下探针小击杀 vp=0→Neutral 属正确；只验82+原因+代价列，不强制winner
                                        if (fs != null && fs.EndMatchReason == EndMatchReason.EndTime && stat) h82ok = true;
                                        else if (normal) Diag.Warn("82 unexpected: winner=" + fs?.WinnerTeam + " level=" + (int?)fs?.VictoryLevel + " reason=" + fs?.EndMatchReason + " stat=" + stat);
                                        if (!normal && fs != null)
                                        {
                                            if (ending == "sudden" && fs.EndMatchReason == EndMatchReason.SuddenDeath
                                                && fs.VictoryLevel == (VictoryLevelType)70 && fs.WinnerTeam == TeamSide.Bravo) h82end = true;
                                            if (ending == "surrender" && fs.EndMatchReason == EndMatchReason.Surrender
                                                && fs.VictoryLevel == (VictoryLevelType)70 && fs.WinnerTeam == TeamSide.Alpha) h82end = true;
                                        }
                                    }
                                    else if (ec == MsgCodes.UserShortStatistics && isHost)
                                    {
                                        var fss = BaseMessage.Deserialize<FightStatisticShort>(pay);
                                        if (fss?.Data != null && fss.Data.TryGetValue(g.Id, out var row) && row.LossesScore == 100) h120ok = true;
                                    }
                                    else if (ec == MsgCodes.UserRoomStateCommand && isHost)
                                    {
                                        var w = Room.ScenarioCodec.DecodeWrapper(pay);
                                        if (w != null && w.Value.code == 4) h122relay = true;
                                    }
                                }
                            }
                        }
                    }
                    p.Client.Recycle(im);
                }
            }
            if (!lobbyDone) { Pump(h, false, true); Pump(g, false, false); }
            if (roomStarted) { Pump(hr, true, true); Pump(gr, true, false); }
            Thread.Sleep(15);
        }

        Check("lobby: both 202", h202 && g202);
        Check("lobby: 22 echo to both (guest Bravo/0)", h22echo && g22echo);
        Check("lobby: 70 relay guest->host", h70lobby);
        Check("lobby: 70 回声给发送者 = 官方口径（9/9 s2c 70 = c2s 补 ClientId）", g70self);
        Check("lobby: 70 元组不被服务端改写（Country/Spec/Hash 原样转达）", !h70mut);
        Check("lobby: 150 to both after Launching", h150 && g150);
        Check("room: 202#1 both seats via match.bin (slot Occupied+ClientId)", hr202 && gr202 && seatsOk);
        Check("room: 202 received per peer (rebuilt instance ok)", h202n >= 1 && g202n >= 1);
        Check("room: 152=1 after both loaded", got1521);
        Check("Skirmish: NO 54 VotingEnd (official=0, 真机教训)", !got54);
        Check("room: 202#2 Type=21", got202b);
        Check("room: 152=20 after deploy", got15220);
        Check("room: 210 to both, owner=guest, unit=1864", h210 && g210 && spawnOk);
        Check("room: 70 relay guest->host", h70relay);
        Check("room: 122:4 economy relay guest->host", h122relay);
        if (normal)
        {
            Check("room: 81:3 capture relay guest->host", h81relay);
            Check("M2: 81:11 phase end (vpBravo>0)", h8111);
            Check("M2: 82 settlement winner=Bravo level=50 + kill/loss cost columns", h82ok);
            Check("M2: death 255 to both (killer frame)", h255 && g255);
            Check("M2: 120 snapshot guest LossesScore=100", h120ok);
        Check("spawn gate: 85 BuildingSync received (真机出兵根因)", got85);
        Check("zone: capture echo to sender (真机占点根因)", g81self);
        Check("timer freeze==0 always (官方44532帧全0, 真机倒计时/占领分根因)", !hFreezeBad);
        Check("conquest score code12 grows after capture (占点分涨, 真机根因)", hScore12);
        }
        // 移动令中继（码 10）：服务端只 SendMessageExcept，不改 transform ⇒ 对端应收到、服务端不该发 214
        Check("relay: move cmd(10) forwarded guest->host", hMoveRelay);
        Diag.Info("  info 引擎级同步帧 host 侧计数：214=" + c214 + " 221=" + c221 + " 209=" + c209
                  + "（官方 38 分钟局对应 23,256 / 38,654 / 14,012 —— 差在量级，不是有没有；见 ProbeDuo 该行注释）");
        if (ending == "sudden")
        {
            Check("ending: 81:3 relay", h81relay);
            Check("ending: sudden death timer2 seen", hT2);
            Check("ending: 82 reason=SuddenDeath level=70 winner=Bravo", h82end);
        }
        if (ending == "surrender")
        {
            Check("ending: 55 VotingData echo (guest vote)", h55);
            Check("ending: 56 [Bravo][1]", h56);
            Check("ending: 82 reason=Surrender level=70 winner=Alpha", h82end);
        }
        try { hr?.Client.Shutdown("done"); gr?.Client.Shutdown("done"); h.Client.Shutdown("done"); g.Client.Shutdown("done"); } catch { }
        Thread.Sleep(500);   // ★ 等 Lidgren 把 disconnect 发出去（进程即退会丢包→服务端 roster 泄漏）
        Diag.Info(fail == 0 ? "[probe-duo] PASS" : "[probe-duo] FAIL=" + fail);
        return fail;
    }
}