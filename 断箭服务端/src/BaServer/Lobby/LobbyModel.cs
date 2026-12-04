using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Clients;
using NetworkCommon.Messages.Game;
using NetworkCommon.Messages.Lobby;

namespace BaServer.Lobby;

// 大厅状态唯一模型（gen2 教训：影子字段全删，所有命令改这一份，202 直接序列化它）。
// Skirmish 默认值 = 官方抓包实读（s2c-ic0-ec27.bin / official-202-custom.bin，2026-11-27 解码）：
//   StartingPoints=1000 · StartingIncome=300 · FightFormat=5 · Difficulty=2 ·
//   AllowMirrorMatch=true · IsPrivate=true · AllowedCountries={Alpha:[Random],Bravo:[Random]}
//   Teams: Alpha/Bravo 各 5 槽 · Spectators/NotDefined 各 8 槽（official-202 实读）
public sealed class LobbyModel
{
    public LobbyState State;

    public static LobbyModel Build(int hostId, string hostName, string lobbyName, LobbyType type)
    {
        var m = new LobbyModel();
        var options = new LobbyOptions
        {
            IsPrivate = true,
            StartingPoints = 1000f,
            LobbyType = type,
            AllowMirrorMatch = true,
            // ★ 官方客机大厅友敌/国家来自202的AllowedCountries(真实USA/Russia)，[Random]会映射不出→默认友军=USA。
            // ★ 房主建房时两队国家随机（官方口径）；设定后玩家进队被限制在该队国家（70钳制）。
            AllowedCountries = new Dictionary<TeamSide, Country[]>
            {
                { TeamSide.Alpha, new[] { RandCountry() } },
                { TeamSide.Bravo, new[] { RandCountry() } },
            },
            FightFormat = 5,
            Difficulty = 2,   // ⛔ 0 会让客户端 Difficulty-1 越界崩（真机证）；19 永不单独回推
            StartingIncome = 300f,
        };
        var teams = new ConcurrentDictionary<TeamSide, RoomTeamData>();
        // ★ 2026-12-04：Spectators/NotDefined 8 → 10。客户端 SyncScenarioSlots 对这两支固定迭代 10 格
        //   （ISIL isil_1216 LobbyState.txt:113-128/147-148）；8 格时场景房收到 28 就在 i=8 越界崩
        //   （真机 Gamelog 2026-12-03 18:27:33 已证）。
        foreach (var (side, n) in new[] { (TeamSide.Alpha, 5), (TeamSide.Bravo, 5), (TeamSide.Spectators, 10), (TeamSide.NotDefined, 10) })
        {
            var slots = new LobbySlot[n];
            for (int i = 0; i < n; i++) slots[i] = new LobbySlot { Status = LobbySlotStatus.Free };
            teams[side] = new RoomTeamData
            {
                TeamSide = side,
                Clients = new ConcurrentDictionary<int, ClientInfo>(),
                Slots = slots,
                Country = Country.Random,
            };
        }
        m.State = new LobbyState
        {
            Name = lobbyName,
            HostId = hostId,
            HostName = hostName,
            RequiredDLCs = new LobbyRequiredDLC { Data = new HashSet<ContentMembership>(), HostHasDLCs = true },
            Teams = teams,
            Options = options,
        };
        return m;
    }

    public ClientInfo InfoOf(int clientId, string name, TeamSide team, int slot, bool ready)
    {
        return new ClientInfo
        {
            Id = clientId,
            Name = name ?? ("" + clientId),
            TeamSide = team,
            Status = ready ? ClientLobbyStatus.Ready : ClientLobbyStatus.NotReady,
            SlotIdx = (byte)slot,
            SpectatorMode = TeamSide.NotDefined,
            AccessLevel = AccessLevel.Player,
            Country = DefaultCountry(team),   // ★ 卡旗=队伍国家（215用Country选默认deck），与AllowedCountries一致
            // ★ ShortDeck 必须 null（官方口径）：非null零值会把客户端 SetDeckInfo 顶进098分支
            //   （显示零值问号/不填NetworkDeck）⇒准备发空70。null 才走215默认deck分支⇒进厅即真实专精。
            //   部署卡组由客户端70上报落库（Launching前），不靠这里预填。
            ShortDeck = null,
            Online = true,
        };
    }

    // ⚠ 2026-12-03：原来这里是 `new Random()` 存 static 字段 —— `System.Random` **非线程安全**，
    //   而建房可能来自不同客户端线程（并发 `Next()` 会把内部状态搅坏，经典症状是此后恒返回 0）。
    //   .NET 6+ 的 `Random.Shared` 是线程安全的，语义不变。
    private static Country RandCountry() => Random.Shared.Next(2) == 0 ? Country.Russia : Country.USA;

    // 默认国家：取该队 AllowedCountries 首元（非Random），否则 Russia，保证 GetDefaultDeckByCountryId 命中
    private Country DefaultCountry(TeamSide side)
    {
        if (State?.Options?.AllowedCountries != null
            && State.Options.AllowedCountries.TryGetValue(side, out var ac)
            && ac != null && ac.Length > 0 && ac[0] != Country.Random)
            return ac[0];
        return Country.Russia;
    }

    // 占槽裁决：先到得；本格被占 → 本队第一空位；本队满 → Bravo；再满 → 候补(NotDefined)。
    public (TeamSide team, int slot) MoveHuman(int clientId, string name, TeamSide want, int wantSlot)
    {
        RemoveHuman(clientId);
        TeamSide[] order = want == TeamSide.Bravo
            ? new[] { TeamSide.Bravo, TeamSide.Alpha, TeamSide.NotDefined }
            : new[] { want, TeamSide.Bravo, TeamSide.NotDefined };
        foreach (var side in order)
        {
            if (!State.Teams.TryGetValue(side, out var t)) continue;
            int idx = -1;
            if (side == want && wantSlot >= 0 && wantSlot < t.Slots.Length && t.Slots[wantSlot].Status == LobbySlotStatus.Free)
                idx = wantSlot;
            else
                for (int i = 0; i < t.Slots.Length; i++)
                    if (t.Slots[i].Status == LobbySlotStatus.Free) { idx = i; break; }
            if (idx < 0) continue;
            var slot = t.Slots[idx];
            slot.Status = LobbySlotStatus.Occupied;
            slot.ClientId = clientId;
            slot.Country = DefaultCountry(side);
            slot.AllowedCountries = State.Options.AllowedCountries.TryGetValue(side, out var ac) ? ac : new[] { Country.Random };
            slot.ClientShortDeck = null;   // ★ 官方口径 null，deck 由客户端70上报
            t.Clients[clientId] = InfoOf(clientId, name, side, idx, ready: false);
            return (side, idx);
        }
        return (TeamSide.NotDefined, 0);
    }

    public void RemoveHuman(int clientId)
    {
        foreach (var t in State.Teams.Values)
        {
            t.Clients.TryRemove(clientId, out _);
            for (int i = 0; i < t.Slots.Length; i++)
            {
                if (t.Slots[i].ClientId == clientId && t.Slots[i].Status == LobbySlotStatus.Occupied)
                {
                    t.Slots[i] = new LobbySlot { Status = LobbySlotStatus.Free };
                }
            }
        }
    }

    public void SetHost(int id, string name)
    {
        State.HostId = id;
        State.HostName = name;
    }

    public ClientInfo FindHuman(int id)
    {
        foreach (var t in State.Teams.Values)
            if (t.Clients.TryGetValue(id, out var ci)) return ci;
        return null;
    }

    public bool TryGetSlot(int id, out TeamSide team, out int slot)
    {
        foreach (var t in State.Teams.Values)
            for (int i = 0; i < t.Slots.Length; i++)
                if (t.Slots[i].ClientId == id && t.Slots[i].Status == LobbySlotStatus.Occupied)
                { team = t.TeamSide; slot = i; return true; }
        team = TeamSide.NotDefined; slot = 0;
        return false;
    }

    // 20：只记录客户端上报的绝对值，不推断不 toggle（开关逻辑在客户端）
    public ClientLobbyStatus SetReady(int id, byte status)
    {
        var ci = FindHuman(id);
        if (ci != null) ci.Status = (ClientLobbyStatus)status;
        return ci?.Status ?? (ClientLobbyStatus)status;
    }

    // 24：槽位状态（AI/自由/锁）
    public void SetSlot(TeamSide team, int slot, LobbySlotStatus status, byte preset, byte nameIdx, int botId)
    {
        if (!State.Teams.TryGetValue(team, out var t) || slot < 0 || slot >= t.Slots.Length) return;
        var s = t.Slots[slot];
        s.Status = status;
        s.IsBot = status == LobbySlotStatus.OccupiedByBot;
        s.BotPresetId = preset;
        s.BotNameIdx = nameIdx;
        s.BotId = botId;
        if (status == LobbySlotStatus.Free) { s.ClientId = 0; s.ClientShortDeck = null; }
    }

    // ⛔ 不许造出「一队零可玩槽」（否则房间从此进不了人）
    public bool WouldLockLastPlayable(TeamSide team, int slot)
    {
        if (!State.Teams.TryGetValue(team, out var t)) return false;
        int playable = 0;
        for (int i = 0; i < t.Slots.Length; i++)
            if (i != slot && (t.Slots[i].Status == LobbySlotStatus.Free || t.Slots[i].Status == LobbySlotStatus.Occupied)) playable++;
        return playable == 0;
    }

    // 每格 LobbySlot 带 AllowedCountries（客户端 TeamPanelBotSlot 用它过滤 AI 档案）
    public void StampAllowedCountries()
    {
        foreach (var t in State.Teams.Values)
        {
            var pool = State.Options?.AllowedCountries != null && State.Options.AllowedCountries.TryGetValue(t.TeamSide, out var ac)
                ? ac : new[] { Country.Random };
            foreach (var s in t.Slots) s.AllowedCountries = pool;
        }
    }
}