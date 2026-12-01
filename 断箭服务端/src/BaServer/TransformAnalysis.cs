using System;
using System.Collections.Generic;
using System.IO;
using GalaxyCoreCommon;
using GalaxyCoreCommon.NetEntities;

namespace BaServer;

// 临时研究工具：解析官方抓包 214 transform 帧，查单位 ParentNetId/位置（粘住根因实证）。
public static class TransformAnalysis
{
    public static int Run(string path)
    {
        var bytes = File.ReadAllBytes(path);
        int off = 0;
        var parentCnt = new Dictionary<int, int>();   // ParentNetId -> count
        var entitySeen = new HashSet<int>();
        int frames = 0, entities = 0, withParent = 0;
        var samples = new List<string>();
        while (off + 14 <= bytes.Length)
        {
            double ts = BitConverter.ToDouble(bytes, off);
            ushort ln = BitConverter.ToUInt16(bytes, off + 8);
            uint dir = BitConverter.ToUInt32(bytes, off + 10);
            off += 14;
            if (off + ln > bytes.Length) break;
            var payload = new byte[ln];
            Array.Copy(bytes, off, payload, 0, ln);
            off += ln;
            // Lidgren 消息拆分
            int i = 0;
            while (i + 5 <= payload.Length)
            {
                byte t = payload[i];
                bool frag = (payload[i + 1] & 1) == 1;
                int bits = payload[i + 3] | (payload[i + 4] << 8);
                int nb = (bits + 7) / 8;
                i += 5;
                if (i + nb > payload.Length) break;
                var data = new byte[nb];
                Array.Copy(payload, i, data, 0, nb);
                i += nb;
                if (frag || t < 2 || t > 98) continue;
                // galaxy 帧（214 transform 格式=[214][len:short][Frame]，无 external 字节；其余=[ic][ec][len:u16][payload]）
                int j = 0;
                while (j + 3 <= data.Length)
                {
                    byte ic = data[j];
                    int flen; byte[] fp;
                    if (ic == 214)
                    {
                        flen = data[j + 1] | (data[j + 2] << 8);
                        if (j + 3 + flen > data.Length) break;
                        fp = new byte[flen];
                        Array.Copy(data, j + 3, fp, 0, flen);
                        j += 3 + flen;
                    }
                    else
                    {
                        if (j + 4 > data.Length) break;
                        flen = data[j + 2] | (data[j + 3] << 8);
                        if (j + 4 + flen > data.Length) break;
                        fp = new byte[flen];
                        Array.Copy(data, j + 4, fp, 0, flen);
                        j += 4 + flen;
                    }
                    if (ic != 214) continue;
                    frames++;
                    try
                    {
                        var frame = Frame.Deserialize(fp);
                        foreach (var e in frame.Entities)
                        {
                            entities++;
                            entitySeen.Add(e.NetId);
                            if (e.ParentChanged || e.ParentNetId != 0)
                            {
                                withParent++;
                                parentCnt.TryGetValue(e.ParentNetId, out int c);
                                parentCnt[e.ParentNetId] = c + 1;
                                if (samples.Count < 12)
                                    samples.Add($"dir={dir} netId={e.NetId} parent={e.ParentNetId} parentChanged={e.ParentChanged} snapshot={e.IsSnapshot} pos=({e.PositionX:F1},{e.PositionY:F1},{e.PositionZ:F1})");
                            }
                        }
                    }
                    catch { }
                }
            }
        }
        Console.WriteLine($"214 frames={frames} entities={entities} distinctNetId={entitySeen.Count} withParent={withParent}");
        Console.WriteLine("ParentNetId 分布:");
        foreach (var kv in parentCnt)
            Console.WriteLine($"  parent={kv.Key} count={kv.Value}");
        Console.WriteLine("样本:");
        foreach (var s in samples) Console.WriteLine("  " + s);
        return 0;
    }
}