using System;
using System.Threading;

namespace BaServer;

public static class Program
{
    public static int Main(string[] args)
    {
        string role = "lobby"; int port = 30298;
        string probeHost = "127.0.0.1"; string appId = "BrokenArrowGameServer";   // 探针必须说真客户端同方言
        int roomPort = 30299; string roomHost = "127.0.0.1"; int timeoutMs = 25000; string ending = "";
        // ★ 2026-12-04：探针默认打 30298/30299，但**用户自己的服务端常常就在那两个端口上跑着**。
        //   实测事故：我在用户开着服务端时跑 probe-duo ⇒ 探针连到用户的大厅/房间，14 条 FAIL 全是串台（不是回归）。
        //   ⇒ `--lobby-port=` 可把探针整条链搬到空端口（两个服务端进程也用同样两个端口起）。
        int lobbyPort = 30298;
        // ⚠ 2026-12-03 实测：probe-duo 的流程要走过 准备阶段+部署阶段 才进 InProcess（默认 20s+60s=80s），
        //   而这里原先给它的默认超时是 25s（ProbeDuo.Run 自己的签名默认是 90000）⇒ 谁跑谁红，
        //   一跑就 12 条 FAIL 看着像 12 个功能缺失，实际全是超时（详见 STATUS 2026-12-03 块）。
        int duoTimeoutMs = 90000;
        foreach (var a in args)
        {
            int eq = a.IndexOf('=');
            if (eq < 0) continue;
            string k = a.Substring(0, eq).TrimStart('-');
            string v = a.Substring(eq + 1);
            switch (k)
            {
                case "role": role = v; break;
                case "port": port = int.Parse(v); break;
                case "host": probeHost = v; break;
                case "app-id": appId = v; break;
                case "room-port": roomPort = int.Parse(v); break;
                case "lobby-port": lobbyPort = int.Parse(v); break;
                case "room-host": roomHost = v; break;
                case "timeout-ms": timeoutMs = int.Parse(v); duoTimeoutMs = timeoutMs; break;
                case "ending": ending = v; break;
            }
        }
        Diag.Open(role);
        if (role == "selftest") { return SelfTest.Run(); }
        if (role == "dump-lobby")
        {
            // 临时取证探针：解码官方 golden 202 / 或本地 Build 的 202，逐队打印国家口径（bug1 对照）。
            string file = null; bool asRoom = false;
            foreach (var a in args) { if (a.StartsWith("--file=")) file = a.Substring(7); if (a == "--room") asRoom = true; }
            byte[] bytes = file != null ? System.IO.File.ReadAllBytes(file)
                : BaServer.Lobby.LobbyModel.Build(1, "host", "dump", NetworkCommon.Enums.LobbyType.Skirmish).State.Serialize();
            if (asRoom)
            {
                var rs = GalaxyCoreCommon.BaseMessage.Deserialize<NetworkCommon.Messages.Game.RoomState>(bytes);
                Console.WriteLine("ROOM host=" + rs.HostId);
                foreach (var kv in rs.Teams)
                {
                    var t = kv.Value;
                    Console.WriteLine("team " + kv.Key + " Country=" + t.Country);
                    foreach (var s in t.Slots) if (s.Status == NetworkCommon.Enums.LobbySlotStatus.Occupied) Console.WriteLine("  slot " + s.ClientId + " country=" + s.Country);
                    foreach (var c in t.Clients) Console.WriteLine("  client " + c.Key + " team=" + c.Value.TeamSide + " country=" + c.Value.Country + " slot=" + c.Value.SlotIdx);
                }
                return 0;
            }
            var st = GalaxyCoreCommon.BaseMessage.Deserialize<NetworkCommon.Messages.Lobby.LobbyState>(bytes);
            Console.WriteLine("name=" + st.Name + " host=" + st.HostId);
            foreach (var kv in st.Teams)
            {
                var t = kv.Value;
                Console.WriteLine("team " + kv.Key + " Country=" + t.Country);
                foreach (var s in t.Slots) if (s.Status == NetworkCommon.Enums.LobbySlotStatus.Occupied) Console.WriteLine("  slot " + s.ClientId + " country=" + s.Country);
                foreach (var c in t.Clients) Console.WriteLine("  client " + c.Key + " team=" + c.Value.TeamSide + " country=" + c.Value.Country + " slot=" + c.Value.SlotIdx);
            }
            Console.WriteLine("options.allowed: " + (st.Options?.AllowedCountries == null ? "(null)" : string.Join(";", System.Linq.Enumerable.Select(st.Options.AllowedCountries, kv => kv.Key + "=[" + string.Join(",", kv.Value) + "]"))));
            return 0;
        }
        if (role == "transform-analysis") { return TransformAnalysis.Run(args.Length > 1 ? args[1] : System.IO.Path.Combine(AppContext.BaseDirectory, "captures", "room-31085.bin")); }
        if (role == "probe") { return Probe.Run(probeHost, port, appId); }
        if (role == "probe-room") { return ProbeRoom.Run(probeHost, port, appId, timeoutMs); }
        // 场景房相位探针（room 级）：要等 2s settle + 20s 准备 + 收尾帧 ⇒ 默认给 45s（官方实测 1→对局 22.0s）
        if (role == "probe-scenario-room") { return ProbeScenarioRoom.Run(probeHost, port, appId, timeoutMs > 25000 ? timeoutMs : 45000); }
        if (role == "probe-duo")
        {
            int rc = ProbeDuo.Run(probeHost, lobbyPort, roomPort, appId, duoTimeoutMs, ending);
            if (rc != 0)
            {
                // 红的时候把"跑法"直接印出来，省得下次又把超时当成 12 个功能缺失。
                Console.WriteLine("hint: probe-duo 的脚本要走到 准备+部署 之后（默认时序合计 80s）。");
                Console.WriteLine("hint: 想在 15s 内全绿，把短时序设在 **room 进程** 上：");
                Console.WriteLine("      BA_PREPARE_MS=2000 BA_DEPLOY_MS=3000 BA_OBJ_MS=5000 BA_MATCH_MS=30000");
                Console.WriteLine("      并用 timeout-ms >= 60000 跑探针；缺 BA_MATCH_MS 时 M2 的两条（81:11 / 82）必然红。");
            }
            return rc;
        }
        if (role == "probe-spec") { return ProbeSpec.Run(probeHost, lobbyPort, roomPort, appId, timeoutMs); }
        if (role == "probe-join")
        {
            string gateA = "http://127.0.0.1:5000", gateB = "http://127.0.0.1:5002";
            foreach (var a in args)
            {
                if (a.StartsWith("--gate-a=")) gateA = a.Substring(9);
                if (a.StartsWith("--gate-b=")) gateB = a.Substring(9);
            }
            return ProbeJoin.Run(probeHost, 30298, appId, gateA, gateB, timeoutMs);
        }
        Diag.Info("BaServer · role=" + role + " udp=" + port + " room=" + roomHost + ":" + roomPort);
        var host = new Host { Role = role, Port = port, RoomHost = roomHost, RoomPort = roomPort };
        host.Start();
        Console.CancelKeyPress += (s, e) =>
        {
            e.Cancel = true;
            Diag.Info("ctrl+c -> stop");
            try { GalaxyCoreServer.GalaxyCore.Stop(); } catch { }
            Environment.Exit(0);
        };
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }
}