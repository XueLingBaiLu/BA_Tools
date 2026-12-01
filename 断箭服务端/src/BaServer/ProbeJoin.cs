using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using Lidgren.Network;
using GalaxyCoreCommon;
using GalaxyCoreCommon.InternalMessages;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Lobby;
using NetworkCommon.Messages.Server;
using BaProto;

namespace BaServer;

// G1+G3 端到端探针（真客进厅路径，绕开 EOS invite，用 lobby 浏览器列表）。
// 前置：stack 起 lobby+room；gateA(--token A,port5000)；gateB(--token B,port5002)，均 --lobby-host 服务器机。
// 能红判据：
//   G1 auth IdA!=IdB 且 hail approved id==auth Id（同 token 同 FNV）。
//   G3 gateB /lobby/list 的 l 含活厅(current>=1)；guest 经列表 id hail join 后 202 含双方座位。
public static class ProbeJoin
{
    private sealed class Peer
    {
        public NetClient Client; public NetConnection Conn; public int Id; public bool Sent5;
        public Peer(string appId, string token)
        {
            Id = PlayerIds.FromToken(token);
            Client = new NetClient(new NetPeerConfiguration(appId) { ConnectionTimeout = 10f, PingInterval = 2f, AutoFlushSendQueue = true });
            Client.Start();
        }
        public void Connect(string host, int port, byte[] hail)
        {
            var m = Client.CreateMessage(4 + hail.Length + 18);
            m.Write((byte)0); m.Write((ushort)hail.Length); m.Write(hail);
            m.Write(1448624967u); m.Write((byte)1); m.Write((byte)18);
            m.Write(1); m.Write(0); m.Write(2);
            Conn = Client.Connect(host, port, m);
        }
        public void Confirm() { var m = Client.CreateMessage(4); m.Write((byte)InternalMessageCodes.ClientConnectConfirm); m.Write((byte)0); m.Write((ushort)0); Conn.SendMessage(m, NetDeliveryMethod.ReliableOrdered, 20); }
    }

    private static byte[] HailCreate(string token, string name) => new ServerAuthMessage
    { Token = token, CreationData = new LobbyCreationMessage { Name = name, Type = LobbyType.Skirmish }, AppVersion = "join-0.1" }.Serialize();
    private static byte[] HailJoin(string token, int inst) => new ServerAuthMessage
    { Token = token, JoinData = new JoinMessage { InstanceId = inst }, AppVersion = "join-0.1" }.Serialize();

    private static JsonElement Auth(string gate)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        string j = http.GetStringAsync(gate + "/auth/v2/steam").GetAwaiter().GetResult();
        return JsonDocument.Parse(j).RootElement;
    }

    public static int Run(string host, int lobbyPort, string appId, string gateA, string gateB, int timeoutMs = 30000)
    {
        int fail = 0;
        void Check(string n, bool ok) { Diag.Info((ok ? "  ok   " : "  FAIL ") + n); if (!ok) fail++; }

        var a = Auth(gateA); var b = Auth(gateB);
        string tokA = a.GetProperty("t").GetString(); string tokB = b.GetProperty("t").GetString();
        int idA = a.GetProperty("Id").GetInt32(); int idB = b.GetProperty("Id").GetInt32();
        Check("G1 distinct auth ids", idA != idB && idA > 0 && idB > 0);
        Check("G1 auth==FNV(token)", idA == PlayerIds.FromToken(tokA) && idB == PlayerIds.FromToken(tokB));

        var h = new Peer(appId, tokA);
        h.Connect(host, lobbyPort, HailCreate(tokA, "join lobby"));
        bool h202 = false, g202 = false, listOk = false, seatsOk = false, deckNull = false;
        int lobbyId = 1;
        var deadline = Environment.TickCount64 + timeoutMs;
        Peer g = null;
        while (Environment.TickCount64 < deadline && !(h202 && g202 && listOk && seatsOk))
        {
            if (h.Conn != null && h.Conn.Status == NetConnectionStatus.Connected && !h.Sent5) { h.Confirm(); h.Sent5 = true; }
            if (h202 && g == null)
            {
                // G3：guest 的 gate 浏览器列表须见活厅
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                    string lj = http.GetStringAsync(gateB + "/lobby/list").GetAwaiter().GetResult();
                    var l = JsonDocument.Parse(lj).RootElement.GetProperty("l");
                    foreach (var kv in l.EnumerateObject())
                    {
                        if (kv.Value.GetProperty("d").GetInt32() >= 1) { listOk = true; lobbyId = kv.Value.GetProperty("a").GetInt32(); }
                    }
                }
                catch { }
                g = new Peer(appId, tokB);
                g.Connect(host, lobbyPort, HailJoin(tokB, lobbyId));
            }
            if (g != null && g.Conn != null && g.Conn.Status == NetConnectionStatus.Connected && !g.Sent5) { g.Confirm(); g.Sent5 = true; }
            Pump(h, ref h202, idA, idB, ref seatsOk, true, ref deckNull);
            if (g != null) Pump(g, ref g202, idA, idB, ref seatsOk, false, ref deckNull);
            Thread.Sleep(15);
        }
        Check("G3 lobby list advertises live lobby", listOk);
        Check("room/lobby 202 both", h202 && g202);
        Check("spec-on-join: own 202 ShortDeck==null", deckNull);
        Check("G1+G3 202 seats == auth ids", seatsOk);
        try { h.Client.Shutdown("done"); g?.Client.Shutdown("done"); } catch { }
        Thread.Sleep(300);
        Diag.Info(fail == 0 ? "[probe-join] PASS" : "[probe-join] FAIL=" + fail);
        return fail;
    }

    private static void Pump(Peer p, ref bool got202, int idA, int idB, ref bool seatsOk, bool isHost, ref bool deckNull)
    {
        NetIncomingMessage im;
        while ((im = p.Client.ReadMessage()) != null)
        {
            if (im.MessageType == NetIncomingMessageType.Data)
            {
                byte[] all = im.ReadBytes(im.LengthBytes);
                if (all.Length >= 4 && all[0] == (byte)InternalMessageCodes.enterInInstance)
                {
                    var pay = new byte[all.Length - 4];
                    Array.Copy(all, 4, pay, 0, pay.Length);
                    var confirm = BaseMessage.Deserialize<MessEnterInstanceConfirm>(pay);
                    if (confirm?.InstanceInfo != null)
                    {
                        got202 = true;
                        var rs = BaseMessage.Deserialize<LobbyState>(confirm.InstanceInfo.CustomData);
                        if (rs?.Teams != null)
                        {
                            var ids = new HashSet<int>();
                            int own = isHost ? idA : idB;
                            foreach (var t in rs.Teams.Values)
                                if (t?.Clients != null)
                                    foreach (var kv in t.Clients)
                                    {
                                        ids.Add(kv.Key);
                                        if (kv.Key == own && kv.Value.ShortDeck == null) deckNull = true;
                                    }
                            if (ids.Contains(idA) && ids.Contains(idB)) seatsOk = true;
                        }
                    }
                }
            }
            p.Client.Recycle(im);
        }
    }
}