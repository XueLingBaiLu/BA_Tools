using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace BaServer;

// G3 跨机活厅查询口：lobby 角色起一个 0.0.0.0:5001 的极简 HTTP，
// 供**另一台机器**的 BaGate /lobby/list 拉取活厅（每机各跑 gate、--lobby-host 指向服务器机）。
// 用 TcpListener 手写 HTTP，⛔ HttpListener（* 绑定需 URL ACL/管理员）。
// 判据：GET /lobby-status 返回 {id,name,type,max,current,host}；无厅时 current=0。
public static class HttpStatus
{
    public static void Start(int port)
    {
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        var t = new Thread(() => Loop(listener)) { IsBackground = true, Name = "http-status" };
        t.Start();
        Diag.Info("http-status listening 0.0.0.0:" + port);
    }

    private static void Loop(TcpListener listener)
    {
        while (true)
        {
            TcpClient c = null;
            try
            {
                c = listener.AcceptTcpClient();
                using (c)
                {
                    c.ReceiveTimeout = 2000;
                    var stream = c.GetStream();
                    var buf = new byte[4096];
                    int n = stream.Read(buf, 0, buf.Length);
                    string req = Encoding.UTF8.GetString(buf, 0, n);
                    string body;
                    if (req.StartsWith("POST /auth-map", StringComparison.OrdinalIgnoreCase))
                        body = MergeAuthMap(req);   // 跨机 gate 推送 token→官方Id（B 的 NRE 根因修复）
                    else
                        body = Build();
                    byte[] payload = Encoding.UTF8.GetBytes(body);
                    string head = "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n";
                    byte[] hb = Encoding.UTF8.GetBytes(head);
                    stream.Write(hb, 0, hb.Length);
                    stream.Write(payload, 0, payload.Length);
                }
            }
            catch (Exception ex)
            {
                Diag.Warn("http-status: " + ex.Message);
                try { c?.Close(); } catch { }
            }
        }
    }

    // 跨机身份共享：gate 记 auth 后 POST {token,id}，合并进本进程读的 auth-map.json。
    private static string MergeAuthMap(string req)
    {
        try
        {
            int i = req.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (i < 0) return "{}";
            string json = req.Substring(i + 4);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            string token = doc.RootElement.GetProperty("token").GetString();
            int id = doc.RootElement.GetProperty("id").GetInt32();
            if (string.IsNullOrEmpty(token) || id <= 0) return "{}";
            string path = Path.Combine(Host.StateDir(), "auth-map.json");
            var map = new Dictionary<string, int>();
            if (File.Exists(path))
                try { map = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path)) ?? map; } catch { }
            map[token] = id;
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(map));
            if (doc.RootElement.TryGetProperty("name", out var nm) && nm.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                string name = nm.GetString();
                if (!string.IsNullOrEmpty(name))
                {
                    string npath = Path.Combine(Host.StateDir(), "auth-name.json");
                    var nmap = new Dictionary<string, string>();
                    if (File.Exists(npath)) try { nmap = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(npath)) ?? nmap; } catch { }
                    nmap[token] = name;
                    File.WriteAllText(npath, System.Text.Json.JsonSerializer.Serialize(nmap));
                }
            }
            Diag.Info("auth-map merged token->" + id);
        }
        catch (Exception ex) { Diag.Warn("auth-map merge: " + ex.Message); }
        return "{}";
    }

    private static string Build()
    {
        // 多厅（2026-12-01）：{"s":[{id,name,type,max,current,host},...]}；gate 逐条转 ModelLobbyList。
        var h = Host.Instance;
        var arr = new List<string>();
        if (h != null)
            foreach (var s in h.Sessions.Values)
            {
                int current = s.Roster.Count;
                string name = s.Lobby?.State?.Name ?? "local lobby";
                int type = s.Roster.Count > 0 ? s.Roster[0].LobbyTypeByte : 0;
                int host = s.HostId;
                int id = s.InstanceId;
                // 可玩槽=Alpha5+Bravo5=10（22:1x 用户点名 1/16 应为 1/10）
                arr.Add("{\"id\":" + id + ",\"name\":\"" + Escape(name) + "\",\"type\":" + type +
                        ",\"max\":10,\"current\":" + current + ",\"host\":" + host + "}");
            }
        return "{\"s\":[" + string.Join(",", arr) + "]}";
    }

    private static string Escape(string s)
    {
        var sb = new StringBuilder();
        foreach (char ch in s)
        {
            if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
            else if (ch < 32) sb.Append(' ');
            else sb.Append(ch);
        }
        return sb.ToString();
    }
}