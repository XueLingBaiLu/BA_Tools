using System;
using System.Collections.Generic;
using System.Threading;
using Lidgren.Network;
using GalaxyCoreCommon;
using GalaxyCoreCommon.InternalMessages;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Clients;
using NetworkCommon.Messages.Game;
using NetworkCommon.Messages.Server;
using NetworkCommon.Messages.Units;
using BaProto;
using BaProto.Generated;

namespace BaServer;

// 房间层合成闭环探针（Skirmish M1 全序列）。判据全 A 级出处：
//   202#1 Type=20 / 202#2 Type=21（官方抓包）· 152 序列 0→1→10→20（proto_room §1.1）
//   54=进图总开关（proto_room §3）· 81 计时器 14B 形状（36,636 样本）
//   210 Name="Unit"+Data=UnitInitData（proto_battle §3.3/§5）· 219 seq 回显（§6.3）
// 跑法：先起 --role=room --port=30299（env BA_PREPARE_MS/BA_DEPLOY_MS 缩短），再 --role=probe-room。
public static class ProbeRoom
{
    private static void PutVarint(List<byte> b, ulong v)
    {
        while (v >= 0x80) { b.Add((byte)(v | 0x80)); v >>= 7; }
        b.Add((byte)v);
    }

    public static int Run(string host, int port, string appId, int timeoutMs = 25000)
    {
        int fail = 0;
        void Check(string name, bool ok)
        {
            Diag.Info((ok ? "  ok   " : "  FAIL ") + name);
            if (!ok) fail++;
        }

        var cfg = new NetPeerConfiguration(appId) { ConnectionTimeout = 10f, PingInterval = 2f, AutoFlushSendQueue = true };
        var client = new NetClient(cfg);
        client.Start();
        const string token = "probe-room-token";
        int me = PlayerIds.FromToken(token);
        var hail = new ServerAuthMessage
        {
            Token = token,
            JoinData = new JoinMessage { InstanceId = 1 },
            AppVersion = "probe-0.1",
        };
        byte[] hb = hail.Serialize();
        var hailMsg = client.CreateMessage(4 + hb.Length + 18);
        hailMsg.Write((byte)0);
        hailMsg.Write((ushort)hb.Length);
        hailMsg.Write(hb);
        hailMsg.Write(1448624967u); hailMsg.Write((byte)1); hailMsg.Write((byte)18);
        hailMsg.Write(1); hailMsg.Write(0); hailMsg.Write(2);
        var conn = client.Connect(host, port, hailMsg);
        if (conn == null) { Diag.Err("probe-room: Connect null"); return 2; }

        void SendFrame(byte ic, byte ec, byte[] payload)
        {
            var m = client.CreateMessage(4 + payload.Length);
            m.Write(ic); m.Write(ec); m.Write((ushort)payload.Length); m.Write(payload);
            conn.SendMessage(m, NetDeliveryMethod.ReliableOrdered, 20);
        }
        // 真实客户端口径：Sender.SendMessageToInstance → internal=1 routeInstance（proto_battle §3.1）
        void SendGame(byte code, byte[] payload) => SendFrame(1, code, payload);

        bool sent5 = false, sent154a = false, sent155 = false, sent154b = false, sentFight = false;
        bool got202a = false, got202b = false, got54 = false, got210 = false, got219 = false, got70echo = false;
        var statuses = new List<byte>();
        bool roomStateOk = false, battleStateOk = false, spawnOk = false, timeOk = false, deckOk = false, ownerOk = false;
        var timerIds = new HashSet<byte>();
        bool matchFreezeFirst = false;
        uint timeSeq = 42;

        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline && !(got210 && got219 && got70echo))
        {
            if (conn.Status == NetConnectionStatus.Connected && !sent5)
            {
                SendFrame((byte)InternalMessageCodes.ClientConnectConfirm, 0, Array.Empty<byte>());
                sent5 = true;
                Diag.Info("probe-room: sent 5");
            }
            NetIncomingMessage im;
            while ((im = client.ReadMessage()) != null)
            {
                if (im.MessageType == NetIncomingMessageType.Data)
                {
                    byte[] all = im.ReadBytes(im.LengthBytes);
                    if (all.Length < 4) { client.Recycle(im); continue; }
                    int ic = all[0], ec = all[1];
                    int plen = all[2] | (all[3] << 8);
                    var p = new byte[Math.Min(plen, Math.Max(0, all.Length - 4))];
                    Array.Copy(all, 4, p, 0, p.Length);
                    Diag.Rx("probe-room: <- int=" + ic + " ext=" + ec + " len=" + plen);

                    if (ic == (byte)InternalMessageCodes.enterInInstance)
                    {
                        var confirm = BaseMessage.Deserialize<MessEnterInstanceConfirm>(p);
                        var info = confirm.InstanceInfo;
                        if (!got202a)
                        {
                            got202a = true;
                            var rs = BaseMessage.Deserialize<RoomState>(info.CustomData);
                            roomStateOk = info.Type == 20 && rs.LobbyType == LobbyType.Skirmish
                                && rs.ScenarioMeta != null && rs.ScenarioMeta.Name == "Airport_Skirmish"
                                && rs.Map != null && rs.Map.Name == "Airport"
                                && rs.Seed != 0 && rs.FightId != 0 && rs.HostId == me
                                && rs.GameMode == GameModeType.WarGoals;
                            Diag.Info("probe-room: 202#1 type=" + info.Type + " seed=" + rs.Seed + " fightId=" + rs.FightId);
                            SendGame(MsgCodes.RoomClientReadyToPlay, Array.Empty<byte>());
                            sent154a = true;
                            Diag.Info("probe-room: sent 154 (round1)");
                        }
                        else if (!got202b)
                        {
                            got202b = true;
                            var rs = BaseMessage.Deserialize<RoomState>(info.CustomData);
                            battleStateOk = info.Type == 21 && info.FrameRate == 10 && rs.Status == RoomStatus.DeploymentPhase;
                            Diag.Info("probe-room: 202#2 type=" + info.Type + " frameRate=" + info.FrameRate + " status=" + rs.Status);
                        }
                    }
                    else if (ic == (byte)InternalMessageCodes.OutInstance)
                    {
                        Diag.Info("probe-room: <- 207 outInstance（旧实例退出）");
                    }
                    else if (ic == (byte)InternalMessageCodes.netEntityInstantiate)
                    {
                        if (GalaxyMessage.TryDeserialize<MessNetEntityInstantiate>(p, out var inst))
                        {
                            var uid = BaseMessage.Deserialize<UnitInitData>(inst.Data);
                            spawnOk = inst.Name == "Unit" && inst.OwnerClientId == me && inst.NetID != 0
                                && uid != null && uid.UnitId == 1864 && uid.UID != 0 && uid.FirstOwnerId == me;
                            got210 = true;
                            Diag.Info("probe-room: 210 name=" + inst.Name + " netId=" + inst.NetID + " unitId=" + (uid?.UnitId) + " uid=" + (uid?.UID));
                        }
                        else Check("210 decode", false);
                    }
                    else if (ic == (byte)InternalMessageCodes.NetworkTimeResponse)
                    {
                        // [0x01][varint seq][varint t1][varint t2]
                        if (p.Length >= 2 && p[0] == 1)
                        {
                            int i = 1; ulong seq = 0; int s = 0;
                            while (i < p.Length) { byte x = p[i++]; seq |= (ulong)(x & 0x7f) << s; if ((x & 0x80) == 0) break; s += 7; }
                            timeOk = seq == timeSeq;
                            got219 = true;
                            Diag.Info("probe-room: 219 seq=" + seq);
                        }
                    }
                    else if (ic == (byte)InternalMessageCodes.instanceChangeOwner)
                    {
                        ownerOk = p.Length == 4 && BitConverter.ToInt32(p, 0) == me;
                    }
                    else if (ic == 0)
                    {
                        switch (ec)
                        {
                            case MsgCodes.RoomChangedStatus:
                                if (p.Length >= 1)
                                {
                                    statuses.Add(p[0]);
                                    Diag.Info("probe-room: 152 status=" + p[0]);
                                    if (p[0] == 1 && !sent155)
                                    {
                                        SendGame(MsgCodes.RoomAllClientsReadyToPlay, Array.Empty<byte>());
                                        sent155 = true;
                                        Diag.Info("probe-room: sent 155 (host all-ready)");
                                    }
                                    if (p[0] == 20 && !sentFight)
                                    {
                                        sentFight = true;
                                        // 80 出兵（mod 新单位 id=1864 口径：不校验）
                                        var uid = new UnitInitData
                                        {
                                            UnitId = 1864,
                                            OwnerId = me,
                                            ClientRequestId = 7,
                                            Health = 100f,
                                            Position = new GalaxyVector3 { X = 100f, Y = 0f, Z = 200f },
                                            Rotation = new GalaxyQuaternion { X = 0f, Y = 0f, Z = 0f, W = 1f },
                                        };
                                        SendGame(MsgCodes.SpawnUnit, uid.Serialize());
                                        Diag.Info("probe-room: sent 80 SpawnUnit unitId=1864 reqId=7");
                                        // 218 时间请求
                                        var tb = new List<byte> { 1 };
                                        PutVarint(tb, timeSeq);
                                        PutVarint(tb, 1000000); PutVarint(tb, 2000000);
                                        SendFrame((byte)InternalMessageCodes.NetworkTimeRequest, 0, tb.ToArray());
                                        Diag.Info("probe-room: sent 218 seq=" + timeSeq);
                                        // 70 卡组（只存不校验 + 回声）
                                        var sd = new ClientShortDeck { ClientId = me, Country = Country.USA, Spec1Id = 1, Spec2Id = 2, Hash = 12345 };
                                        SendGame(MsgCodes.ClientChangeDeck, sd.Serialize());
                                        Diag.Info("probe-room: sent 70 deck");
                                    }
                                }
                                break;
                            case MsgCodes.VotingEnd:
                                got54 = true;
                                Diag.Info("probe-room: <- 54 VotingEnd");
                                if (!sent154b)
                                {
                                    SendGame(MsgCodes.RoomClientReadyToPlay, Array.Empty<byte>());
                                    sent154b = true;
                                    Diag.Info("probe-room: sent 154 (round2)");
                                }
                                break;
                            case MsgCodes.RoomClientReadyToPlay:
                                Diag.Info("probe-room: <- 154 broadcast client=" + (p.Length >= 4 ? BitConverter.ToInt32(p, 0) : -1));
                                break;
                            case MsgCodes.ClientChangeDeck:
                                var sd2 = BaseMessage.Deserialize<ClientShortDeck>(p);
                                if (sentFight && sd2 != null && sd2.ClientId == me && sd2.Hash == 12345) got70echo = true;
                                if (!deckOk && sd2 != null && sd2.ClientId == me) deckOk = true;
                                break;
                            case MsgCodes.ScenarioCommand:
                                if (p.Length == 14 && p[0] == 0x08 && p[1] == 0x14 && p[2] == 0x12 && p[3] == 0x0a)
                                {
                                    timerIds.Add(p[4]);
                                    if (p[4] == 1 && !matchFreezeFirst && p[9] == 1) matchFreezeFirst = true;
                                }
                                else if (p.Length == 12 && p[0] == 0x08 && p[1] == 0x0c) { /* 1Hz 心跳 */ }
                                else Check("81 shape len=" + p.Length, false);
                                break;
                        }
                    }
                }
                client.Recycle(im);
            }
            Thread.Sleep(15);
        }

        Check("202#1 RoomState(Skirmish/Airport/seed/fightId/host/WarGoals)", roomStateOk);
        Check("70 deck echo on enter", deckOk);
        Check("208 owner==me", ownerOk);
        Check("152 sequence 0→1→10→20", statuses.Count >= 4 && statuses[0] == 0 && statuses.Contains(1) && statuses.Contains(10) && statuses.Contains(20)
            && statuses.IndexOf(1) < statuses.IndexOf(10) && statuses.IndexOf(10) < statuses.IndexOf(20));
        Check("54 VotingEnd", got54);
        Check("202#2 Type=21 FrameRate=10 Status=10", battleStateOk);
        Check("timers 10/20/1/31/33 all seen", timerIds.Contains(10) && timerIds.Contains(20) && timerIds.Contains(1) && timerIds.Contains(31) && timerIds.Contains(33));
        Check("match clock first frame freeze=1", matchFreezeFirst);
        Check("210 spawn(Unit/1864/owner/uid)", spawnOk);
        Check("219 time seq echo", timeOk);
        Check("70 relay after fight", got70echo);
        try { client.Disconnect("probe done"); } catch { }
        try { client.Shutdown("probe done"); } catch { }
        Thread.Sleep(400);   // 等 disconnect flush，避免服务端 roster 泄漏
        Diag.Info(fail == 0 ? "[probe-room] PASS" : "[probe-room] FAIL=" + fail);
        return fail;
    }
}