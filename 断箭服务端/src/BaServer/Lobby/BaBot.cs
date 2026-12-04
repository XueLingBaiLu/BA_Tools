using NetworkCommon.Enums;

namespace BaServer.Lobby;

// AI 槽位（服务端权威）：code 24 status=40 建、status=1 删。
public sealed class BaBot
{
    public TeamSide Team;
    public int Slot;
    public int BotId;
    public byte Preset;
    public byte NameIdx;
    public Country Country = Country.Random;
    public bool FromScenario;
}