using System;
using System.IO;

namespace BaServer;

// 诊断日志：控制台＋文件（logs/<role>-<stamp>.log）。所有 Tx/Rx 带 hex，供抓包对拍。
public static class Diag
{
    private static StreamWriter _w;
    private static readonly object _lock = new();
    public static string Dir = "";

    public static void Open(string role)
    {
        Dir = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(Dir);
        string path = Path.Combine(Dir, role + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
        // ⚠ 2026-12-03 实测（真机那一局服务端日志全是 0 字节，白丢一局证据）：
        //   `StreamWriter.AutoFlush=true` **只把编码缓冲推给 FileStream**，FileStream 自己还有 4KB 缓冲
        //   ⇒ 起服务到出第一波日志这段时间，磁盘上的文件一直是 0 字节。
        //   这里把 FileStream 的 bufferSize 设成 1（每次写直通磁盘），真机排障时日志必须**即时可见**。
        var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, bufferSize: 1);
        _w = new StreamWriter(fs) { AutoFlush = true };
        Info("log file: " + path);
    }

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Err(string msg) => Write("ERR ", msg);
    public static void Tx(string msg) => Write("TX  ", msg);
    public static void Rx(string msg) => Write("RX  ", msg);

    private static void Write(string level, string msg)
    {
        string line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + level + " " + msg;
        lock (_lock)
        {
            // ⚠ Console 在某些启动方式下（隐藏窗口 / 无控制台 / 管道已断）会抛 IOException。
            //   原来它**在 try 外面** ⇒ 一抛就把下面那行文件日志一起带走，真机现场全黑。必须各自兜住。
            try { Console.WriteLine(line); } catch { }
            try { _w?.WriteLine(line); } catch { }
        }
    }

    public static string Hex(byte[] data, int max = 64)
    {
        if (data == null) return "(null)";
        int n = Math.Min(data.Length, max);
        var sb = new System.Text.StringBuilder(n * 2);
        for (int i = 0; i < n; i++) sb.Append(data[i].ToString("x2"));
        if (data.Length > n) sb.Append("…(" + data.Length + "B)");
        return sb.ToString();
    }
}