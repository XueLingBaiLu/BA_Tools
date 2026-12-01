using System;
using GalaxyCoreCommon;
using NetworkCommon.Messages.Game;

namespace BaServer.Room;

// 81/122 编解码（NetworkDataWrapper{Code(1),Data(2)}，A 级形状：188/188 条 122 + 33/33 条 81 全解）。
// 子码（dump.cs:1521781 ScenarioMessageCode / 1522026 UserRoomStateCommand，生成枚举）：
//   81: 1 SetGameMode · 2 SyncGameMode · 3 CaptureObjectiveZone · 4 SyncInitialObjectiveZones
//       10 DestructionPoints · 11 WarGoalsPoints · 12 ConquestPoints · 13 ConquestPhaseEnd
//       20 Timer · 50 Node · 51 NodeSyncForce · 70 UnitTransfer · 100 SkipCutscene
//   122: 1 Points · 3 PointsValidation(1 float) · 4 Economy(2 float) · 10 Deserted · 50 Verification
public static class ScenarioCodec
{
    public static (byte code, byte[] payload)? DecodeWrapper(byte[] data)
    {
        if (data == null || data.Length == 0) return null;
        try
        {
            var w = BaseMessage.Deserialize<NetworkCommon.Messages.NetworkDataWrapper>(data);
            if (w == null) return null;
            return (w.Code, w.Data);
        }
        catch { return null; }
    }

    public static byte[] EncodeWrapper(byte code, byte[] payload)
    {
        return new NetworkCommon.Messages.NetworkDataWrapper { Code = code, Data = payload ?? Array.Empty<byte>() }.Serialize();
    }

    public static ObjectiveZoneCaptureData ParseCapture(byte[] payload)
    {
        if (payload == null || payload.Length == 0) return null;
        try { return BaseMessage.Deserialize<ObjectiveZoneCaptureData>(payload); }
        catch { return null; }
    }

    public static ObjectiveZonesInfo ParseZonesInfo(byte[] payload)
    {
        if (payload == null || payload.Length == 0) return null;
        try { return BaseMessage.Deserialize<ObjectiveZonesInfo>(payload); }
        catch { return null; }
    }

    // 81:3 占点广播（服务端权威转发形状 = 客户端上报原样）
    public static byte[] BuildCapture(int zoneId, int teamUid, int clientId, byte status, bool isBot)
    {
        var cap = new ObjectiveZoneCaptureData
        {
            Data = new ObjectiveZoneData { ZoneUID = zoneId, TeamUID = teamUid },
            Status = status,
            ClientId = clientId,
            IsBot = isBot,
        };
        return EncodeWrapper(3, cap.Serialize());
    }

    // 81:20 计时器帧（14B，36,636 条抓包形状；与 RoomController.CountdownBody 同口径）
    public static byte[] BuildTimer(byte timerId, float seconds, bool freeze)
        => RoomController.CountdownBody(timerId, seconds, freeze);

    // 122:4 经济（2×float LE：点数余额, 净收入/秒）
    public static byte[] BuildEconomy(float points, float income)
    {
        byte[] b = new byte[8];
        BitConverter.GetBytes(points).CopyTo(b, 0);
        BitConverter.GetBytes(income).CopyTo(b, 4);
        return EncodeWrapper(4, b);
    }

    public static (float points, float income)? ParseEconomy(byte[] payload)
    {
        if (payload == null || payload.Length < 4) return null;
        float p = BitConverter.ToSingle(payload, 0);
        float inc = payload.Length >= 8 ? BitConverter.ToSingle(payload, 4) : float.NaN;
        return (p, inc);
    }
}