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
using BaProto;
using BaProto.Generated;

namespace BaServer;

// 观察者闭环探针（2026-12-01 04_25 真机卡场景复现）：
//   host Alpha 参战 + guest 22(255/255)→候补 + host 16(cid=guest,side=101 Neutral) → Launching →
//   两人拨房间 → **仅 host 发 154**（观察者不发）→ 必须 152=1 + 202 Type=21 切 Battle。
// 根因证据：04_25 match.bin 实读 host Team=100(Spectators)——旧 Spectator() 把 16 作用于发送者而非 cid，
//   房主被误移观察者队 ⇒ AllLoaded players=0 ⇒ 永不切 Battle。
// 官方语义（isil_1216 A 级）：OnClientChangeSpectatorMode = TryGetClientById(cid) → ci.SpectatorMode=side，⛔ 不移队。
public static class ProbeSpec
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
        => new ServerAuthMessage
        {
            Token = token,
            CreationData = new LobbyCreationMessage { Name = lobbyName, Type = LobbyType.Skirmish },
            AppVersion = "spec-0.1",
        }.Serialize();
    private static byte[] HailJoin(string token, int inst)
        => new ServerAuthMessage { Token = token, JoinData = new JoinMessage { InstanceId = inst }, AppVersion = "spec-0.1" }.Serialize();

    private static TeamSide? TeamOf(LobbyState ls, int id)
    {
        if (ls?.Teams == null) return null;
        foreach (var kv in ls.Teams)
            if (kv.Value?.Clients != null && kv.Value.Clients.ContainsKey(id)) return kv.Key;
        return null;
    }

    public static int Run(string host, int lobbyPort, int roomPort, string appId, int timeoutMs = 40000)
    {
        int fail = 0;
        void Check(string name, bool ok) { Diag.Info((ok ? "  ok   " : "  FAIL ") + name); if (!ok) fail++; }

        var h = new Peer(appId, "spec-host-token");
        var g = new Peer(appId, "spec-guest-token");
        h.Connect(host, lobbyPort, Hail(h.Token, "spec lobby"));
        if (h.Conn == null) { Diag.Err("spec: connect null"); return 2; }

        bool h202 = false, g202 = false, g22sent = false, h22echo = false, g22echo = false;
        bool h16sent = false, h16echo = false, g16echo = false, h152sent = false, h150 = false, g150 = false;
        bool lobbyDone = false, roomStarted = false;
        bool hr202 = false, gr202 = false, hostSeatOk = false, guestBenchOk = false, guestSpecModeOk = false, guestSpecTeamOk = false;
        bool h154sent = false, got1521 = false, got202b = false;
        Peer hr = null, gr = null;
        // ★ 2026-12-01：视角归一＋多厅判据
        var s2 = new Peer(appId, "spec-owner-2-token");
        bool s2Dialed = false, s2_202 = false, s2ViewAlpha = false, httpChecked = false;
        bool hOwnAlpha = false, gOwnBravo = false, gHostAlpha = false;
        int hInst = 0, s2Inst = 0, httpCount = 0;
        LobbyOptions h27 = null, g27 = null;

        // 16 payload = BitGalaxy int cid + int side（正控：与 04_25 抓包 125b040065000000 同形）
        byte[] b16;
        {
            var bg = new BitGalaxy(); bg.WriteValue(g.Id); bg.WriteValue(101);
            b16 = bg.Data; if (b16.Length != bg.LengthBytes) Array.Resize(ref b16, bg.LengthBytes);
        }

        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline && !(got1521 && got202b))
        {
            // ── 大厅阶段 ──
            if (!lobbyDone)
            {
                if (hInst > 0 && g.Conn == null)
                {
                    g.Connect(host, lobbyPort, HailJoin(g.Token, hInst));
                    Diag.Info("spec: guest dialing (host seated first)");
                }
                foreach (var p in new[] { h, g })
                {
                    if (p.Conn != null && p.Conn.Status == NetConnectionStatus.Connected && !p.Sent5)
                    { p.Send((byte)InternalMessageCodes.ClientConnectConfirm, 0, Array.Empty<byte>()); p.Sent5 = true; }
                }
                if (h202 && g202 && !g22sent)
                {
                    var bg = new BitGalaxy(); bg.WriteValue((byte)255); bg.WriteValue((byte)255);
                    byte[] b = bg.Data; if (b.Length != bg.LengthBytes) Array.Resize(ref b, bg.LengthBytes);
                    g.Game(MsgCodes.LobbyClientChangeSlot, b);
                    g22sent = true;
                    Diag.Info("spec: guest sent 22 255/255 (bench)");
                }
                if (h22echo && g22echo && !h16sent)
                {
                    h.Game(MsgCodes.LobbyClientSpectatorMode, b16);
                    h16sent = true;
                    Diag.Info("spec: host sent 16 cid=" + g.Id + " side=101 (Neutral)");
                }
                if (g202 && !s2Dialed)
                {
                    s2.Connect(host, lobbyPort, Hail(s2.Token, "spec lobby 2"));
                    s2Dialed = true;
                    Diag.Info("spec: second CREATOR dialing (must get separate instance)");
                }
                if (s2.Conn != null && s2.Conn.Status == NetConnectionStatus.Connected && !s2.Sent5)
                { s2.Send((byte)InternalMessageCodes.ClientConnectConfirm, 0, Array.Empty<byte>()); s2.Sent5 = true; }
                if (s2.Client != null)
                {
                    NetIncomingMessage im2;
                    while ((im2 = s2.Client.ReadMessage()) != null)
                    {
                        if (im2.MessageType == NetIncomingMessageType.Data)
                        {
                            byte[] all2 = im2.ReadBytes(im2.LengthBytes);
                            if (all2.Length >= 4 && all2[0] == (byte)InternalMessageCodes.enterInInstance)
                            {
                                var pay2 = new byte[Math.Min(all2[2] | (all2[3] << 8), Math.Max(0, all2.Length - 4))];
                                Array.Copy(all2, 4, pay2, 0, pay2.Length);
                                var c2 = BaseMessage.Deserialize<MessEnterInstanceConfirm>(pay2);
                                if (c2?.InstanceInfo != null)
                                {
                                    s2_202 = true; s2Inst = c2.InstanceInfo.Id;
                                    var ls2 = BaseMessage.Deserialize<LobbyState>(c2.InstanceInfo.CustomData);
                                    if (TeamOf(ls2, s2.Id) == TeamSide.Alpha) s2ViewAlpha = true;
                                }
                            }
                        }
                        s2.Client.Recycle(im2);
                    }
                }
                if (s2_202 && !httpChecked)
                {
                    httpChecked = true;
                    try
                    {
                        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                        string j = http.GetStringAsync("http://127.0.0.1:5001/lobby-status").GetAwaiter().GetResult();
                        using var doc = System.Text.Json.JsonDocument.Parse(j);
                        if (doc.RootElement.TryGetProperty("s", out var sarr)) httpCount = sarr.GetArrayLength();
                    }
                    catch { }
                    Diag.Info("spec: multi-lobby sessions=" + httpCount + " s2Inst=" + s2Inst + " hInst=" + hInst);
                    try { s2.Client.Disconnect("spec s2 done"); } catch { }
                }
                if (h16echo && g16echo && !h152sent)
                {
                    h.Game(MsgCodes.RoomChangedStatus, new byte[] { 10 });
                    h152sent = true;
                    Diag.Info("spec: host sent 152 Launching");
                }
                if (h150 && g150)
                {
                    lobbyDone = true;
                    try { h.Client.Disconnect("spec lobby done"); } catch { }
                    try { g.Client.Disconnect("spec lobby done"); } catch { }
                    Diag.Info("spec: lobby done -> dial room");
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
                    Diag.Info("spec: guest dialing room (host seated first)");
                }
                foreach (var p in new[] { hr, gr })
                {
                    if (p != null && p.Conn.Status == NetConnectionStatus.Connected && !p.Sent5)
                    { p.Send((byte)InternalMessageCodes.ClientConnectConfirm, 0, Array.Empty<byte>()); p.Sent5 = true; }
                }
                // ★ 只有 host 发 154；guest 是观察者永不发（04_25 真机同形）
                if (hr202 && gr202 && !h154sent)
                {
                    hr.Game(MsgCodes.RoomClientReadyToPlay, Array.Empty<byte>());
                    h154sent = true;
                    Diag.Info("spec: ONLY host sent 154 (spectator never loads)");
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
                                    var conf = BaseMessage.Deserialize<MessEnterInstanceConfirm>(pay);
                                    if (conf?.InstanceInfo != null)
                                    {
                                        if (isHost) { h202 = true; hInst = conf.InstanceInfo.Id; }
                                        else g202 = true;
                                        var ls = BaseMessage.Deserialize<LobbyState>(conf.InstanceInfo.CustomData);
                                        if (isHost) { if (TeamOf(ls, h.Id) == TeamSide.Alpha) hOwnAlpha = true; }
                                        else
                                        {
                                            if (TeamOf(ls, g.Id) == TeamSide.Bravo) gOwnBravo = true;
                                            if (TeamOf(ls, h.Id) == TeamSide.Alpha) gHostAlpha = true;
                                        }
                                    }
                                }
                                else if (ic == 0 && ec == MsgCodes.LobbyClientChangeSlot && pay.Length >= 6
                                    && BitConverter.ToInt32(pay, 0) == g.Id && pay[4] == 255 && pay[5] == 0)
                                { if (isHost) h22echo = true; else g22echo = true; }
                                else if (ic == 0 && ec == MsgCodes.LobbyClientSpectatorMode && pay.Length == b16.Length && pay.SequenceEqual(b16))
                                { if (isHost) h16echo = true; else g16echo = true; }
                                else if (ic == 0 && ec == MsgCodes.LobbyOptions)
                                {
                                    var o27 = BaseMessage.Deserialize<LobbyOptions>(pay);
                                    if (o27 != null) { if (isHost) h27 = o27; else g27 = o27; }
                                }
                                else if (ic == 0 && ec == MsgCodes.RoomCreation)
                                { if (isHost) h150 = true; else g150 = true; }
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
                                        if (rs?.Teams != null)
                                        {
                                            // host 必须仍在 Alpha 参战槽（Occupied+ClientId）——旧代码这里变 Spectators
                                            if (rs.Teams.TryGetValue(TeamSide.Alpha, out var ta) && ta.Clients != null && ta.Slots != null
                                                && ta.Clients.ContainsKey(h.Id) && ta.Slots.Any(s => s.Status == LobbySlotStatus.Occupied && s.ClientId == h.Id))
                                                hostSeatOk = true;
                                            // guest 在候补/观察者队，且 ClientInfo.SpectatorMode=101（官方字段语义）
                                            foreach (var side in new[] { TeamSide.NotDefined, TeamSide.Spectators })
                                            {
                                                if (rs.Teams.TryGetValue(side, out var tb) && tb.Clients != null && tb.Clients.TryGetValue(g.Id, out var ci))
                                                {
                                                    guestBenchOk = true;
                                                    if (ci.SpectatorMode == (TeamSide)101) guestSpecModeOk = true;
                                                }
                                            }
                                            // ★ 官方硬闸（SpectatorPanel.Initialize ISIL120：TeamSide==100 才初始化观战面板；
                                            //   NetworkCameraService.IsCameraAvailable 同闸）：观察者必须在 Spectators 队，
                                            //   NotDefined=候补席≠观察者。match 交接必须转队。
                                            if (rs.Teams.TryGetValue(TeamSide.Spectators, out var ts) && ts.Clients != null && ts.Clients.ContainsKey(g.Id))
                                                guestSpecTeamOk = true;
                                        }
                                        if (isHost) hr202 = true; else gr202 = true;
                                        Diag.Info("spec: room 202#1 " + (isHost ? "host" : "guest") + " hostSeat=" + hostSeatOk + " guestBench=" + guestBenchOk + " guestSpecMode=" + guestSpecModeOk);
                                    }
                                    else if (confirm.InstanceInfo.Type == 21) got202b = true;
                                }
                                else if (ic == 0 && ec == MsgCodes.RoomChangedStatus && pay.Length >= 1 && pay[0] == 1)
                                    got1521 = true;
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

        bool g27ok = false;
        {
            Country C(LobbyOptions o, TeamSide side) =>
                (o?.AllowedCountries != null && o.AllowedCountries.TryGetValue(side, out var a) && a != null && a.Length > 0) ? a[0] : Country.Random;
            if (h27?.AllowedCountries != null && g27?.AllowedCountries != null)
                g27ok = C(g27, TeamSide.Alpha) == C(h27, TeamSide.Alpha) && C(g27, TeamSide.Bravo) == C(h27, TeamSide.Bravo);
        }
        Check("lobby: both 202", h202 && g202);
        Check("lobby: host 202 own team==Alpha (abs view)", hOwnAlpha);
        Check("lobby: guest 202 own team==Bravo + host==Alpha (absolute seating)", gOwnBravo && gHostAlpha);
        Check("lobby: guest 27 AllowedCountries NOT swapped (absolute)", g27ok);
        Check("lobby: second creator got separate instance", s2_202 && s2ViewAlpha && s2Inst != hInst && s2Inst > 0);
        Check("lobby: /lobby-status lists both sessions", httpCount >= 2);
        Check("lobby: 22 echo guest->NotDefined[0] to both", h22echo && g22echo);
        Check("lobby: 16 echo raw to both (cid=guest side=101)", h16echo && g16echo);
        Check("lobby: 150 to both after Launching", h150 && g150);
        Check("room: host STILL Alpha combat seat (16 must not move sender)", hr202 && hostSeatOk);
        Check("room: guest on bench (NotDefined/Spectators)", gr202 && guestBenchOk);
        Check("room: guest ClientInfo.SpectatorMode=101 carried via match.bin", guestSpecModeOk);
        Check("room: guest team==Spectators(100) (SpectatorPanel hard gate)", gr202 && guestSpecTeamOk);
        Check("room: 152=1 after HOST-ONLY 154 (spectator excluded from AllLoaded)", got1521);
        Check("room: 202#2 Type=21 Battle switch with spectator present", got202b);
        try { hr?.Client.Shutdown("done"); gr?.Client.Shutdown("done"); h.Client.Shutdown("done"); g.Client.Shutdown("done"); s2.Client?.Shutdown("done"); } catch { }
        Thread.Sleep(500);
        Diag.Info(fail == 0 ? "[probe-spec] PASS" : "[probe-spec] FAIL=" + fail);
        return fail;
    }
}
