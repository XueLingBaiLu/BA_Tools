using System;
using System.Collections.Generic;
using System.Linq;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Game;
using NetworkCommon.Messages.GameModes;

namespace BaServer.World;

// WarGoals 裁决公式引擎（纯函数，可单测）。
// 全部算式自 规格-WarGoals裁决.md §1/§2/§5（A 级 isil_1216 行号）移植：
//   相位阈值 WG:1542-1589 · 占点分 WG:6741-6818 · 毁灭分 WG:6919-6985
//   累加 WG:7043-7098 · 补偿 WG:7107-7284 · GetWinner WG:3749-3793
// 资产常量（GameModeConfig.asset sha FD5E26FBC1F5A5D9 现盘复核 A）：
//   ConquestPoints=[1,1,1] · DestructionPoints=[1,1,1] · PhaseMultiplier=[1,2,3]
//   VictoryDiff: Draw40[0,0] Minor50[1,9] Major60[10,18] Total70[19,MAX]
// ⚠ K（毁灭阈值乘子）服务身份未验证（规格 §7-1）⇒ 默认 1，env BA_WG_K 可覆，日志标明。
public sealed class WarGoalsConfig
{
    public int[] ConquestGoals = Array.Empty<int>();
    public int[] DestructionGoals = Array.Empty<int>();
    public int SuddenDeathTime = 120;   // 官方 t2 golden left=120.0（2:00）；场景 f3=0 时用此默认
    public int DesComp;
    public int ConComp;
    public bool FlatComp;
    public int TimeLimitSec = 1800;

    public static readonly int[] ConquestPoints = { 1, 1, 1 };
    public static readonly int[] DestructionPoints = { 1, 1, 1 };
    public static readonly int[] PhaseMultiplier = { 1, 2, 3 };
    public static readonly (int level, int min, int max)[] VictoryDiff =
    {
        (40, 0, 0), (50, 1, 9), (60, 10, 18), (70, 19, int.MaxValue),
    };

    public int N => PhaseMultiplier.Length;

    public static WarGoalsConfig FromData(WarGoalsModeData d) => new WarGoalsConfig
    {
        ConquestGoals = d.ConquestGoals ?? Array.Empty<int>(),
        DestructionGoals = d.DestructionGoals ?? Array.Empty<int>(),
        SuddenDeathTime = d.SuddenDeathTime > 0 ? d.SuddenDeathTime : 120,
        DesComp = d.VictoryPointsDestructionCompensation,
        ConComp = d.VictoryPointsConquestCompensation,
        FlatComp = d.VictoryPointsFlatCompensation,
        TimeLimitSec = d.TimeLimitSec > 0 ? d.TimeLimitSec : 1800,
    };
}

public readonly struct PhaseResult
{
    public readonly int GainAlpha, GainBravo;       // (con+des)×m
    public readonly float CompAlpha, CompBravo;     // 补偿（随 81:11 Item3/4 下发）
    public PhaseResult(int ga, int gb, float ca, float cb) { GainAlpha = ga; GainBravo = gb; CompAlpha = ca; CompBravo = cb; }
}

public static class WarGoalsRules
{
    // _phasesTime int[N+1]：[i]=total−(i+1)×(total/N)，末相位 0，[N]=int.MinValue 哨兵
    public static int[] PhaseThresholds(int totalSec, int n)
    {
        var t = new int[n + 1];
        int baseStep = totalSec / n;   // idiv 均分（WG:1542-1546）
        for (int i = 0; i < n; i++) t[i] = totalSec - (i + 1) * baseStep;
        t[n - 1] = 0;
        t[n] = int.MinValue;
        return t;
    }

    // conPts[team]=运行时占点分（场景 goal1/2/3=200/400/600 阈值，非百分比）; des[team] 毁灭 Cost 账
    public static PhaseResult CalculateEndPhase(int phase, int[] conPts, int[] des, WarGoalsConfig cfg, int k)
    {
        int m = WarGoalsConfig.PhaseMultiplier[Math.Min(phase, WarGoalsConfig.PhaseMultiplier.Length - 1)];
        var con = new int[2];
        var desEarned = new int[2];
        for (int t = 0; t < 2; t++)
        {
            // 占点贡献：运行时占点分超阈值档（场景节点 goal1/2/3 实读 200/400/600）
            if (cfg.ConquestGoals.Length > 0)
            {
                for (int p = cfg.ConquestGoals.Length - 1; p >= 0; p--)
                    if (conPts[t] > cfg.ConquestGoals[p])
                        con[t] += p < WarGoalsConfig.ConquestPoints.Length ? WarGoalsConfig.ConquestPoints[p] : 0;
            }
            // 毁灭分：净毁灭 ≥ 阈值×K（imul+sub+cmp+jg，WG:6938-6952）
            if (cfg.DestructionGoals.Length > 0)
            {
                int net = des[t] - des[1 - t];
                for (int p = cfg.DestructionGoals.Length - 1; p >= 0; p--)
                    if (net >= cfg.DestructionGoals[p] * k)
                        desEarned[t] += p < WarGoalsConfig.DestructionPoints.Length ? WarGoalsConfig.DestructionPoints[p] : 0;
            }
        }
        int ga = (con[0] + desEarned[0]) * m;
        int gb = (con[1] + desEarned[1]) * m;
        float ba = cfg.ConComp * con[0] + cfg.DesComp * desEarned[0];
        float bb = cfg.ConComp * con[1] + cfg.DesComp * desEarned[1];
        float ca = cfg.FlatComp ? ba : ba * m;
        float cb = cfg.FlatComp ? bb : bb * m;
        return new PhaseResult(ga, gb, ca, cb);
    }

    // GetWinner(timeEnd=true)：vp 降序取首；平 → Neutral(101)；diff 双闭区间查表
    public static (TeamSide winner, int diff, VictoryLevelType level) GetWinner(int vpAlpha, int vpBravo)
    {
        TeamSide winner; int diff;
        if (vpAlpha == vpBravo) { winner = TeamSide.Neutral; diff = 0; }
        else if (vpAlpha > vpBravo) { winner = TeamSide.Alpha; diff = vpAlpha - vpBravo; }
        else { winner = TeamSide.Bravo; diff = vpBravo - vpAlpha; }
        var level = (VictoryLevelType)40;   // Draw 兜底
        foreach (var (lv, min, max) in WarGoalsConfig.VictoryDiff)
            if (diff >= min && diff <= max) { level = (VictoryLevelType)lv; break; }
        return (winner, diff, level);
    }

    // 81:11 内层 = 16B 定宽（int32 vpA · int32 vpB · float compA · float compB，全 LE）。
    // ⛔ 不用 BitGalaxy.WriteValue(int)（那是 varint，与客户端定宽 ReadInt 错位；规格 §6/RoomSync A 级双证）。
    public static byte[] PhaseEnd11Bytes(int vpAlpha, int vpBravo, float compAlpha, float compBravo)
    {
        byte[] b = new byte[16];
        BitConverter.GetBytes(vpAlpha).CopyTo(b, 0);
        BitConverter.GetBytes(vpBravo).CopyTo(b, 4);
        BitConverter.GetBytes(compAlpha).CopyTo(b, 8);
        BitConverter.GetBytes(compBravo).CopyTo(b, 12);
        return b;
    }

    public static bool SelfTest()
    {
        // 阈值表（1800s / 3 相位）
        var t = PhaseThresholds(1800, 3);
        if (t[0] != 1200 || t[1] != 600 || t[2] != 0 || t[3] != int.MinValue) return false;

        // 手算 golden：conPts A=50；goals[25,50,75] 严格大于 ⇒ 只中 25 ⇒ conA=1
        // des A=10/B=0, goals[5,10,15] K=1 ⇒ 中 5,10 ⇒ desEarnedA=2；phase0 m=1 ⇒ gainA=3
        // ConComp=1 DesComp=1 Flat=true ⇒ compA=1×1+1×2=3
        var cfg = new WarGoalsConfig
        {
            ConquestGoals = new[] { 25, 50, 75 },
            DestructionGoals = new[] { 5, 10, 15 },
            ConComp = 1, DesComp = 1, FlatComp = true,
        };
        var r = CalculateEndPhase(0, new[] { 50, 0 }, new[] { 10, 0 }, cfg, 1);
        if (r.GainAlpha != 3 || r.GainBravo != 0 || Math.Abs(r.CompAlpha - 3f) > 0.001f || r.CompBravo != 0f) return false;

        // phase2 m=3：同输入 gainA=9, Flat=false ⇒ compA=3×3=9
        cfg.FlatComp = false;
        var r2 = CalculateEndPhase(2, new[] { 50, 0 }, new[] { 10, 0 }, cfg, 1);
        if (r2.GainAlpha != 9 || Math.Abs(r2.CompAlpha - 9f) > 0.001f) return false;

        // 胜负查表
        if (GetWinner(6, 0).level != (VictoryLevelType)50) return false;   // diff 6 → Minor
        if (GetWinner(5, 5).winner != TeamSide.Neutral || GetWinner(5, 5).level != (VictoryLevelType)40) return false;
        if (GetWinner(30, 11).level != (VictoryLevelType)70) return false;  // diff 19 → Total
        if (GetWinner(18, 8).level != (VictoryLevelType)60) return false;   // diff 10 → Major

        // 81:11 定宽字节
        byte[] b = PhaseEnd11Bytes(6, 0, 3f, 0f);
        if (b.Length != 16 || BitConverter.ToInt32(b, 0) != 6 || BitConverter.ToSingle(b, 8) != 3f) return false;
        return true;
    }
}