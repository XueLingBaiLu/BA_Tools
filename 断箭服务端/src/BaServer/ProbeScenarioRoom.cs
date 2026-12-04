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
using BaProto;
using BaProto.Generated;

namespace BaServer;

// 场景房相位探针（判据 100% 来自官方抓包，不猜）：
//   源 = _work\capture-scenario\20261204-122650\conn2-match.jsonl（官方场景房单局，逐帧读数）
//     13.030 c2s 154（客户端先加载完）→ 13.403 s2c 202 Type=21（GameRoom，**切实例拆遮罩**）
//     13.789 s2c 152=1 ＋ 81 timer id=10 sec=19.900（准备阶段 20s）→ 35.690 sec=0.000
//     35.791 s2c 152=20 ＋ 81 timer id=1 sec=2700.000（本局时钟）＋ 81 timer id=10 sec=-1.000（收计时器）
//     **全程没有 152=10（部署阶段）** —— 用户原话「场景房有准备阶段！没部署阶段！」
// 跑法（room 进程带着场景 match.bin 起在 30299；⛔ 名字别叫 probe-scenario —— 那是旧的大厅级场景探针，
//   _work\scenario-probe\regress-20261204.ps1 还按 --port=30308 --state-dir=… 的口径调它）：
//   BaServer --role=probe-scenario-room --port=30299 --timeout-ms=45000
// 三条硬判据（每条都有反例打红过）：
//   ① 202#2 必须**在客户端发 154 之后**才到（否则＝进房就搬 GameRoom ⇒ 遮罩图不消失，2026-12-04 真机）
//   ② 152=1 → 152=20 之间是 **20s 准备倒计时**（timer id=10 从 ~20.0 递减），且**没有 152=10**
//   ③ 进对局时带 id=1 本局时钟 + id=10=-1 收尾帧
public static class ProbeScenarioRoom
{
    public static int Run(string host, int port, string appId, int timeoutMs = 45000)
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
        const string token = "probe-scenario-token";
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
        if (conn == null) { Diag.Err("probe-scenario-room: Connect null"); return 2; }
        Diag.Info("probe-scenario-room: me=" + me + " target=" + host + ":" + port);

        void SendFrame(byte ic, byte ec, byte[] payload)
        {
            var m = client.CreateMessage(4 + payload.Length);
            m.Write(ic); m.Write(ec); m.Write((ushort)payload.Length); m.Write(payload);
            conn.SendMessage(m, NetDeliveryMethod.ReliableOrdered, 20);
        }
        void SendGame(byte code, byte[] payload) => SendFrame(1, code, payload);

        bool sent5 = false, sent154 = false;
        bool got202a = false, got202b = false, battleTypeOk = false, battleAfterLoad = false;
        bool got85 = false, got85BeforeInProcess = false;
        bool gotPrepare20 = false, gotMatchClock = false, gotTerminator = false;
        bool sawDeploy10 = false;
        var statuses = new List<byte>();
        var timerTrace = new List<string>();
        double t202a = -1, t154 = -1, t202b = -1, t1 = -1, tPrep = -1, t20 = -1;   // 秒（相对探针启动）
        long t0 = Environment.TickCount64;
        double Rel() => (Environment.TickCount64 - t0) / 1000.0;

        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (conn.Status == NetConnectionStatus.Connected && !sent5)
            {
                SendFrame((byte)InternalMessageCodes.ClientConnectConfirm, 0, Array.Empty<byte>());
                sent5 = true;
                Diag.Info("probe-scenario-room: sent 5");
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

                    if (ic == (byte)InternalMessageCodes.enterInInstance)
                    {
                        var confirm = BaseMessage.Deserialize<MessEnterInstanceConfirm>(p);
                        var info = confirm.InstanceInfo;
                        if (!got202a)
                        {
                            got202a = true;
                            t202a = Rel();
                            Diag.Info("probe-scenario-room: " + t202a.ToString("F3") + "s 202#1 type=" + info.Type + " frameRate=" + info.FrameRate);
                        }
                        else if (!got202b)
                        {
                            got202b = true;
                            t202b = Rel();
                            battleTypeOk = info.Type == 21 && info.FrameRate == 10;
                            battleAfterLoad = t154 >= 0 && t202b > t154;
                            Diag.Info("probe-scenario-room: " + t202b.ToString("F3") + "s 202#2 type=" + info.Type
                                + " frameRate=" + info.FrameRate + " (154@" + (t154 >= 0 ? t154.ToString("F3") : "无") + "s)");
                        }
                    }
                    else if (ic == 0)
                    {
                        switch (ec)
                        {
                            case MsgCodes.RoomChangedStatus:
                                if (p.Length >= 1)
                                {
                                    statuses.Add(p[0]);
                                    double r = Rel();
                                    Diag.Info("probe-scenario-room: " + r.ToString("F3") + "s 152 status=" + p[0]);
                                    if (p[0] == 1 && t1 < 0) t1 = r;
                                    if (p[0] == 10) sawDeploy10 = true;
                                    if (p[0] == 20 && t20 < 0) t20 = r;
                                }
                                break;
                            case MsgCodes.BuildingSync:
                                got85 = true;
                                if (t20 < 0) got85BeforeInProcess = true;
                                Diag.Info("probe-scenario-room: " + Rel().ToString("F3") + "s 85 BuildingSync");
                                break;
                            case MsgCodes.ScenarioCommand:
                                if (p.Length == 14 && p[0] == 0x08 && p[1] == 0x14 && p[2] == 0x12 && p[3] == 0x0a)
                                {
                                    byte id = p[4];
                                    float sec = BitConverter.ToSingle(p, 5);
                                    if (id == 10 && !gotPrepare20 && sec > 0f && sec <= 25f)
                                    {
                                        gotPrepare20 = true;
                                        tPrep = Rel();
                                        timerTrace.Add("id=10 准备 " + sec.ToString("F1"));
                                        Diag.Info("probe-scenario-room: " + tPrep.ToString("F3") + "s timer10 prepare=" + sec.ToString("F1"));
                                    }
                                    if (id == 10 && sec <= -0.5f)
                                    {
                                        if (!gotTerminator) Diag.Info("probe-scenario-room: " + Rel().ToString("F3") + "s timer10 terminator=" + sec.ToString("F1"));
                                        gotTerminator = true;
                                    }
                                    if (id == 1 && !gotMatchClock && sec > 60f)
                                    {
                                        gotMatchClock = true;
                                        timerTrace.Add("id=1 本局 " + sec.ToString("F1"));
                                        Diag.Info("probe-scenario-room: " + Rel().ToString("F3") + "s timer1 match=" + sec.ToString("F1"));
                                    }
                                }
                                break;
                        }
                    }
                }
                client.Recycle(im);
            }
            // 模拟真客户端：进 WaitingRoom(202#1) 后「加载 1s」再报 154（加载完），之后才该收到 GameRoom 切换
            if (t202a >= 0 && !sent154 && Rel() - t202a >= 1.0)
            {
                SendGame(MsgCodes.RoomClientReadyToPlay, Array.Empty<byte>());
                sent154 = true;
                t154 = Rel();
                Diag.Info("probe-scenario-room: " + t154.ToString("F3") + "s sent 154 (loaded)");
            }
            if (t20 >= 0 && gotTerminator) break;   // 时序全收齐（-1 收尾帧可能晚 ~100ms）
            Thread.Sleep(10);
        }

        double prep2in = (t20 >= 0 && tPrep >= 0) ? t20 - tPrep : -1;
        double t1to20 = (t20 >= 0 && t1 >= 0) ? t20 - t1 : -1;
        double t154to202 = (t202b >= 0 && t154 >= 0) ? t202b - t154 : -1;
        Diag.Info("probe-scenario-room: 读数 154@" + t154.ToString("F3") + " 202#2@" + t202b.ToString("F3")
            + " 152=1@" + t1.ToString("F3") + " 准备20.0@" + tPrep.ToString("F3") + " 152=20@" + t20.ToString("F3")
            + " | 154→202#2=" + t154to202.ToString("F2") + "s 准备→对局=" + prep2in.ToString("F2")
            + "s 1→20=" + t1to20.ToString("F2") + "s | " + string.Join(" / ", timerTrace));

        Check("202#1 WaitingRoom(Type=20/FrameRate=1)", got202a);
        Check("202#2 GameRoom(Type=21/FrameRate=10)", got202b && battleTypeOk);
        Check("★ 202#2 在 154 之后到（进房就搬 ⇒ 遮罩图不消失）", battleAfterLoad);
        Check("154→202#2 在 0.05~1.5s（官方 0.373s）", t154to202 >= 0.05 && t154to202 <= 1.5);
        Check("152 有 1 有 20（且 1 在 20 之前）", statuses.Contains((byte)1) && statuses.Contains((byte)20)
            && statuses.IndexOf((byte)1) < statuses.IndexOf((byte)20));
        Check("场景房 ⛔ 无 152=10 部署阶段", !sawDeploy10 && !statuses.Contains((byte)10));
        Check("准备 timer id=10 从 ~20.0 起（<25）", gotPrepare20);
        Check("准备窗口 19.0~21.5s（官方 19.900→-1 实测 19.9s）", prep2in >= 19.0 && prep2in <= 21.5);
        Check("152=1→152=20 在 19.5~23.0s（官方 22.0s）", t1to20 >= 19.5 && t1to20 <= 23.0);
        Check("进对局发本局时钟 timer id=1", gotMatchClock);
        Check("准备结束 id=10 = -1 收计时器", gotTerminator);
        Check("85 BuildingSync 在准备阶段就发（官方 13.890）", got85 && got85BeforeInProcess);

        try { client.Disconnect("probe done"); } catch { }
        try { client.Shutdown("probe done"); } catch { }
        Thread.Sleep(400);
        Diag.Info(fail == 0 ? "[probe-scenario-room] PASS" : "[probe-scenario-room] FAIL=" + fail);
        return fail;
    }
}
