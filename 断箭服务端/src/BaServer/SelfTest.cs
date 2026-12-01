using System;
using System.IO;
using GalaxyCoreCommon;
using GalaxyCoreCommon.InternalMessages;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Clients;
using NetworkCommon.Messages.Game;
using NetworkCommon.Messages.Lobby;
using NetworkCommon.Messages.Units;
using BaProto;
using BaProto.Generated;

namespace BaServer;

// 机械尺子（--role=selftest）。每条能红才算尺子。
public static class SelfTest
{
    private static string Workspace()
    {
        // bin/Debug/net10.0 → 上 5 级 = 断箭服务端 → 上 1 级 = 工作区根
        string ov = Environment.GetEnvironmentVariable("BA_WORKSPACE");
        if (!string.IsNullOrEmpty(ov)) return Path.GetFullPath(ov);
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
    }

    public static int Run()
    {
        int fail = 0;
        void Check(string name, bool ok)
        {
            Console.WriteLine((ok ? "  ok   " : "  FAIL ") + name);
            if (!ok) fail++;
        }

        Check("PlayerIds.FNV1a", PlayerIds.SelfTest());
        Check("WorldState记账(占点/中立化/经济)", Room.WorldState.SelfTest());
        Check("WarGoals公式(阈值/相位分/补偿/胜负查表/81:11定宽)", World.WarGoalsRules.SelfTest());
        Check("经验公式(Lua移植/保底100/倍率70×1.5 Skirmish×0.5)", World.ExpCalculator.SelfTest());

        // AI 敌军行：RoomModel.Build 带 bot ⇒ Teams[Bravo].Clients 含 meta bot 槽 id（真机 AI OwnerId=5），IsBot=true
        var bots = new System.Collections.Generic.List<BaProto.Wire.MatchBot>
        {
            new BaProto.Wire.MatchBot { Team = (int)TeamSide.Bravo, Slot = 0, BotId = 1001, Preset = 0, NameIdx = 0, Country = 0 },
        };
        var rsAI = Room.RoomModel.Build(777, new System.Collections.Generic.List<BaClient>(), 1, 1, RoomStatus.WaitClients, null, null, LobbyType.Skirmish, bots);
        bool aiRow = rsAI.Teams.TryGetValue(TeamSide.Bravo, out var bt) && bt.Clients.ContainsKey(5) && bt.Clients[5].IsBot;
        Check("AI敌军行: Teams[Bravo].Clients[5].IsBot (meta bot槽id, 真机Tab根因)", aiRow);

        // 81/122 编解码往返
        byte[] cap = Room.ScenarioCodec.BuildCapture(35, 1, 100, 1, false);
        var cw = Room.ScenarioCodec.DecodeWrapper(cap);
        var cd = cw != null ? Room.ScenarioCodec.ParseCapture(cw.Value.payload) : null;
        Check("81:3 codec roundtrip", cw != null && cw.Value.code == 3 && cd != null && cd.Data.ZoneUID == 35 && cd.Data.TeamUID == 1 && cd.Status == 1 && cd.ClientId == 100);
        byte[] eco = Room.ScenarioCodec.BuildEconomy(500f, 10f);
        var ew = Room.ScenarioCodec.DecodeWrapper(eco);
        var ed = ew != null ? Room.ScenarioCodec.ParseEconomy(ew.Value.payload) : null;
        Check("122:4 codec roundtrip", ew != null && ew.Value.code == 4 && ed != null && Math.Abs(ed.Value.points - 500f) < 0.01f && Math.Abs(ed.Value.income - 10f) < 0.01f);

        // 150 golden（二代真机验证前缀：09 "127.0.0.1" 5b76=30299 LE）
        byte[] b150 = Host.RoomCreationBytes("127.0.0.1", 30299, 0, 1);
        Check("150 golden prefix", Diag.Hex(b150, 16).StartsWith("093132372e302e302e315b76", StringComparison.OrdinalIgnoreCase));

        // RoomState 往返
        var rs = new RoomState
        {
            Seed = 12345,
            HostId = 777,
            FightId = 9758692,
            Status = RoomStatus.WaitClients,
            GameMode = GameModeType.WarGoals,
            LobbyType = LobbyType.Skirmish,
            Map = new Map { Id = 5, Name = "Airport", SceneName = "Airport", Weight = 1f },
        };
        var rs2 = BaseMessage.Deserialize<RoomState>(rs.Serialize());
        Check("RoomState roundtrip", rs2.Seed == 12345 && rs2.HostId == 777 && rs2.FightId == 9758692
            && rs2.Status == RoomStatus.WaitClients && rs2.Map != null && rs2.Map.Name == "Airport");

        // ClientShortDeck 往返
        var sd = new NetworkCommon.Messages.Clients.ClientShortDeck { ClientId = 42, Country = Country.USA, Spec1Id = 3, Spec2Id = 5, Hash = 99 };
        var sd2 = BaseMessage.Deserialize<NetworkCommon.Messages.Clients.ClientShortDeck>(sd.Serialize());
        Check("ClientShortDeck roundtrip", sd2.ClientId == 42 && sd2.Country == Country.USA && sd2.Spec1Id == 3 && sd2.Spec2Id == 5 && sd2.Hash == 99);

        // 官方样本解码（独立第二来源：归档抓包单消息 bin）
        string udp = Path.Combine(Workspace(), "归档", "自建服务端-20261126", "_work_db", "udp");
        try
        {
            var o27 = BaseMessage.Deserialize<LobbyOptions>(File.ReadAllBytes(Path.Combine(udp, "s2c-msg", "s2c-ic0-ec27.bin")));
            Check("official 27: Skirmish/1000/300/diff2/ff5",
                o27.LobbyType == LobbyType.Skirmish && Math.Abs(o27.StartingPoints - 1000f) < 0.01f
                && Math.Abs(o27.StartingIncome - 300f) < 0.01f && o27.Difficulty == 2 && o27.FightFormat == 5);
            var sm = BaseMessage.Deserialize<ScenarioMeta>(File.ReadAllBytes(Path.Combine(udp, "s2c-msg", "s2c-ic0-ec28.bin")));
            Check("official 28: Airport_Skirmish + hash",
                sm.Name == "Airport_Skirmish" && sm.Hash == "cb0e567a9c4114365f86a5f465031aab"
                && sm.Map != null && sm.Map.Name == "Airport");
            var ls = BaseMessage.Deserialize<LobbyState>(File.ReadAllBytes(Path.Combine(udp, "official-202-custom.bin")));
            Check("official lobby 202: host=285458 + 4 teams + Options",
                ls.HostId == 285458 && ls.Teams != null && ls.Teams.Count == 4
                && ls.Options != null && ls.Options.LobbyType == LobbyType.Skirmish);

            // ── parity 闸：我们的构建器 vs 官方字节（唯一行为标尺）──
            // 官方 202 内嵌 Options = 建房初始态（AllowedCountries=Random×2，无 public options）
            //   = 我们 LobbyModel.Build 的 Skirmish 默认值 ⇒ 序列化必须逐字节相等。
            var ourLobby = Lobby.LobbyModel.Build(285458, "host", "local lobby", LobbyType.Skirmish);
            byte[] ourOpt = ourLobby.State.Options.Serialize();
            byte[] offOpt = ls.Options.Serialize();
            Check("parity: our Skirmish Options == official 202 embedded Options (bytes)", BytesEqual(ourOpt, offOpt));
            // 负控：改一个字段必须红（尺子能红才算尺子）
            ourLobby.State.Options.Difficulty = 3;
            Check("parity negative control: Difficulty=3 must differ", !BytesEqual(ourLobby.State.Options.Serialize(), offOpt));

            // 官方 28 ScenarioMeta vs 我们 RoomModel.AirportSkirmishMeta()
            var ourMeta = Room.RoomModel.AirportSkirmishMeta();
            Check("parity: our AirportSkirmishMeta == official 28 (bytes)", BytesEqual(ourMeta.Serialize(), sm.Serialize()));
            ourMeta.Hash = "tampered";
            Check("parity negative control: tampered hash must differ", !BytesEqual(ourMeta.Serialize(), sm.Serialize()));
        }
        catch (Exception ex) { Check("official bins decode: " + ex.Message, false); }

        // ── 官方整局抓包 golden parity（tools/parity_official.py 提取，run-20261119-*）──
        string golden = Path.Combine(Workspace(), "断箭服务端", "tools", "golden");
        try
        {
            // 投降局 82（011033）：契约往返逐字节 + 字段值（规格 §5.2 ② 样本）
            byte[] off82 = File.ReadAllBytes(Path.Combine(golden, "official-82.bin"));
            var fs82 = BaseMessage.Deserialize<FightStatistic>(off82);
            Check("official 82(surrender): Bravo/70/Surrender/290s",
                fs82.WinnerTeam == TeamSide.Bravo && fs82.VictoryLevel == (VictoryLevelType)70
                && fs82.EndMatchReason == EndMatchReason.Surrender && fs82.TotalPlayTimeInSec == 290);
            Check("parity: FightStatistic contract roundtrip == official 82 bytes", BytesEqual(fs82.Serialize(), off82));

            // 突然死亡局 82（014549）：f2 省略=Alpha 默认
            byte[] off82s = File.ReadAllBytes(Path.Combine(golden, "official-82-sudden.bin"));
            var fs82s = BaseMessage.Deserialize<FightStatistic>(off82s);
            Check("official 82(sudden): Alpha(default)/70/SuddenDeath/548s",
                fs82s.WinnerTeam == TeamSide.Alpha && fs82s.VictoryLevel == (VictoryLevelType)70
                && fs82s.EndMatchReason == EndMatchReason.SuddenDeath && fs82s.TotalPlayTimeInSec == 548);
            Check("parity: sudden 82 roundtrip bytes", BytesEqual(fs82s.Serialize(), off82s));

            // 计时器帧重建逐字节（t1 对局时钟 / t2 突然死亡）
            foreach (var tid in new byte[] { 1, 2 })
            {
                string gp = Path.Combine(golden, "official-81-20-t" + tid + ".bin");
                if (!File.Exists(gp)) { Check("golden t" + tid + " present", false); continue; }
                byte[] offT = File.ReadAllBytes(gp);
                var w = Room.ScenarioCodec.DecodeWrapper(offT);
                bool ok = w != null && w.Value.code == 20 && w.Value.payload != null && w.Value.payload.Length == 10;
                if (ok)
                {
                    byte[] inner = w.Value.payload;
                    byte[] rebuilt = Room.ScenarioCodec.BuildTimer(inner[0], BitConverter.ToSingle(inner, 1), inner[5] != 0);
                    ok = BytesEqual(rebuilt, offT);
                }
                Check("parity: 81:20 timerId=" + tid + " rebuild == official bytes", ok);
            }
        }
        catch (Exception ex) { Check("golden parity: " + ex.Message, false); }

        // ── 官方 80→210 改写口径核对（vendor 真 serializer 解析，⛔ 不手搓位级）──
        try
        {
            string g210 = Path.Combine(golden, "official-210-unit-full.bin");
            string g80 = Path.Combine(golden, "official-80-sample0.bin");
            if (File.Exists(g210) && File.Exists(g80))
            {
                bool ok210 = GalaxyMessage.TryDeserialize<MessNetEntityInstantiate>(File.ReadAllBytes(g210), out var inst210);
                Check("official 210 deserialize (vendor serializer)", ok210 && inst210 != null && inst210.Name == "Unit");
                if (ok210 && inst210 != null)
                {
                    var u210 = BaseMessage.Deserialize<UnitInitData>(inst210.Data);
                    var u80 = BaseMessage.Deserialize<UnitInitData>(File.ReadAllBytes(g80));
                    Diag.Info("official 210.Data: UnitId=" + u210.UnitId + " UID=" + u210.UID + " FirstOwner=" + u210.FirstOwnerId
                        + " Owner=" + inst210.OwnerClientId + " NetID=" + inst210.NetID);
                    Diag.Info("official 80 sample: UnitId=" + u80.UnitId + " UID=" + u80.UID + " FirstOwner=" + u80.FirstOwnerId + " reqId=" + u80.ClientRequestId);
                    if (u80.UnitId == u210.UnitId)
                    {
                        // 我们的改写口径（AcceptSpawn）：UID/FirstOwnerId 重写，其余保留
                        u80.UID = u210.UID;
                        u80.FirstOwnerId = u210.FirstOwnerId;
                        Check("parity: our 80-rewrite == official 210.Data bytes", BytesEqual(u80.Serialize(), inst210.Data));
                    }
                    else
                    {
                        Diag.Info("80/210 样本非同一单位（UnitId 不同）——逐字段口径见上方日志，不做字节断言");
                    }
                }
            }
        }
        catch (Exception ex) { Check("80->210 parity: " + ex.Message, false); }

        Console.WriteLine(fail == 0 ? "[selftest] PASS" : "[selftest] FAIL=" + fail);
        return fail;
    }

    private static bool BytesEqual(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }
}