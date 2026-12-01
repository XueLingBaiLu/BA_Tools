using System.Collections.Generic;
using ProtoBuf;

namespace BaProto.Wire
{
    // 跨进程对局交接（lobby → room）：房主点开始（152 Launching）时 lobby 落盘，
    // room 首个客户端进房时读。⛔ 不是游戏契约，是我们自己的进程间口径。
    [ProtoContract]
    public class MatchTransfer
    {
        [ProtoMember(1)] public byte[] ScenarioMeta { get; set; }
        [ProtoMember(2)] public byte[] Map { get; set; }
        [ProtoMember(3)] public int LobbyType { get; set; }
        [ProtoMember(4)] public List<MatchPlayer> Players { get; set; } = new();
        [ProtoMember(5)] public List<MatchBot> Bots { get; set; } = new();
        [ProtoMember(6)] public int LobbyTimerMinutes { get; set; }
    }

    [ProtoContract]
    public class MatchPlayer
    {
        [ProtoMember(1)] public int Id { get; set; }
        [ProtoMember(2)] public string Name { get; set; }
        [ProtoMember(3)] public int Team { get; set; }
        [ProtoMember(4)] public int Slot { get; set; }
        [ProtoMember(5)] public byte[] Deck { get; set; }
        // 观察者模式（官方 ClientInfo.SpectatorMode 语义：255=NotDefined 非观察者，0/1/100/101=观战某队）。
        // 旧 match.bin 无此字段 → 反序列化保持初始值 255（向后兼容）。
        [ProtoMember(6)] public int SpectatorMode { get; set; } = 255;
    }

    [ProtoContract]
    public class MatchBot
    {
        [ProtoMember(1)] public int Team { get; set; }
        [ProtoMember(2)] public int Slot { get; set; }
        [ProtoMember(3)] public int BotId { get; set; }
        [ProtoMember(4)] public byte Preset { get; set; }
        [ProtoMember(5)] public byte NameIdx { get; set; }
        [ProtoMember(6)] public int Country { get; set; }
    }
}