using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Clients;
using NetworkCommon.Messages.Game;
using NetworkCommon.Messages.Lobby;

namespace BaServer.Room;

// RoomState 构建（Skirmish/Airport 默认值 = 官方抓包实读：
//   s2c-ic0-ec28.bin: ScenarioMeta{Name=Airport_Skirmish, Hash=cb0e567a…, Id=-1865677432, Map={5,Airport,Airport,1.0}}
//   Slots: Alpha bot [2,3,10,11,12] · Bravo bot [5,6,13,14,15]（ec28 解码）
//   GameMode=WarGoals(2)（用户玩的模式；TimerType/WarGoalsMode ISIL 佐证）
public static class RoomModel
{
    public static Map AirportMap() => new Map { Id = 5, Name = "Airport", SceneName = "Airport", Weight = 1f };

    public static ScenarioMeta AirportSkirmishMeta()
    {
        var slots = new Dictionary<TeamSide, List<ScenarioMetaSlot>>
        {
            { TeamSide.Alpha, new List<ScenarioMetaSlot>() },
            { TeamSide.Bravo, new List<ScenarioMetaSlot>() },
        };
        foreach (int id in new[] { 2, 3, 10, 11, 12 }) slots[TeamSide.Alpha].Add(new ScenarioMetaSlot { IsBot = true, BotId = id });
        foreach (int id in new[] { 5, 6, 13, 14, 15 }) slots[TeamSide.Bravo].Add(new ScenarioMetaSlot { IsBot = true, BotId = id });
        return new ScenarioMeta
        {
            Id = -1865677432,
            Hash = "cb0e567a9c4114365f86a5f465031aab",
            Name = "Airport_Skirmish",
            Map = AirportMap(),
            Slots = slots,
        };
    }

    public static RoomState Build(int hostId, IReadOnlyList<BaClient> roster, int seed, long fightId, RoomStatus status,
        ScenarioMeta meta = null, Map map = null, LobbyType lt = LobbyType.Skirmish, List<BaProto.Wire.MatchBot> bots = null)
    {
        var teams = new Dictionary<TeamSide, RoomTeamData>();
        foreach (var (side, n) in new[] { (TeamSide.Alpha, 5), (TeamSide.Bravo, 5), (TeamSide.Spectators, 8), (TeamSide.NotDefined, 8) })
        {
            var clients = new ConcurrentDictionary<int, ClientInfo>();
            var slots = new LobbySlot[n];
            for (int i = 0; i < n; i++) slots[i] = new LobbySlot { Status = LobbySlotStatus.Free };
            teams[side] = new RoomTeamData { TeamSide = side, Clients = clients, Slots = slots, Country = Country.Random };
        }
        foreach (var c in roster)
        {
            if (!teams.TryGetValue(c.Team, out var t)) continue;
            t.Clients[c.Id] = new ClientInfo
            {
                Id = c.Id,
                Name = c.Name ?? ("" + c.Id),
                TeamSide = c.Team,
                Status = ClientLobbyStatus.Ready,
                SlotIdx = (byte)c.Slot,
                SpectatorMode = c.SpectatorMode,   // ★ 随 match.bin 交接（旧恒 NotDefined 会丢观战标记，客户端进战斗判错身份）
                AccessLevel = AccessLevel.Player,
                Country = Country.Random,
                ShortDeck = c.ShortDeck ?? new ClientShortDeck { ClientId = c.Id, Country = Country.Random },
                Online = true,
            };
            if (c.Slot >= 0 && c.Slot < t.Slots.Length)
            {
                t.Slots[c.Slot] = new LobbySlot
                {
                    ClientId = c.Id,
                    Status = LobbySlotStatus.Occupied,
                    Country = Country.Random,
                    ClientShortDeck = c.ShortDeck ?? new ClientShortDeck { ClientId = c.Id, Country = Country.Random },
                };
            }
        }
        // AI 玩家（来自 lobby 交接）：id 用**场景 meta 的 bot 槽 BotId**（客户端spawn AI 单位用的 OwnerId 就是它，
        //   真机实证 AI OwnerId=5=meta Bravo 首 bot 槽；⛔ 用大厅 BotId=1001 会与单位归属/Tab 对不上）。
        //   必须加进 Teams[].Clients，否则 Tab 敌军侧没有 AI 玩家（2026-11-27 用户点名）。
        var effMeta = meta ?? AirportSkirmishMeta();
        if (bots != null)
        {
            var botIdx = new Dictionary<TeamSide, int>();
            foreach (var b in bots)
            {
                var side = (TeamSide)b.Team;
                if (!teams.TryGetValue(side, out var t) || b.Slot < 0 || b.Slot >= t.Slots.Length) continue;
                int idx = botIdx.TryGetValue(side, out var i0) ? i0 : 0;
                botIdx[side] = idx + 1;
                int aiId = b.BotId;   // 兜底
                // ★ 客户端 spawn AI 的 OwnerId = meta.Slots[side][slot].BotId（按槽位，非第几个bot）；
                //   17:59 真机 owner=3/6 而旧按 idx 给 2/5 ⇒ Tab/82 对不上。改按 b.Slot 取。
                if (effMeta.Slots != null && effMeta.Slots.TryGetValue(side, out var ms) && b.Slot < ms.Count)
                    aiId = ms[b.Slot].BotId;
                t.Slots[b.Slot] = new LobbySlot
                {
                    Status = LobbySlotStatus.OccupiedByBot,
                    IsBot = true,
                    BotId = aiId,
                    BotPresetId = b.Preset,
                    BotNameIdx = b.NameIdx,
                    Country = (Country)b.Country,
                };
                t.Clients[aiId] = new ClientInfo
                {
                    Id = aiId,
                    Name = "AI",
                    TeamSide = side,
                    Status = ClientLobbyStatus.Ready,
                    SlotIdx = (byte)b.Slot,
                    SpectatorMode = TeamSide.NotDefined,
                    AccessLevel = AccessLevel.Player,
                    Country = (Country)b.Country,
                    Online = true,
                    IsBot = true,
                    ShortDeck = new ClientShortDeck { ClientId = aiId, Country = (Country)b.Country },
                };
            }
        }
        return new RoomState
        {
            Map = map ?? AirportMap(),
            GameMode = GameModeType.WarGoals,
            Status = status,
            Seed = seed,
            Teams = teams,
            LobbyType = lt,
            ScenarioMeta = effMeta,
            HostId = hostId,
            FightId = fightId,
            SuddenDeath = false,
        };
    }
}