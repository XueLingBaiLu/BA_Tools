using System.Collections.Generic;
using NetworkCommon.Enums;

namespace BaServer.Lobby;

// 大厅会话（2026-12-01 多厅）：一个 create hail = 一个会话 = 一个实例＋一份 LobbyState＋一份 roster。
// 房间进程仍是单局（match.bin 交接沿用），多厅同时开战的限制见 STATUS。
public sealed class LobbySession
{
    public LobbyModel Lobby;
    public BaInstance Instance;
    public readonly List<BaClient> Roster = new();
    public int HostId;
    public readonly HashSet<int> Entered = new();
    public int InstanceId => Instance?.Id ?? 0;
}