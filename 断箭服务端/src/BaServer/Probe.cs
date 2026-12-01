using System;
using System.Threading;
using Lidgren.Network;
using GalaxyCoreCommon;
using GalaxyCoreCommon.InternalMessages;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Clients;
using NetworkCommon.Messages.Lobby;
using NetworkCommon.Messages.Server;
using BaProto;
using BaProto.Generated;

namespace BaServer;

// 合成客户端探针：用 vendor GalaxyCoreCommon 里的同一份 Lidgren 走真握手。
// 证明「传输 + approve + 202/27/150」链是活的；⛔ 证明不了游戏兼容性（那要真机）。
// 判据全部能红：202 解出 LobbyState 且 host==token 派生 id / 27 是 Skirmish 官方值 / 150 golden 前缀。
public static class Probe
{
    public static int Run(string host, int port, string appId, int timeoutMs = 8000)
    {
        int fail = 0;
        void Check(string name, bool ok)
        {
            Diag.Info((ok ? "  ok   " : "  FAIL ") + name);
            if (!ok) fail++;
        }

        Diag.Info("probe: connect " + host + ":" + port + " appId=" + appId);
        var cfg = new NetPeerConfiguration(appId) { ConnectionTimeout = 10f, PingInterval = 2f, AutoFlushSendQueue = true };
        var client = new NetClient(cfg);
        client.Start();

        const string token = "probe-token";
        int expectId = PlayerIds.FromToken(token);
        var hail = new ServerAuthMessage
        {
            Token = token,
            CreationData = new LobbyCreationMessage { Name = "probe lobby", Type = LobbyType.Skirmish },
            AppVersion = "probe-0.1",
        };
        byte[] hailBytes = hail.Serialize();

        // Galaxy 审批帧: [purpose:1][payloadLen:u16][ServerAuthMessage][版本握手 18B]
        // 握手字节 = GalaxyVersionHandshake.Write（vendor internal，照反编译体手写：
        //   magic uint 1448624967 + fmt 1 + trailerLen 18 + major/minor patch 各 int）
        var hailMsg = client.CreateMessage(4 + hailBytes.Length + 18);
        hailMsg.Write((byte)0);
        hailMsg.Write((ushort)hailBytes.Length);
        hailMsg.Write(hailBytes);
        hailMsg.Write(1448624967u);
        hailMsg.Write((byte)1);
        hailMsg.Write((byte)18);
        hailMsg.Write(1);   // major
        hailMsg.Write(0);   // minor
        hailMsg.Write(2);   // patch（framework 1.0.2 实测）
        var conn = client.Connect(host, port, hailMsg);
        if (conn == null) { Diag.Err("probe: Connect null"); return 2; }

        void SendFrame(byte ic, byte ec, byte[] payload)
        {
            var m = client.CreateMessage(4 + payload.Length);
            m.Write(ic); m.Write(ec); m.Write((ushort)payload.Length); m.Write(payload);
            conn.SendMessage(m, NetDeliveryMethod.ReliableOrdered, 20);
        }
        void SendGame(byte code, byte[] payload) => SendFrame(1, code, payload);
        bool burstSent = false, got70echo = false, got22ok = false, got24ok = false, got20ok = false, got28ok = false, gotLockLast = false;

        var deadline = Environment.TickCount64 + timeoutMs;
        bool sent5 = false, sent199 = false, sent204 = false;
        bool got202 = false, got27 = false, got150 = false, got204 = false, connected = false;
        while (Environment.TickCount64 < deadline && !(got202 && got27 && got150 && got204 && got70echo && got22ok && got24ok && got20ok && got28ok && gotLockLast))
        {
            if (conn.Status == NetConnectionStatus.Connected)
            {
                connected = true;
                if (!sent5)
                {
                    var m = client.CreateMessage(4);
                    m.Write((byte)InternalMessageCodes.ClientConnectConfirm);
                    m.Write((byte)0);
                    m.Write((ushort)0);
                    conn.SendMessage(m, NetDeliveryMethod.ReliableOrdered, 20);
                    Diag.Info("probe: sent internal=5");
                    sent5 = true;
                }
            }
            NetIncomingMessage im;
            while ((im = client.ReadMessage()) != null)
            {
                if (im.MessageType == NetIncomingMessageType.Data)
                {
                    byte[] all = im.ReadBytes(im.LengthBytes);
                    if (all.Length >= 4)
                    {
                        int ic = all[0], ec = all[1];
                        int plen = all[2] | (all[3] << 8);
                        var payload = new byte[Math.Min(plen, Math.Max(0, all.Length - 4))];
                        Array.Copy(all, 4, payload, 0, payload.Length);
                        Diag.Rx("probe: <- int=" + ic + " ext=" + ec + " len=" + plen + " hex=" + Diag.Hex(payload, 48));
                        if (ic == (byte)InternalMessageCodes.enterInInstance)
                        {
                            got202 = true;
                            try
                            {
                                // 202 载荷 = MessEnterInstanceConfirm{InstanceInfo(1), Clients(2)}（框架 SussesIncoming 实读）
                                var confirm = BaseMessage.Deserialize<MessEnterInstanceConfirm>(payload);
                                var info = confirm.InstanceInfo;
                                Check("202 InstanceInfo.Type==11(lobby)", info != null && info.Type == 11);
                                Check("202 InstanceInfo.Owner==me", info != null && info.Owner == expectId);
                                var ls = BaseMessage.Deserialize<LobbyState>(info.CustomData);
                                Check("202 LobbyState.HostId==token-derived(" + expectId + ")", ls.HostId == expectId);
                                Check("202 Teams[Alpha].Slots[0].ClientId==me",
                                    ls.Teams != null && ls.Teams.TryGetValue(TeamSide.Alpha, out var ta)
                                    && ta.Slots != null && ta.Slots.Length > 0 && ta.Slots[0].ClientId == expectId);
                                Check("202 Options.LobbyType==Skirmish", ls.Options != null && ls.Options.LobbyType == LobbyType.Skirmish);
                                Check("202 Clients[0].Data==ClientInfo(me)",
                                    confirm.Clients != null && confirm.Clients.Clients != null && confirm.Clients.Clients.Count > 0
                                    && BaseMessage.Deserialize<NetworkCommon.Messages.Clients.ClientInfo>(confirm.Clients.Clients[0].Data).Id == expectId);
                            }
                            catch (Exception ex) { Check("202 decode: " + ex.Message, false); }
                            if (!sent199)
                            {
                                var m = client.CreateMessage(4);
                                m.Write((byte)InternalMessageCodes.ConfirmEnterInInstance); m.Write((byte)0); m.Write((ushort)0);
                                conn.SendMessage(m, NetDeliveryMethod.ReliableOrdered, 20);
                                sent199 = true;
                                Diag.Info("probe: sent 199");
                            }
                            if (!sent204)
                            {
                                var m = client.CreateMessage(4);
                                m.Write((byte)InternalMessageCodes.updateClientsInInctance); m.Write((byte)0); m.Write((ushort)0);
                                conn.SendMessage(m, NetDeliveryMethod.ReliableOrdered, 20);
                                sent204 = true;
                                Diag.Info("probe: sent 204 (ask member list)");
                            }
                        }
                        else if (ic == (byte)InternalMessageCodes.updateClientsInInctance) got204 = true;
                        else if (ic == 0 && ec == MsgCodes.LobbyOptions)
                        {
                            got27 = true;
                            var o = BaseMessage.Deserialize<LobbyOptions>(payload);
                            Check("27 Difficulty==2", o.Difficulty == 2);
                            Check("27 StartingPoints==1000", Math.Abs(o.StartingPoints - 1000f) < 0.01f);
                            Check("27 LobbyType==Skirmish", o.LobbyType == LobbyType.Skirmish);
                            // 真实触发：房主点开始 → 152(Launching=10) → 服务端发 150
                            var m152 = client.CreateMessage(5);
                            m152.Write((byte)1); m152.Write(MsgCodes.RoomChangedStatus); m152.Write((ushort)1); m152.Write((byte)10);
                            conn.SendMessage(m152, NetDeliveryMethod.ReliableOrdered, 20);
                            Diag.Info("probe: sent 152 Launching(10)");
                        }
                        else if (ic == 0 && ec == MsgCodes.RoomCreation)
                        {
                            got150 = true;
                            string hex = Diag.Hex(payload, 16);
                            Check("150 golden prefix 093132372e302e302e315b76", hex.StartsWith("093132372e302e302e315b76", StringComparison.OrdinalIgnoreCase));
                            if (!burstSent)
                            {
                                burstSent = true;
                                // 命令表回归：70 卡组 / 22 换位 / 24 AI槽 / 20 准备 / 28 场景
                                SendGame(MsgCodes.ClientChangeDeck, new NetworkCommon.Messages.Clients.ClientShortDeck { ClientId = expectId, Country = Country.USA, Spec1Id = 1, Spec2Id = 2, Hash = 999 }.Serialize());
                                var bg22 = new BitGalaxy(); bg22.WriteValue((byte)1); bg22.WriteValue((byte)0);
                                byte[] b22 = bg22.Data; if (b22.Length != bg22.LengthBytes) Array.Resize(ref b22, bg22.LengthBytes);
                                SendGame(MsgCodes.LobbyClientChangeSlot, b22);
                                SendGame(MsgCodes.LobbyChangeSlotStatus, new byte[] { 0, 1, 40, 5, 2 });
                                // ★ 真机教训断言：锁 Bravo 最后一格（slot4）必须成功（二代 J6 守卫过度，用户 6 次被拒）
                                SendGame(MsgCodes.LobbyChangeSlotStatus, new byte[] { 1, 4, 20, 0, 0 });
                                SendGame(MsgCodes.LobbyClientStatus, new ClientsStatusData { Status = ClientLobbyStatus.Ready }.Serialize());
                                SendGame(MsgCodes.LobbyScenarioMeta, new NetworkCommon.Messages.Game.ScenarioMeta
                                {
                                    Id = 1, Name = "probe-scenario", Hash = "x",
                                    Map = new NetworkCommon.Messages.Game.Map { Id = 5, Name = "Airport", SceneName = "Airport", Weight = 1f },
                                }.Serialize());
                                Diag.Info("probe: sent command burst 70/22/24/20/28");
                            }
                        }
                        else if (ic == 0 && ec == MsgCodes.ClientChangeDeck)
                        {
                            var sd = BaseMessage.Deserialize<NetworkCommon.Messages.Clients.ClientShortDeck>(payload);
                            if (sd != null && sd.Hash == 999 && sd.ClientId == expectId) got70echo = true;
                        }
                        else if (ic == 0 && ec == MsgCodes.LobbyClientChangeSlot)
                        {
                            // 重编码：int clientId + byte team + byte slot（裁决结果 Bravo[0]）
                            if (payload.Length >= 6 && BitConverter.ToInt32(payload, 0) == expectId && payload[4] == 1 && payload[5] == 0) got22ok = true;
                            else Diag.Warn("22 echo unexpected: " + Diag.Hex(payload, 12));
                        }
                        else if (ic == 0 && ec == MsgCodes.LobbyChangeSlotStatus)
                        {
                            // 下行 11B：team slot status botId(int32) preset nameIdx 00 00
                            if (payload.Length == 11 && payload[0] == 0 && payload[1] == 1 && payload[2] == 40
                                && BitConverter.ToInt32(payload, 3) != 0 && payload[7] == 5 && payload[8] == 2) got24ok = true;
                            if (payload.Length == 11 && payload[0] == 1 && payload[1] == 4 && payload[2] == 20) gotLockLast = true;
                            else if (payload.Length == 11 && payload[0] == 1 && payload[1] == 4) Diag.Warn("lock-last echo status=" + payload[2] + " (expected 20)");
                        }
                        else if (ic == 0 && ec == MsgCodes.LobbyClientStatus)
                        {
                            var csd = BaseMessage.Deserialize<ClientsStatusData>(payload);
                            if (csd != null && csd.Ids != null && Array.IndexOf(csd.Ids, expectId) >= 0 && csd.Status == ClientLobbyStatus.Ready) got20ok = true;
                        }
                        else if (ic == 0 && ec == MsgCodes.LobbyScenarioMeta)
                        {
                            var sm = BaseMessage.Deserialize<NetworkCommon.Messages.Game.ScenarioMeta>(payload);
                            if (sm != null && sm.Name == "probe-scenario") got28ok = true;
                        }
                    }
                }
                else if (im.MessageType == NetIncomingMessageType.StatusChanged)
                {
                    Diag.Info("probe: [status] " + (NetConnectionStatus)im.ReadByte() + " " + im.ReadString());
                }
                client.Recycle(im);
            }
            Thread.Sleep(20);
        }
        Check("connected", connected);
        Check("got 202", got202);
        Check("got 27", got27);
        Check("got 150", got150);
        Check("got 204 member list", got204);
        Check("70 deck echo (ClientId+Hash)", got70echo);
        Check("22 slot re-encode (me/Bravo/0)", got22ok);
        Check("24 slot-status 11B re-encode (botId)", got24ok);
        Check("20 status re-encode (Ids filled)", got20ok);
        Check("28 meta stored+broadcast", got28ok);
        Check("lock LAST Bravo slot allowed (真机教训)", gotLockLast);
        try { client.Disconnect("probe done"); } catch { }
        try { client.Shutdown("probe done"); } catch { }
        Thread.Sleep(400);   // 等 disconnect flush
        Diag.Info(fail == 0 ? "[probe] PASS" : "[probe] FAIL=" + fail);
        return fail;
    }
}