using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using GalaxyCoreCommon;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Clients;
using NetworkCommon.Messages.Game;
using NetworkCommon.Messages.Lobby;
using BaProto.Generated;

namespace BaServer.Lobby;

// ★ 2026-12-01 视角归一（真机 bug：B 客机友敌标签与 A 房主相同）。
//   官方口径（ProbeDuo 真机沉淀注释"客机自己队=Alpha"＋官方 UX 正确/我们广播同份 UX 错）：
//   每个客户端看到的状态里「自己队」恒为 Alpha；友敌标签钉 Alpha(友军)/Bravo(敌军)。
//   故对本地队=Bravo 的客户端：出站 Alpha<->Bravo 互换、入站反向互换；房主/观战/候补不换。
public static class Perspective
{
    public static TeamSide Swap(TeamSide s) => s switch
    {
        TeamSide.Alpha => TeamSide.Bravo,
        TeamSide.Bravo => TeamSide.Alpha,
        _ => s,
    };

    public static bool NeedsSwap(TeamSide localTeam) => localTeam == TeamSide.Bravo;

    private static Dictionary<TeamSide, T> SwapMap<T>(Dictionary<TeamSide, T> src) where T : class
    {
        var d = new Dictionary<TeamSide, T>();
        foreach (var kv in src) d[Swap(kv.Key)] = kv.Value;
        return d;
    }

    private static ConcurrentDictionary<TeamSide, T> SwapMapC<T>(ConcurrentDictionary<TeamSide, T> src)
    {
        var d = new ConcurrentDictionary<TeamSide, T>();
        foreach (var kv in src) d[Swap(kv.Key)] = kv.Value;
        return d;
    }

    // ClientInfo 副本：TeamSide 换成视角。Id/名字/卡旗/槽位不动。
    public static ClientInfo ClientInfoFor(ClientInfo ci)
    {
        if (ci == null) return null;
        return new ClientInfo
        {
            Id = ci.Id, Name = ci.Name, TeamSide = Swap(ci.TeamSide), Status = ci.Status,
            SlotIdx = ci.SlotIdx, SpectatorMode = ci.SpectatorMode, AccessLevel = ci.AccessLevel,
            Country = ci.Country, ShortDeck = ci.ShortDeck, Online = ci.Online,
        };
    }

    public static RoomTeamData TeamFor(RoomTeamData t, TeamSide localTeam, bool swapCi)
    {
        var n = new RoomTeamData
        {
            TeamSide = Swap(t.TeamSide),
            Country = t.Country,
            Slots = t.Slots,
            Clients = new ConcurrentDictionary<int, ClientInfo>(),
        };
        if (t.Clients != null)
            foreach (var kv in t.Clients)
                n.Clients[kv.Key] = swapCi ? ClientInfoFor(kv.Value) : kv.Value;
        return n;
    }

    public static LobbyOptions LobbyOptionsFor(LobbyOptions o, TeamSide localTeam)
    {
        if (o == null || !NeedsSwap(localTeam)) return o;
        return new LobbyOptions
        {
            IsPrivate = o.IsPrivate, StartingPoints = o.StartingPoints, Map = o.Map,
            LobbyType = o.LobbyType, GameMode = o.GameMode, AllowMirrorMatch = o.AllowMirrorMatch,
            AllowedCountries = o.AllowedCountries != null ? SwapMap(o.AllowedCountries) : null,
            FightFormat = o.FightFormat, Difficulty = o.Difficulty, StartingIncome = o.StartingIncome,
            ScenarioPublicOptions = o.ScenarioPublicOptions, SpectatorJoinTeamChats = o.SpectatorJoinTeamChats,
        };
    }

    public static ScenarioMeta ScenarioMetaFor(ScenarioMeta m, TeamSide localTeam)
    {
        if (m == null || !NeedsSwap(localTeam)) return m;
        var n = new ScenarioMeta
        {
            Id = m.Id, WorkshopId = m.WorkshopId, Hash = m.Hash, Name = m.Name, Guid = m.Guid,
            Map = m.Map, ContainedDLC = m.ContainedDLC,
            Slots = m.Slots != null ? SwapMap(m.Slots) : null,
        };
        return n;
    }

    // 202 的 CustomData（LobbyState）按客户端视角复制；Alpha/观战/候补原样返回。
    public static byte[] LobbyStateBytesFor(LobbyState st, TeamSide localTeam)
    {
        if (st == null || !NeedsSwap(localTeam)) return st?.Serialize() ?? Array.Empty<byte>();
        var teams = new ConcurrentDictionary<TeamSide, RoomTeamData>();
        if (st.Teams != null)
            foreach (var kv in st.Teams)
                teams[Swap(kv.Key)] = TeamFor(kv.Value, localTeam, swapCi: true);
        var n = new LobbyState
        {
            Name = st.Name, HostId = st.HostId, HostName = st.HostName,
            RequiredDLCs = st.RequiredDLCs, HasPassword = st.HasPassword,
            Teams = teams,
            Status = st.Status,
            Options = LobbyOptionsFor(st.Options, localTeam),
            VotingMaps = st.VotingMaps,
            ScenarioMeta = ScenarioMetaFor(st.ScenarioMeta, localTeam),
        };
        return n.Serialize();
    }

    // 进房 202 的 CustomData（RoomState）按客户端视角复制。
    public static byte[] RoomStateBytesFor(RoomState rs, TeamSide localTeam)
    {
        if (rs == null || !NeedsSwap(localTeam)) return rs?.Serialize() ?? Array.Empty<byte>();
        var teams = new Dictionary<TeamSide, RoomTeamData>();
        if (rs.Teams != null)
            foreach (var kv in rs.Teams)
                teams[Swap(kv.Key)] = TeamFor(kv.Value, localTeam, swapCi: true);
        var n = new RoomState
        {
            VotingMaps = rs.VotingMaps, Map = rs.Map, GameMode = rs.GameMode, Status = rs.Status,
            Seed = rs.Seed, MiniGameType = rs.MiniGameType, Teams = teams,
            ScenarioPublicOptions = rs.ScenarioPublicOptions, LobbyType = rs.LobbyType,
            ScenarioMeta = ScenarioMetaFor(rs.ScenarioMeta, localTeam),
            SuddenDeath = rs.SuddenDeath, HostId = rs.HostId, FightId = rs.FightId,
            ReconnectTime = rs.ReconnectTime, SpectatorJoinTeamChats = rs.SpectatorJoinTeamChats,
        };
        return n.Serialize();
    }

    // 由绝对字节取视角字节（进房 202 的 CustomData 已在实例上，只能二次转换）。
    public static byte[] RoomStateFromBytes(byte[] abs, TeamSide localTeam)
    {
        if (abs == null || abs.Length == 0 || !NeedsSwap(localTeam)) return abs;
        var rs = BaseMessage.Deserialize<RoomState>(abs);
        return rs == null ? abs : RoomStateBytesFor(rs, localTeam);
    }

    // 出站事件翻译：22(6B: int id+byte team+byte slot) / 24(11B: byte team+...)。其余原样。
    public static byte[] Outbound(byte code, byte[] data, TeamSide localTeam)
    {
        if (data == null || !NeedsSwap(localTeam)) return data;
        if (code == MsgCodes.LobbyClientChangeSlot && data.Length >= 6)
        { data[4] = (byte)Swap((TeamSide)data[4]); return data; }
        if (code == MsgCodes.LobbyChangeSlotStatus && data.Length >= 1)
        { data[0] = (byte)Swap((TeamSide)data[0]); return data; }
        if (code == MsgCodes.LobbyChangeTeamCountriesFilter)
        {
            var f = BaseMessage.Deserialize<LobbyTeamCountriesFilter>(data);
            if (f != null) { f.TeamSide = Swap(f.TeamSide); return f.Serialize(); }
        }
        if (code == 205)
        {
            var ci = BaseMessage.Deserialize<ClientInfo>(data);
            if (ci != null) return ClientInfoFor(ci).Serialize();
        }
        return data;
    }

    // 入站翻译（B 本地队的世界 → 服务端绝对值）：22(2B: team+slot) / 24(5B: team+...) / 21(protobuf)。
    public static byte[] Inbound(byte code, byte[] data, TeamSide localTeam)
    {
        if (data == null || !NeedsSwap(localTeam)) return data;
        if (code == MsgCodes.LobbyClientChangeSlot && data.Length >= 2)
        { var d = (byte[])data.Clone(); d[0] = (byte)Swap((TeamSide)d[0]); return d; }
        if (code == MsgCodes.LobbyChangeSlotStatus && data.Length >= 1)
        { var d = (byte[])data.Clone(); d[0] = (byte)Swap((TeamSide)d[0]); return d; }
        if (code == MsgCodes.LobbyChangeTeamCountriesFilter)
        {
            var f = BaseMessage.Deserialize<LobbyTeamCountriesFilter>(data);
            if (f != null) { f.TeamSide = Swap(f.TeamSide); return f.Serialize(); }
        }
        return data;
    }
}
