using System;
using NetworkCommon.Enums;

namespace BaServer.Room;

// 相位机：RoomState.Status 的唯一权威（gen2 教训：裸 int 状态字段删除，写只能经 AdvanceTo）。
// 合法迁移：0 WaitClients → 1 AllClientsConnected → 10 DeploymentPhase → 20 InProcess → 30 End。
// Gen 守卫：房空换局后旧回调一律作废。
public sealed class PhaseMachine
{
    public RoomStatus Phase { get; private set; } = RoomStatus.WaitClients;
    public int Gen { get; private set; }

    public void BeginMatch(int gen)
    {
        Gen = gen;
        Phase = RoomStatus.WaitClients;
    }

    public bool AtLeast(RoomStatus s) => (int)Phase >= (int)s;

    // 返回是否真的迁移了（调用方据此发 152）。
    public bool AdvanceTo(RoomStatus to, int gen, string why)
    {
        if (gen != Gen)
        {
            Diag.Info("phase: stale advance skipped " + to + " (" + why + ")");
            return false;
        }
        if ((int)to <= (int)Phase) return false;   // 单调（152 只往大发；重同步走 Resync 单独发）
        Diag.Info("phase: " + Phase + " -> " + to + " (" + why + ")");
        Phase = to;
        return true;
    }

    public static string Name(RoomStatus s) => s.ToString();
}