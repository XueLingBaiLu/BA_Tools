using System;
using System.Collections.Generic;

namespace BaServer.Room;

// 世界状态（M2 细裁决的 plumbing；公式待 规格-WarGoals裁决.md 接上）。
// 最小权威集（交接-写服务端与规则层 §5）：① 相位 ② 点位归属 ③ 比分 ④ 胜负。
// 本类管 ②③ 的记账；相位在 PhaseMachine；胜负结算待规格。
// 数据来源（A 级，ScenarioCmds 继承）：
//   81:3 CaptureObjectiveZone → ObjectiveZoneCaptureData{Data{ZoneUID,TeamUID},Status(1占/0中立),ClientId,IsBot}
//   81:4 SyncInitialObjectiveZones → ObjectiveZonesInfo（开局无主）
//   122:4 UserEconomyStatisticData → 2×float（点数余额, 净收入/秒）——客户端上报、服务端权威
public sealed class WorldState
{
    // zoneId → 归属（teamUid；-1 = 无主）
    public readonly Dictionary<int, int> ZoneTeam = new();
    // zoneId → 最后占下的 clientId（诊断/结算用）
    public readonly Dictionary<int, int> ZoneClient = new();
    public readonly List<int> ZoneOrder = new();
    // clientId → 经济
    public readonly Dictionary<int, (float points, float income)> Economy = new();
    // clientId → 占点数 / 击杀数（120/82 结算列，待规格接公式）
    public readonly Dictionary<int, int> Captures = new();
    public readonly Dictionary<int, int> Kills = new();
    public readonly Dictionary<int, int> Deaths = new();   // 死亡次数（Tab Count 模式 LossesScore）
    // 毁灭 Cost 账（规格 §4：des[1−死亡队] += 被杀单位 Cost；每相位清零）
    public readonly int[] Des = new int[2];
    // 占点分（code 12 占点分 UI）：按占点数逐秒累加，占着点就涨（⛔ 恒 0/发 vp 都不对，用户点名）
    public readonly float[] ConquestPts = new float[2];
    public readonly Dictionary<int, int> KillCost = new();
    public readonly Dictionary<int, int> LossCost = new();
    // teamUID → TeamSide（81:4 ObjectiveZonesInfo.TeamUIDTeamSide 派发）
    public readonly Dictionary<int, int> TeamUidToSide = new();

    public void RecordDeath(int deadClientId, int deadTeamIndex, int killerClientId, int cost)
    {
        if (deadTeamIndex >= 0 && deadTeamIndex < 2) Des[1 - deadTeamIndex] += cost;
        if (deadClientId > 0)
        {
            Deaths.TryGetValue(deadClientId, out int d);
            Deaths[deadClientId] = d + 1;
            LossCost.TryGetValue(deadClientId, out int lc);
            LossCost[deadClientId] = lc + cost;
        }
        if (killerClientId > 0)
        {
            Kills.TryGetValue(killerClientId, out int k);
            Kills[killerClientId] = k + 1;
            KillCost.TryGetValue(killerClientId, out int kc);
            KillCost[killerClientId] = kc + cost;
        }
    }

    public void ResetDes() { Des[0] = 0; Des[1] = 0; }

    // 每队占点数（经 teamUID 映射）
    public int[] ZoneCounts()
    {
        var c = new int[2];
        foreach (var kv in ZoneTeam)
        {
            if (kv.Value < 0) continue;
            if (TeamUidToSide.TryGetValue(kv.Value, out int side) && side >= 0 && side < 2) c[side]++;
        }
        return c;
    }

    public void RecordInitialZones(IEnumerable<int> zoneIds)
    {
        // ★ 客户端发两条 81:4：先全点位（Airport 9 个），再征服目标点（5 个 [31,32,33,35,36]）。
        //   统治胜利按**征服目标点**判定 ⇒ 以最后一条 81:4 为准（重置），⛔ 累加 9 个会让 4 个非征服点恒无主、全占永不成立。
        ZoneTeam.Clear(); ZoneOrder.Clear(); ZoneClient.Clear();
        foreach (int z in zoneIds)
        {
            ZoneTeam[z] = -1;
            ZoneOrder.Add(z);
        }
    }

    // status: 1=占下, 0=中立化（A 级：LostZone 上报 status=0）
    public void RecordCapture(int zoneId, int teamUid, int clientId, byte status)
    {
        if (!ZoneTeam.ContainsKey(zoneId)) ZoneOrder.Add(zoneId);
        if (status != 0)
        {
            ZoneTeam[zoneId] = teamUid;
            ZoneClient[zoneId] = clientId;
            Captures.TryGetValue(clientId, out int c);
            Captures[clientId] = c + 1;
        }
        else
        {
            ZoneTeam[zoneId] = -1;
            ZoneClient.Remove(zoneId);
        }
    }

    // ★ 资金上限＝联机剧本 setMaxMoney 节点 moneyValue=1500（解密 23 个 *_network 剧本全 1500，研究-资金上限.md）。
    //   官方资金客户端权威（本地 clamp），此为服务端账本防御性 cap（修 120 排行榜/82 结算镜像，防 desync/作弊上报>1500）。
    public const float MaxPointsCap = 1500f;

    public void RecordEconomy(int clientId, float points, float income)
    {
        if (!float.IsNaN(points)) points = Math.Min(points, MaxPointsCap);   // 服务端账本 cap 1500
        // cmd=3 只有 points（income=NaN）⇒ 不覆盖上次的 income
        if (Economy.TryGetValue(clientId, out var cur) && float.IsNaN(income))
            Economy[clientId] = (points, cur.income);
        else
            Economy[clientId] = (points, income);
    }

    public void RecordKill(int clientId)
    {
        Kills.TryGetValue(clientId, out int k);
        Kills[clientId] = k + 1;
    }

    public void Reset()
    {
        ZoneTeam.Clear(); ZoneClient.Clear(); ZoneOrder.Clear();
        Economy.Clear(); Captures.Clear(); Kills.Clear(); Deaths.Clear();
        KillCost.Clear(); LossCost.Clear(); TeamUidToSide.Clear();
        Des[0] = 0; Des[1] = 0;
        ConquestPts[0] = 0; ConquestPts[1] = 0;
    }

    public static bool SelfTest()
    {
        var w = new WorldState();
        w.RecordInitialZones(new[] { 31, 35 });
        w.RecordCapture(35, 1, 100, 1);
        w.RecordCapture(35, 0, 100, 0);   // 中立化
        w.RecordCapture(31, 2, 200, 1);
        w.RecordEconomy(100, 500f, float.NaN);
        w.RecordEconomy(100, 600f, 10f);
        bool basic = w.ZoneTeam[35] == -1 && w.ZoneTeam[31] == 2
            && w.Captures[100] == 1 && w.Captures[200] == 1
            && Math.Abs(w.Economy[100].points - 600f) < 0.01f
            && Math.Abs(w.Economy[100].income - 10f) < 0.01f
            && w.ZoneOrder.Count == 2;
        // ★ 资金 cap 能红判据：上报 2000 ⇒ 服务端账本夹到 1500（改前 2000 红/改后 1500 绿）
        w.RecordEconomy(100, 2000f, 10f);
        bool capOk = Math.Abs(w.Economy[100].points - MaxPointsCap) < 0.01f;
        // ★ 统治胜利判定：两条 81:4（9 全点位→5 征服点），以最后一条为准；占满 5 个同队⇒全占成立
        var d = new WorldState();
        d.RecordInitialZones(new[] { 31, 32, 33, 35, 36, 37, 50, 159, 178 });   // 9 全点位
        d.RecordInitialZones(new[] { 31, 32, 33, 35, 36 });                      // 5 征服点（重置）
        if (d.ZoneOrder.Count != 5) return false;
        foreach (int z in new[] { 31, 32, 33, 35, 36 }) d.RecordCapture(z, 1, 100, 1);
        int first = -2; bool all = true;
        foreach (int z in d.ZoneOrder)
        {
            int o = d.ZoneTeam.TryGetValue(z, out int v) ? v : -1;
            if (o < 0) { all = false; break; }
            if (first == -2) first = o; else if (o != first) { all = false; break; }
        }
        return basic && capOk && all && first == 1;
    }
}