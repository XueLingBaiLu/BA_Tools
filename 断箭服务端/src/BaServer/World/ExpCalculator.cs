using System;
using System.Collections.Generic;

namespace BaServer.World;

// 局末经验计算（移植官方 Lua 公式 ClientExperience/calculate_x，A 级：
//   参考件\Broken Arrow Assets v1.2.2.1\ExportedProject\Assets\MonoBehaviour\UserProgressConfig.asset
//   _experienceFormulaBody 全文逐行移植）。
// 结算 ClientStatistic：99 RawExp＝公式原值；98 RawExpWithMultipliers＝RawExp×胜利倍率×大厅倍率；100 TotalExp。
// ⛔ 原先 98/99/100 恒 0 ⇒ 结算「经验值提示字样」错（2026-11-27 用户点名）。
public static class ExpCalculator
{
    // XpMultipliersByVictoryType（GameModeConfig 资产，规格 §2.5 A 级）
    private static readonly Dictionary<int, float> ByVictory = new()
    {
        { 1, 0.25f }, { 10, 0.5f }, { 20, 0.75f }, { 30, 0.9f },
        { 40, 1.0f }, { 50, 1.1f }, { 60, 1.25f }, { 70, 1.5f },
    };
    // XpMultipliersByLobbyType（Rating=0 ×2.0 / Custom=1 ×1.0 / Skirmish=3 ×0.5）
    private static readonly Dictionary<int, float> ByLobby = new()
    {
        { 0, 2.0f }, { 1, 1.0f }, { 3, 0.5f },
    };

    public sealed class Model
    {
        public float UnitsKilledScore;          // 击杀代价和（KillCost）
        public float UnitsLostScore;            // 损失代价和（LossCost）
        public int ZonesCapturedCount;          // 占点数
        public int ZonesCount;                  // 总点数
        public float SupplyConsumedByAllies;    // 未跟踪 ⇒ 0
        public float SupplyConsumedFromAllies;  // 未跟踪 ⇒ 0
        public float TeamKillsScore;            // 友伤击杀 ⇒ 0
        public float MyTeamRating = 1500f;
        public float EnemyTeamRating = 1500f;
    }

    // 公式原值（Lua calculate_x 逐行）
    public static int RawExp(Model m)
    {
        const float MIN = 100f, MAX = 10000f;
        float kills = 0f;
        if (m.UnitsKilledScore > 0f)
        {
            float score = MathF.Log(0.0002f * m.UnitsKilledScore + 1f) + 0.1f;
            float eff = MathF.Log(0.0002f * (m.UnitsKilledScore * m.UnitsKilledScore / MathF.Max(20f, m.UnitsLostScore)) + 1f) + 0.1f;
            kills = 500f * (score + eff);
        }
        float supply = 0f;
        if (m.SupplyConsumedByAllies > m.SupplyConsumedFromAllies)
        {
            float ratio = (m.SupplyConsumedByAllies - m.SupplyConsumedFromAllies) / 25000f;
            supply = MathF.Min(1000f, ratio * 1000f);
        }
        float zones = MathF.Min(100f * m.ZonesCapturedCount, 100f * m.ZonesCount);
        float penalty = m.TeamKillsScore * 0.5f;
        float total = MathF.Max(MIN, kills + supply + zones - penalty);
        float ratingRatio = m.EnemyTeamRating / MathF.Max(1f, m.MyTeamRating);
        float ratingMod = MathF.Min(2f, MathF.Max(0.5f, ratingRatio));
        total *= ratingMod;
        total = MathF.Max(MIN, MathF.Min(MAX, total));
        return (int)MathF.Round(total);
    }

    public static float VictoryMult(int level) => ByVictory.TryGetValue(level, out float v) ? v : 1f;
    public static float LobbyMult(int lobbyType) => ByLobby.TryGetValue(lobbyType, out float v) ? v : 1f;

    // 98 RawExpWithMultipliers = RawExp × 胜利倍率 × 大厅倍率
    public static int WithMultipliers(int raw, int level, int lobbyType)
        => (int)MathF.Round(raw * VictoryMult(level) * LobbyMult(lobbyType));

    public static bool SelfTest()
    {
        // 手算 golden：UnitsKilledScore=5000, UnitsLostScore=4000, ZonesCaptured=2, ZonesCount=10
        //   score=log(0.0002*5000+1)+0.1=log(2)+0.1≈0.7931; eff=log(0.0002*(25e6/4000)+1)+0.1=log(2.25)+0.1≈0.9102
        //   kills=500*(0.7931+0.9102)=851.7; zones=min(200,1000)=200; total=1051.7; rating=1 ⇒ raw≈1052
        var m = new Model { UnitsKilledScore = 5000, UnitsLostScore = 4000, ZonesCapturedCount = 2, ZonesCount = 10 };
        int raw = RawExp(m);
        if (raw < 1000 || raw > 1100) return false;
        // 全 0 模型 ⇒ 保底 100
        if (RawExp(new Model()) != 100) return false;
        // 倍率：TotalVictory70 ×1.5，Skirmish3 ×0.5 ⇒ 1052*1.5*0.5≈789
        int wm = WithMultipliers(1052, 70, 3);
        if (wm < 780 || wm > 800) return false;
        return Math.Abs(VictoryMult(70) - 1.5f) < 0.001f && Math.Abs(LobbyMult(3) - 0.5f) < 0.001f;
    }
}