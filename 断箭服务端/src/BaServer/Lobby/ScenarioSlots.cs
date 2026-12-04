using System;
using System.Collections.Generic;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Clients;
using NetworkCommon.Messages.Game;
using NetworkCommon.Messages.Lobby;

namespace BaServer.Lobby;

// 服务端侧「摊场景槽位」：语义对齐客户端 LobbyState.SyncScenarioSlots。
// 为什么服务端也要摊：202 是服务端唯一作者；客户端收到 28 后在本地摊一遍，我们紧接着回一份 202
// 就把它刚摊好的 bot 槽覆盖回去 ⇒ ValidateScenarioSlots 判「Mandatory 槽没人」→ 房主点不了开始。
// 只对 LobbyType.Scenario 生效（Host.ApplyScenarioMeta 里判），遭遇战由房主点 24 配 AI。
public static class ScenarioSlots
{
    // 客户端对 TeamSide 固定迭代 Alpha/Bravo=5、Spectators(100)/NotDefined(255)=10
    //（ISIL isil_1216 LobbyState.txt:113-128/147-148/366-379），其它键（101 Neutral）整队跳过。
    public static readonly IReadOnlyDictionary<TeamSide, int> Counts = new Dictionary<TeamSide, int>
    {
        { TeamSide.Alpha, 5 }, { TeamSide.Bravo, 5 }, { TeamSide.Spectators, 10 }, { TeamSide.NotDefined, 10 },
    };

    public static int Expected(TeamSide side) => Counts.TryGetValue(side, out int n) ? n : 0;

    public static void Apply(LobbyState state, ScenarioMeta meta, Action<TeamSide, int, int> onEvicted = null)
    {
        if (state?.Teams == null || meta?.Slots == null) return;
        foreach (var kv in meta.Slots)
        {
            int expected = Expected(kv.Key);
            if (expected == 0) continue;
            if (!state.Teams.TryGetValue(kv.Key, out var team) || team?.Slots == null) continue;
            var list = kv.Value;
            for (int i = 0; i < expected; i++)
            {
                if (i >= team.Slots.Length)
                {
                    Diag.Warn("scenario: " + kv.Key + " 只建了 " + team.Slots.Length + " 格，客户端会迭代 " + expected + " 格");
                    break;
                }
                var slot = team.Slots[i] ?? (team.Slots[i] = new LobbySlot { Status = LobbySlotStatus.Free });
                ApplySlot(slot, list != null && i < list.Count ? list[i] : null, out int evicted);
                if (evicted != 0) onEvicted?.Invoke(kv.Key, i, evicted);
            }
        }
    }

    private static void ApplySlot(LobbySlot slot, ScenarioMetaSlot ms, out int evictedClientId)
    {
        evictedClientId = 0;
        if (ms == null) { ClearSlot(slot, out evictedClientId); return; }
        slot.Mandatory = ms.Mandatory;
        slot.HasScenarioDeck = ms.HasScenarioDeck;
        if (ms.AllowedCountries != null && ms.AllowedCountries.Length > 0) slot.AllowedCountries = ms.AllowedCountries;
        if (ms.IsBot)
        {
            // 客户端：声明成 bot 的槽若坐着人 → MoveClientToWaitList 再写 40（ISIL 187-208）
            if (slot.Status == LobbySlotStatus.Occupied && slot.ClientId != 0) evictedClientId = slot.ClientId;
            slot.Status = LobbySlotStatus.OccupiedByBot;
            slot.IsBot = true;
            slot.ClientId = 0;
            slot.BotId = ms.BotId;
            slot.BotNameIdx = ms.BotNameIdx;
            slot.ClientShortDeck = null;
        }
        else
        {
            slot.IsBot = false;
            slot.BotId = 0;
            slot.BotNameIdx = 0;
            slot.BotPresetId = 0;
            if (slot.Status == LobbySlotStatus.OccupiedByBot || slot.Status == LobbySlotStatus.Inaccessible)
            {
                slot.Status = LobbySlotStatus.Free;
                slot.ClientId = 0;
                slot.ClientShortDeck = null;
            }
        }
    }

    // meta 没声明的槽 = 不可用位置(30)（客户端 ISIL 390-395 写的就是 30）；写 1(Free) 会让客机跳进不可用位。
    private static void ClearSlot(LobbySlot slot, out int evictedClientId)
    {
        evictedClientId = slot.Status == LobbySlotStatus.Occupied && slot.ClientId != 0 ? slot.ClientId : 0;
        slot.Status = LobbySlotStatus.Inaccessible;
        slot.IsBot = false;
        slot.ClientId = 0;
        slot.BotId = 0;
        slot.BotNameIdx = 0;
        slot.BotPresetId = 0;
        slot.Mandatory = false;
        slot.HasScenarioDeck = false;
        slot.AllowedCountries = null;
        slot.ClientShortDeck = null;
    }

    // 场景声明的 bot 槽 → BaBot（写进 match.bin 的 Bots，房间才有 AI 行）
    public static List<BaBot> BotsFromMeta(LobbyState state, ScenarioMeta meta)
    {
        var list = new List<BaBot>();
        if (meta?.Slots == null) return list;
        foreach (var kv in meta.Slots)
        {
            int expected = Expected(kv.Key);
            if (expected == 0) continue;
            RoomTeamData team = null;
            state?.Teams?.TryGetValue(kv.Key, out team);
            var list2 = kv.Value;
            if (list2 == null) continue;
            for (int i = 0; i < list2.Count && i < expected; i++)
            {
                var ms = list2[i];
                if (ms == null || !ms.IsBot) continue;
                list.Add(new BaBot
                {
                    Team = kv.Key,
                    Slot = i,
                    BotId = ms.BotId,
                    Preset = 0,
                    NameIdx = ms.BotNameIdx,
                    Country = team != null && team.Country != Country.Random ? team.Country : Country.Russia,
                    FromScenario = true,
                });
            }
        }
        return list;
    }
}
