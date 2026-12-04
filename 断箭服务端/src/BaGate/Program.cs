// BaGate — 自建后端通道① REST + 通道③ WS（重做版，2026-11-27）
// 路由形状全继承二代真机/官方录制 A 级读数（归档 BaGate/Program.cs 头注，逐条有 ISIL/录制出处）：
//   handshake 必须 2xx + 原样回显 X-Handshake（RestPinger:245-268 op_Inequality，否则回退官方）
//   /user/<id>/items 必须 JSON 数组（对象 ⇒ JsonSerializationException，Gamelog 11-14 L247）
//   /user/<id> 必须对象（null ⇒ FillUserEmptyCustomization NRE）；/user/<id>/ab 必须 []（null ⇒ SetAbGroups NRE）
//   /monitoring/masterOnline 必须对象（裸 0 ⇒ Int64→RestMasterOnline 转换异常，卡授权）
//   /triggers 必须 {}（null ⇒ GetValueOrDefault ArgumentNullException）
//   未知路由回 null（唯一不会触发 L247 类异常的形状）
//   auth.Id == PlayerIds.FromToken(t) == 服务端 hail 派生 id（OnEnterLobby TryGetClientById NRE 证据）
//   WS 必须保持打开（二代真机：WS 开着客户端才继续走 UDP）；HTTP 探测 /ws/connect 要 2xx
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace BaGate;

internal sealed class Options
{
    public int Port = 5000;
    public string Prefix = "/ba-gxxxxxx";   // API 槽 32B URL 的前缀；gate 槽 31B(/ba-gxxxxx) 靠后缀匹配同样命中
    public string LobbyHost = "127.0.0.1";
    public int LobbyPort = 30298;
    public string LogPath = "";
    // G1：每机一个 gate，--token 区分身份（auth Id 与 hail 同 token 同 FNV ⇒ 座位/NRE 口径一致）。
    public string Token = "local-dev-token";
    public bool TokenExplicit = false;   // 只有显式 --token 才锁定；否则官方不可用时用本机持久 token（两机不撞）
    public bool LocalTokenReady = false;
    // G3：跨机活厅查询口（服务器机 BaServer lobby 的 HttpStatus）。
    public int StatusPort = 5001;
    // hybrid（2026-11-30 用户裁定）：账号类转发官方、房间类自答。
    public bool OfficialAuth = false;
    public string OfficialBase = "https://gate-china.brokenarrowgame.store";
    // ★ 2026-12-01 官方 EAC 维护实测：官方 auth 502 ⇒ 客户端进不了多人 ⇒ 建不了房。
    //   房间流程（hail/22/24/27/150）全在本地 BaServer，不依赖官方 ⇒ 官方不可用时本地兜底，照常建房。
    public bool OfficialFallback = true;
    public int OfficialTimeoutMs = 15000;   // 官方连不上时最多等这么久再兜底（5s 太短：官方 auth 常 6~10s，会误判成维护期、全变本地 Player）
    public string StateDir = "";
    public bool Capture = false;
    public int UdpProxyPort = 0;
    public string UdpTargetFile = "";
}

internal static class Router
{
    private const string JsonType = "application/json; charset=utf-8";
    private const string TextType = "text/plain; charset=utf-8";
    private static readonly char[] Slash = { '/' };

    public static string Normalize(string rawPath, string prefix)
    {
        string p = string.IsNullOrEmpty(rawPath) ? "/" : rawPath;
        int q = p.IndexOf('?');
        if (q >= 0) p = p.Substring(0, q);
        if (!string.IsNullOrEmpty(prefix))
        {
            string pre = prefix.TrimEnd(Slash);
            if (pre.Length > 0 && p.StartsWith(pre, StringComparison.OrdinalIgnoreCase)) p = p.Substring(pre.Length);
        }
        if (p.Length == 0) p = "/";
        if (p.Length > 1) p = p.TrimEnd(Slash);
        return p;
    }

    // hybrid：账号类路由（转发官方）；其余（lobby/servers/ws）自答。
    public static bool IsAccountRoute(string n)
    {
        if (Ends(n, "/auth/v2/steam") || Ends(n, "/auth/v2/login") || Ends(n, "/auth/v2/vkplay") || Ends(n, "/auth/ping")) return true;
        if (IsUserItems(n) || IsUserAb(n) || IsUserRoot(n, out _)) return true;
        if (Ends(n, "/user") || Ends(n, "/items/check")) return true;
        if (Contains(n, "/triggers") || Contains(n, "/statistic") || Contains(n, "/config/")) return true;
        return false;
    }

    private static bool Ends(string n, string tail) =>
        n.Equals(tail, StringComparison.OrdinalIgnoreCase) || n.EndsWith(tail, StringComparison.OrdinalIgnoreCase);
    private static bool Contains(string n, string part) => n.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool IsUserItems(string n)
    {
        string[] s = n.Split(Slash);
        return s.Length >= 4 && s[s.Length - 1].Equals("items", StringComparison.OrdinalIgnoreCase)
            && s[s.Length - 3].Equals("user", StringComparison.OrdinalIgnoreCase);
    }
    private static bool IsUserAb(string n)
    {
        string[] s = n.Split(Slash);
        return s.Length >= 4 && s[s.Length - 3].Equals("user", StringComparison.OrdinalIgnoreCase)
            && s[s.Length - 1].Equals("ab", StringComparison.OrdinalIgnoreCase);
    }
    private static bool IsUserRoot(string n, out int uid)
    {
        uid = 0;
        string[] s = n.Split(Slash);
        return s.Length >= 3 && s[s.Length - 2].Equals("user", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(s[s.Length - 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out uid);
    }

    public static (int status, string kind, string body, string type) Route(string method, string rawPath, Options o)
    {
        string n = Normalize(rawPath, o.Prefix);
        if (Ends(n, "/handshake")) return (200, "handshake", "", TextType);
        if (Ends(n, "/auth/v2/steam") || Ends(n, "/auth/v2/login") || Ends(n, "/auth/v2/vkplay"))
            return (200, "auth_login", AuthJson(o), JsonType);
        if (Ends(n, "/auth/ping")) return (200, "auth_ping", "", TextType);
        if (Ends(n, "/lobby/list")) return (200, "lobby_list", LobbyListJson(o), JsonType);
        if (Ends(n, "/lobby/getServer")) return (200, "lobby_getserver", LobbyServerJson(o), JsonType);
        if (Ends(n, "/servers/gameServersAddresses")) return (200, "game_servers", JsonSerializer.Serialize(new object[] { o.LobbyHost }), JsonType);
        if (Ends(n, "/servers/getProxyV2") || Ends(n, "/servers/getproxy"))
            return (200, "proxy_v2", JsonSerializer.Serialize(new object[] { new Dictionary<string, object> { { "Ip", o.LobbyHost }, { "Load", 0.0 }, { "Region", "CN" } } }), JsonType);
        if (Ends(n, "/servers/reconnectInfo")) return (200, "json_null", "null", JsonType);
        if (Ends(n, "/servers/GameServerPing")) return (200, "ping_ack", "", TextType);
        if (Ends(n, "/monitoring/masterOnline")) return (200, "master_online", MasterOnlineJson(), JsonType);
        if (Ends(n, "/items/check")) return (200, "items_check", "[]", JsonType);
        if (IsUserItems(n)) return (200, "user_items", ItemsJson(), JsonType);
        if (IsUserAb(n)) return (200, "user_ab", "[]", JsonType);
        if (IsUserRoot(n, out int uid)) return (200, "user_info", JsonSerializer.Serialize(UserObject(uid)), JsonType);
        // ★ 2026-12-01：客户端会用 SteamID64（>int32）查用户；旧版落到 unknown_null ⇒
        //   NetworkUserService.FillUserEmptyCustomization(null) NRE（20:37 真机日志）。
        //   返回一个完整 RestUserInfo 形状（id=0，steamId=原串），不再给 null。
        if (IsSteamUser(n, out string steamId)) return (200, "user_info_steam", JsonSerializer.Serialize(SteamUserObject(steamId)), JsonType);
        if (Ends(n, "/user")) return (200, "user_list", "[]", JsonType);
        if (Contains(n, "/config/")) return (200, "json_null", "null", JsonType);
        if (Contains(n, "/triggers")) return (200, "triggers", TriggersJson(), JsonType);
        if (Contains(n, "/statistic")) return (200, "json_null", "null", JsonType);
        if (Ends(n, "/ws/connect")) return (200, "ws_probe_ok", "", TextType);
        if (Contains(n, "/user")) return (200, "json_null", "null", JsonType);
        return (200, "unknown_null", "null", JsonType);
    }

    // RestAuthResponse 键 = dump.cs [JsonProperty]（al/t/cl/recn/l/plt/s/d/r/e/alc/lre/dt + Id）
    private static string AuthJson(Options o)
    {
        int pid = BaProto.PlayerIds.FromToken(o.Token);
        var resp = new Dictionary<string, object>
        {
            { "Id", pid }, { "al", 1 }, { "t", o.Token }, { "cl", UserObject(pid) },
            { "recn", null }, { "l", new int[] { pid } }, { "plt", Array.Empty<int>() },
            { "s", 1L }, { "d", Array.Empty<int>() }, { "r", "LOCAL" }, { "e", 1 },
            { "alc", 0 }, { "lre", "" }, { "dt", "" },
        };
        return JsonSerializer.Serialize(resp);
    }

    // RestUserInfo：官方真机录制形状（camelCase，cst 里 PascalCase Avatar）
    private static Dictionary<string, object> UserObject(int id) => new()
    {
        { "id", id },
        { "name", "Player" + id.ToString(CultureInfo.InvariantCulture) },
        { "steamId", "76561197960287930" },
        { "cst", new Dictionary<string, object> { { "Avatar", 0 } } },
        { "lvl", 100 }, { "rt", 1500.0 }, { "rk", -1 }, { "rtgms", 5 },
        { "marketId", "local" }, { "marketType", 0 },
    };

    // 非 int32 的用户 id（SteamID64 等）：仍给完整 RestUserInfo 形状，id 用 0，steamId 原样。
    private static bool IsSteamUser(string n, out string steamId)
    {
        steamId = null;
        var m = System.Text.RegularExpressions.Regex.Match(n, @"^/user/(\d{11,})$");
        if (!m.Success) return false;
        steamId = m.Groups[1].Value;
        return true;
    }

    private static Dictionary<string, object> SteamUserObject(string steamId) => new()
    {
        { "id", 0 },
        { "name", "Player" + steamId },
        { "steamId", steamId },
        { "cst", new Dictionary<string, object> { { "Avatar", 0 } } },
        { "lvl", 100 }, { "rt", 1500.0 }, { "rk", -1 }, { "rtgms", 5 },
        { "marketId", "local" }, { "marketType", 0 },
    };

    // RestMasterOnline：官方 camelCase 7 键
    private static string MasterOnlineJson() => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        { "online", 0 }, { "inLobby", 0 }, { "inSearching", 0 }, { "teamMapping", 0 },
        { "inBattle", 0 }, { "instances", 0 }, { "statusCode", 200 },
    });

    // 68 计数器键 + 空串键（官方 /triggers/all 1552B 响应实测；缺键客户端直取抛 KeyNotFound）
    private static readonly string[] TriggerKeys =
    {
        "ch_ban_count", "combined_specs_exp_3_13", "combined_specs_exp_3_4", "combined_specs_exp_3_6", "combined_specs_exp_4_5", "combined_specs_exp_7_8", "combined_specs_exp_9_10", "combined_specs_exp_9_15", "dlc_ownership_1", "dlc_ownership_2", "exp_count", "fights_count_ct", "fights_count_rt", "fights_count_sk", "leave_count_ct", "leave_count_rt", "level_count", "login_count", "loss_count_ct", "loss_count_sk", "match_duration_time_sec_ct", "match_duration_time_sec_rt", "match_duration_time_sec_sk", "medal_1", "medal_6", "medal_7", "nation_exp_1", "nation_exp_2", "play_map_10", "play_map_12", "play_map_14", "play_map_15", "play_map_20", "play_map_25", "play_map_3", "play_map_4", "play_map_5", "spec_exp_10", "spec_exp_13", "spec_exp_15", "spec_exp_3", "spec_exp_4", "spec_exp_5", "spec_exp_6", "spec_exp_7", "spec_exp_8", "spec_exp_9", "supply_captured_by_enemy_count", "supply_pts_consumed", "units_airdropped_count", "units_killed_cost_ct", "units_killed_cost_rt", "units_killed_cost_sk", "units_killed_count_ct", "units_killed_count_rt", "units_killed_count_sk", "units_killed_friendly_fire_count", "units_lost_cost_ct", "units_lost_cost_rt", "units_lost_cost_sk", "units_lost_count_ct", "units_lost_count_rt", "units_lost_count_sk", "units_lost_friendly_fire_count", "units_refunded_count", "units_self_destruction_count", "win_count_ct", "zone_captured_count",
    };
    private static string TriggersJson()
    {
        var d = new Dictionary<string, object> { { "", 0 } };
        foreach (string k in TriggerKeys) d[k] = 0;
        return JsonSerializer.Serialize(d);
    }

    // 官方 /user/<id>/items 实测 25 个 item id
    private static readonly int[] ItemIds = { 254, 1548, 284, 300, 308, 316, 324, 332, 340, 348, 2577, 82, 83, 20, 84, 73, 74, 75, 76, 2685, 2686, 2687, 68, 2669, 102 };
    private static string ItemsJson() => JsonSerializer.Serialize(ItemIds);

    // LobbyServer: i=Id n=Port p=Ip h=ProxyPort（端口是大厅 30298，房间地址走 150）
    private static string LobbyServerJson(Options o) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        { "i", 0 }, { "n", o.LobbyPort }, { "p", o.LobbyHost }, { "h", 0 },
    });

    // ModelLobbyList: s=Servers l=Lobbies。G3：l 从服务器机 HttpStatus 拉活厅（官方 ModelLobbyInfo 键 a..i）。
    private static string LobbyListJson(Options o)
    {
        var server = new Dictionary<string, object> { { "i", 0 }, { "n", o.LobbyPort }, { "p", o.LobbyHost }, { "h", 0 } };
        var lobbies = new Dictionary<string, object>();
        foreach (var info in FetchLobbies(o))
        {
            if ((int)info["current"] <= 0) continue;
            // a=LobbyId b=name c=max d=current e=type f=IsPrivate(0=公开可见) g=haspwd h=removed i=ServerID
            lobbies[info["id"].ToString()] = new Dictionary<string, object>
            {
                { "a", info["id"] }, { "b", info["name"] }, { "c", info["max"] }, { "d", info["current"] },
                { "e", info["type"] }, { "f", (byte)0 }, { "g", (byte)0 }, { "h", (byte)0 }, { "i", 0 },
            };
        }
        return JsonSerializer.Serialize(new Dictionary<string, object> { { "s", new object[] { server } }, { "l", lobbies } });
    }

    // 拉服务器机活厅（跨机，多厅数组 2026-12-01）。失败/无厅返回空表（l 空表，客户端浏览器无房）。
    private static List<Dictionary<string, object>> FetchLobbies(Options o)
    {
        var list = new List<Dictionary<string, object>>();
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMilliseconds(1500) };
            string json = http.GetStringAsync("http://" + o.LobbyHost + ":" + o.StatusPort + "/lobby-status").GetAwaiter().GetResult();
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("s", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var r in arr.EnumerateArray())
                    list.Add(new Dictionary<string, object>
                    {
                        { "id", r.GetProperty("id").GetInt32() }, { "name", r.GetProperty("name").GetString() },
                        { "type", r.GetProperty("type").GetInt32() }, { "max", r.GetProperty("max").GetInt32() },
                        { "current", r.GetProperty("current").GetInt32() },
                    });
        }
        catch { }
        return list;
    }
}

internal static class Program
{
    private static StreamWriter _log;
    private static readonly object _lock = new();

    private static void Log(string line)
    {
        lock (_lock)
        {
            // ⚠ 同上（BaServer\Diag.cs 那条）：Console 写失败不许连坐文件日志。
            try { Console.WriteLine(line); } catch { }
            try { _log?.WriteLine(line); } catch { }
        }
    }

    private static int Main(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port": o.Port = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--prefix": o.Prefix = args[++i]; break;
                case "--lobby-host": o.LobbyHost = args[++i]; break;
                case "--lobby-port": o.LobbyPort = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--log": o.LogPath = args[++i]; break;
                case "--token": o.Token = args[++i]; o.TokenExplicit = true; break;
                case "--status-port": o.StatusPort = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--official-auth": o.OfficialAuth = true; break;
                case "--official-base": o.OfficialBase = args[++i]; break;
                case "--official-timeout-ms": o.OfficialTimeoutMs = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--no-official-fallback": o.OfficialFallback = false; break;
                case "--state-dir": o.StateDir = args[++i]; break;
                case "--capture-official": o.Capture = true; break;
                case "--udp-proxy": o.UdpProxyPort = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--udp-target-file": o.UdpTargetFile = args[++i]; break;
                case "--selftest-state-map": return StateMapSelfTest();
            }
        }
        if (o.Capture) o.OfficialFallback = false;
        if (string.IsNullOrEmpty(o.StateDir))
        {
            // 2026-12-01：默认 exe 旁（旧 6 级上溯在浅 release 目录落 D:\ 被拒，auth-map 丢）。
            string ov = Environment.GetEnvironmentVariable("BA_STATE_DIR");
            o.StateDir = string.IsNullOrEmpty(ov) ? Path.Combine(AppContext.BaseDirectory, "state") : ov;
        }
        if (string.IsNullOrEmpty(o.LogPath))
            o.LogPath = Path.Combine(AppContext.BaseDirectory, "logs", "gate-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Environment.ProcessId + ".log");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(o.LogPath)));
        // FileShare.ReadWrite：多 gate 同目录不互锁（2026-11-30 双 gate 同秒撞名实测崩溃）
        // ⚠ 2026-12-03 实测：`AutoFlush=true` 只冲编码缓冲，FileStream 还有 4KB 缓冲 ⇒
        //   真机那一局 gate 日志在磁盘上一直是 0 字节（我发了个请求后它才一次跳出 3299 字节）。
        //   bufferSize:1 = 每次写直通磁盘，排障时必须即时可见。
        _log = new StreamWriter(new FileStream(o.LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, bufferSize: 1)) { AutoFlush = true };

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:" + o.Port.ToString(CultureInfo.InvariantCulture));
        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        app.Run(ctx => Handle(ctx, o));
        Log("BaGate listening on http://127.0.0.1:" + o.Port + o.Prefix + " (lobby " + o.LobbyHost + ":" + o.LobbyPort + ")"
            + " official-auth=" + (o.OfficialAuth ? "on" : "off") + " fallback=" + (o.OfficialFallback ? "on" : "off")
            + (o.OfficialAuth ? " base=" + o.OfficialBase : ""));
        app.RunAsync().GetAwaiter().GetResult();
        return 0;
    }

    private static async Task Handle(HttpContext ctx, Options o)
    {
        var req = ctx.Request;
        string rawPath = req.Path.HasValue ? req.Path.Value : "/";
        if (ctx.WebSockets.IsWebSocketRequest && rawPath.IndexOf("/ws/connect", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            await HandleWebSocket(ctx, rawPath);
            return;
        }
        string hs = req.Headers["X-Handshake"].ToString();
        if (o.Capture)
        {
            bool okCap = await ProxyOfficial(ctx, o, rawPath);
            if (!okCap) { ctx.Response.StatusCode = 502; Log("CAPTURE official unavailable " + req.Method + " " + rawPath); }
            return;
        }
        if (o.OfficialAuth && Router.IsAccountRoute(Router.Normalize(rawPath, o.Prefix)))
        {
            string n = Router.Normalize(rawPath, o.Prefix);
            bool isAuthLogin = n.IndexOf("/auth/v2/", StringComparison.OrdinalIgnoreCase) >= 0;
            // ★ 2026-12-01：官方 auth 超时/失败后本地 token 只对本地有效；若后续 /user、/triggers 还转官方，
            //   官方会 401/null ⇒ NetworkUserService.FillUserEmptyCustomization(null) NRE（20:37 真机）。
            //   ⇒ 一旦本地兜底，账号类路由全部本地答；只保留 /auth/v2/* 继续试官方以恢复。
            if (!_localAuth || isAuthLogin)
            {
                if (await ProxyOfficial(ctx, o, rawPath)) return;
                if (rawPath.IndexOf("/auth/", StringComparison.OrdinalIgnoreCase) >= 0) EnsureLocalToken(o);
                _localAuth = true;
                Log(DateTime.UtcNow.ToString("HH:mm:ss.fff") + " PROXY FALLBACK " + req.Method + " " + rawPath + " (local auth mode on)");
            }
            else
            {
                if (n.IndexOf("/auth/", StringComparison.OrdinalIgnoreCase) >= 0) EnsureLocalToken(o);
                Log(DateTime.UtcNow.ToString("HH:mm:ss.fff") + " LOCAL AUTH MODE " + req.Method + " " + rawPath);
            }
        }
        var ans = Router.Route(req.Method, rawPath, o);
        byte[] payload = Encoding.UTF8.GetBytes(ans.body ?? "");
        if (!string.IsNullOrEmpty(hs)) ctx.Response.Headers["X-Handshake"] = hs;   // ★ 原样回显（每个响应）
        ctx.Response.StatusCode = ans.status;
        ctx.Response.ContentType = ans.type;
        ctx.Response.ContentLength = payload.Length;
        if (payload.Length > 0) await ctx.Response.Body.WriteAsync(payload);
        Log(DateTime.UtcNow.ToString("HH:mm:ss.fff") + " " + req.Method + " " + rawPath + " hs=" + (hs.Length > 0 ? "yes" : "-")
            + " -> " + ans.status + " " + payload.Length + "B kind=" + ans.kind);
    }

    // hybrid：账号类请求原样转发官方（method/path+query/body/关键头），回官方响应。
    // 官方不可用（连不上/超时/5xx）⇒ 返回 false，由 Handle 走本地兜底（房间流程不依赖官方）。
    // auth 成功时记 token→官方Id 表，供 BaServer OnGalaxyConnect 取真实 Id（座位/NRE 口径）。
    private static async Task<bool> ProxyOfficial(HttpContext ctx, Options o, string rawPath)
    {
        var req = ctx.Request;
        // 客户端两槽前缀（API 6x / GATE 5x）都要剥掉，官方只认真实路径（16:4x 真机：5x 带前缀转发失败）
        string clean = System.Text.RegularExpressions.Regex.Replace(rawPath, "^/ba-gx+", "");
        string url = o.OfficialBase.TrimEnd('/') + clean + req.QueryString;
        try
        {
            using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromMilliseconds(Math.Max(1000, o.OfficialTimeoutMs)),
            };
            using var msg = new System.Net.Http.HttpRequestMessage(new System.Net.Http.HttpMethod(req.Method), url);
            if (req.ContentLength > 0 || req.Headers.TransferEncoding.Count > 0)
            {
                using var ms = new MemoryStream();
                await req.Body.CopyToAsync(ms);
                msg.Content = new System.Net.Http.ByteArrayContent(ms.ToArray());
                if (!string.IsNullOrEmpty(req.ContentType)) msg.Content.Headers.TryAddWithoutValidation("Content-Type", req.ContentType);
            }
            // ★ Authorization 必转（triggers/auth-ping 带 Bearer token，缺它=401/400，16:43 真机实测）
            foreach (var h in new[] { "X-Handshake", "Accept", "User-Agent", "Authorization", "Cookie", "token" })
                if (!string.IsNullOrEmpty(req.Headers[h].ToString())) msg.Headers.TryAddWithoutValidation(h, req.Headers[h].ToString());
            using var resp = await http.SendAsync(msg);
            int code = (int)resp.StatusCode;
            // 5xx = 官方自己挂了（维护中 502/503）：不把错误页塞给客户端，转本地兜底。
            if (o.OfficialFallback && code >= 500)
            {
                Log(DateTime.UtcNow.ToString("HH:mm:ss.fff") + " PROXY UNAVAILABLE " + req.Method + " " + rawPath + " -> " + code);
                return false;
            }
            byte[] body = await resp.Content.ReadAsByteArrayAsync();
            if (o.Capture && o.UdpProxyPort > 0 && code == 200 && rawPath.IndexOf("/lobby/getServer", StringComparison.OrdinalIgnoreCase) >= 0)
                body = RewriteGetServer(body, o);
            ctx.Response.StatusCode = code;
            string ct = resp.Content.Headers.ContentType?.ToString();
            if (!string.IsNullOrEmpty(ct)) ctx.Response.ContentType = ct;
            if (resp.Headers.TryGetValues("X-Handshake", out var hsv)) ctx.Response.Headers["X-Handshake"] = string.Join("", hsv);
            else if (!string.IsNullOrEmpty(req.Headers["X-Handshake"].ToString())) ctx.Response.Headers["X-Handshake"] = req.Headers["X-Handshake"].ToString();
            ctx.Response.ContentLength = body.Length;
            if (body.Length > 0) await ctx.Response.Body.WriteAsync(body);
            Log(DateTime.UtcNow.ToString("HH:mm:ss.fff") + " PROXY " + req.Method + " " + rawPath + " -> " + code + " " + body.Length + "B");
            if (rawPath.IndexOf("/auth/v2/", StringComparison.OrdinalIgnoreCase) >= 0 && code == 200)
                await TryRecordAuthAsync(body, o);
            return true;
        }
        catch (Exception ex)
        {
            Log("PROXY FAIL " + rawPath + " " + ex.Message);
            if (o.OfficialFallback) return false;
            ctx.Response.StatusCode = 502;
            return true;
        }
    }

    private static byte[] RewriteGetServer(byte[] body, Options o)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            string ip = r.TryGetProperty("p", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;
            int port = r.TryGetProperty("n", out var nEl) && nEl.ValueKind == JsonValueKind.Number ? nEl.GetInt32() : 0;
            int inst = r.TryGetProperty("i", out var iEl) && iEl.ValueKind == JsonValueKind.Number ? iEl.GetInt32() : 0;
            if (string.IsNullOrEmpty(ip) || port <= 0) { Log("CAPTURE getServer shape mismatch: " + Encoding.UTF8.GetString(body)); return body; }
            if (!string.IsNullOrEmpty(o.UdpTargetFile))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(o.UdpTargetFile)));
                File.WriteAllText(o.UdpTargetFile, ip + ":" + port.ToString(CultureInfo.InvariantCulture));
            }
            Log("CAPTURE official lobby " + ip + ":" + port.ToString(CultureInfo.InvariantCulture) + " -> 127.0.0.1:" + o.UdpProxyPort);
            return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object>
            { { "i", inst }, { "n", o.UdpProxyPort }, { "p", "127.0.0.1" }, { "h", 0 } }));
        }
        catch (Exception ex) { Log("CAPTURE getServer parse fail: " + ex.Message); return body; }
    }

    // 官方 auth 不可用时的本机身份：首次生成并持久化到 state\local-token.txt。
    // 两台机各自生成 ⇒ token/id 不撞（都退回 local-dev-token 会让服务端把第二人当同一 id）。
    // 前缀带本机机器名哈希：整目录复制到另一台机时，旧 token 不匹配本机 ⇒ 自动重生成（防复制撞 id）。
    private static readonly object _tokenLock = new object();
    // true = 当前处于本地 auth 兜底模式：账号类路由一律本地答，只让 /auth/v2/* 继续试官方恢复。
    private static volatile bool _localAuth;
    private static string MachineTag()
    {
        byte[] h = SHA256.HashData(Encoding.UTF8.GetBytes(Environment.MachineName ?? ""));
        return Convert.ToHexString(h).Substring(0, 8).ToLowerInvariant();
    }
    private static void EnsureLocalToken(Options o)
    {
        if (o.TokenExplicit || o.LocalTokenReady) return;
        lock (_tokenLock)
        {
            if (o.LocalTokenReady) return;
            string path = Path.Combine(o.StateDir, "local-token.txt");
            string prefix = "local-" + MachineTag() + "-";
            string token = null;
            try { if (File.Exists(path)) token = File.ReadAllText(path).Trim(); }
            catch (Exception ex) { Log("local token read: " + ex.Message); }
            bool valid = !string.IsNullOrEmpty(token) && token.Length <= 64
                && token.StartsWith(prefix, StringComparison.Ordinal)
                && token.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '/', '\\' }) < 0;
            if (!valid)
            {
                token = prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
                try { Directory.CreateDirectory(o.StateDir); File.WriteAllText(path, token); }
                catch (Exception ex) { Log("local token write: " + ex.Message); }
            }
            o.Token = token;
            o.LocalTokenReady = true;
            Log("local token ready id=" + BaProto.PlayerIds.FromToken(token) + " file=" + path);
        }
    }

    // ── StateDir 里 token→值 表的读-改-写 ──────────────────────────────
    // ⛔ 原来两处都是空 catch：`auth-map.json` / `auth-name.json` 读坏（写一半、手改坏）时
    //    表退化成空 Dictionary，紧接着的 WriteAllText 会**把整份历史 token→id / token→昵称覆盖掉**，
    //    而日志一个字都不留。这里把"读"抽成函数：解析失败**先把坏文件留档**再以空表重建，并 Log。
    private static Dictionary<string, int> LoadIntMap(string path, string label)
    {
        var empty = new Dictionary<string, int>();
        if (!File.Exists(path)) return empty;
        try { return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path)) ?? empty; }
        catch (Exception ex) { BackupCorrupt(path, label, ex); return empty; }
    }

    private static Dictionary<string, string> LoadStrMap(string path, string label)
    {
        var empty = new Dictionary<string, string>();
        if (!File.Exists(path)) return empty;
        try { return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? empty; }
        catch (Exception ex) { BackupCorrupt(path, label, ex); return empty; }
    }

    private static bool BackupCorrupt(string path, string label, Exception ex)
    {
        string bak = path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        try { File.Move(path, bak, overwrite: true); Log(label + " 解析失败，坏文件已留档 -> " + bak + " : " + ex.Message); }
        catch (Exception e2) { Log(label + " 解析失败(" + ex.Message + ")，留档也失败: " + e2.Message); }
        return true;
    }

    // 尺子（`--selftest-state-map`）：正控 3 条 + 负控 1 条，全在临时目录里跑，不碰真实 state。
    private static int StateMapSelfTest()
    {
        int fail = 0;
        void Chk(string name, bool ok) { Console.WriteLine((ok ? "  ok   " : "  FAIL ") + name); if (!ok) fail++; }
        string dir = Path.Combine(Path.GetTempPath(), "bagate-statemap-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        string mp = Path.Combine(dir, "auth-map.json");

        // 正控①：正常合并，不丢已有条目
        File.WriteAllText(mp, "{\"tok-a\":111}");
        var m = LoadIntMap(mp, "auth-map.json");
        m["tok-b"] = 222;
        File.WriteAllText(mp, System.Text.Json.JsonSerializer.Serialize(m));
        var back = LoadIntMap(mp, "auth-map.json");
        Chk("正控1 正常合并保留旧条目", back.Count == 2 && back["tok-a"] == 111 && back["tok-b"] == 222);

        // 负控：文件读坏时必须**留档**且不许把坏内容当空表静默覆盖
        File.WriteAllText(mp, "{ 这不是 json");
        var bad = LoadIntMap(mp, "auth-map.json");
        string[] baks = Directory.GetFiles(dir, "auth-map.json.corrupt-*");
        Chk("负控 读坏时留档 .corrupt-* 且返回空表", bad.Count == 0 && baks.Length == 1);
        Chk("负控 坏文件原样留在留档里", baks.Length == 1 && File.ReadAllText(baks[0]).Contains("这不是 json"));

        // 正控②：留档后重建可继续用
        bad["tok-c"] = 333;
        File.WriteAllText(mp, System.Text.Json.JsonSerializer.Serialize(bad));
        Chk("正控2 留档后重建可用", LoadIntMap(mp, "auth-map.json").TryGetValue("tok-c", out int v) && v == 333);

        try { Directory.Delete(dir, true); } catch { }
        Console.WriteLine(fail == 0 ? "  [state-map] PASS" : "  [state-map] FAIL=" + fail);
        return fail == 0 ? 0 : 1;
    }

    // 复用同一个 HttpClient：每次 new 一个会耗尽 TIME_WAIT 端口（原本是方法内 new + 同步等）。
    private static readonly System.Net.Http.HttpClient _pushClient = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(3) };

    private static async Task TryRecordAuthAsync(byte[] body, Options o)
    {        _localAuth = false;   // 官方 auth 200 ⇒ 退出本地兜底模式，账号路由恢复转发
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var r = doc.RootElement;
            // 官方 auth 响应用小写 id（16:47 AUTHBODY 实测）；合成 gate 用 Id，两者兼容
            if (r.TryGetProperty("t", out var t) && (r.TryGetProperty("id", out var id) || r.TryGetProperty("Id", out id)))
            {
                string token = t.GetString(); int pid = id.GetInt32();
                if (string.IsNullOrEmpty(token) || pid <= 0) return;
                Directory.CreateDirectory(o.StateDir);
                string path = Path.Combine(o.StateDir, "auth-map.json");
                var map = LoadIntMap(path, "auth-map.json");
                map[token] = pid;
                File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(map));
                // 官方昵称（cl.name）→ auth-name.json，供聊天/面板显示真实名字（21:5x 用户点名 player<id>）
                string name = null;
                if (r.TryGetProperty("cl", out var cl) && cl.ValueKind == System.Text.Json.JsonValueKind.Object && cl.TryGetProperty("name", out var nm)) name = nm.GetString();
                else if (r.TryGetProperty("name", out var nm2)) name = nm2.GetString();
                if (!string.IsNullOrEmpty(name))
                {
                    string npath = Path.Combine(o.StateDir, "auth-name.json");
                    var nmap = LoadStrMap(npath, "auth-name.json");
                    nmap[token] = name;
                    File.WriteAllText(npath, System.Text.Json.JsonSerializer.Serialize(nmap));
                }
                Log("auth-map token->" + pid + " name=" + name);
                // 跨机：推送给服务器 lobby 的 HttpStatus，使服务器 BaServer 也能查到该 token 的官方 Id/昵称
                try
                {
                    var content = new System.Net.Http.StringContent("{\"token\":\"" + token.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\",\"id\":" + pid + ",\"name\":\"" + (name ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}", Encoding.UTF8, "application/json");
                    await _pushClient.PostAsync("http://" + o.LobbyHost + ":" + o.StatusPort + "/auth-map", content);
                }
                catch (Exception ex) { Log("auth-map push: " + ex.Message); }
            }
        }
        catch (Exception ex) { Log("auth-map parse: " + ex.Message); }
    }

    // 真升级 + 保持打开 + 记帧（WS 开着客户端才继续走 UDP —— 二代真机教训）
    private static async Task HandleWebSocket(HttpContext ctx, string rawPath)
    {
        WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();
        Log("WS upgrade " + rawPath);
        var buf = new byte[8192];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    Log("WS close status=" + ws.CloseStatus + " desc=" + ws.CloseStatusDescription);
                    break;
                }
                string hex = BitConverter.ToString(buf, 0, Math.Min(res.Count, 64)).Replace("-", "").ToLowerInvariant();
                Log("WS frame " + res.Count + "B " + hex);
            }
        }
        catch (Exception ex) { Log("WS error " + ex.GetType().Name + ": " + ex.Message); }
        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
    }
}