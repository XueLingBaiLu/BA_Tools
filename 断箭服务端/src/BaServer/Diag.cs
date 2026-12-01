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
        _w = new StreamWriter(path, append: true) { AutoFlush = true };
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
            Console.WriteLine(line);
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