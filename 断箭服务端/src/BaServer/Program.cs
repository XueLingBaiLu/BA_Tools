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
                case "room-host": roomHost = v; break;
                case "timeout-ms": timeoutMs = int.Parse(v); break;
                case "ending": ending = v; break;
            }
        }
        Diag.Open(role);
        if (role == "selftest") { return SelfTest.Run(); }
        if (role == "transform-analysis") { return TransformAnalysis.Run(args.Length > 1 ? args[1] : @"D:\断箭模组制作\断箭服务端\captures\room-31085.bin"); }
        if (role == "probe") { return Probe.Run(probeHost, port, appId); }
        if (role == "probe-room") { return ProbeRoom.Run(probeHost, port, appId, timeoutMs); }
        if (role == "probe-duo") { return ProbeDuo.Run(probeHost, 30298, roomPort, appId, timeoutMs, ending); }
        if (role == "probe-spec") { return ProbeSpec.Run(probeHost, 30298, roomPort, appId, timeoutMs); }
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