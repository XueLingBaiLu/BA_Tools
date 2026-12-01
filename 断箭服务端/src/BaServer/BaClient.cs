using System;
using GalaxyCoreServer;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Clients;

namespace BaServer;

// 客户端代表。框架收到 internal=5(ClientConnectConfirm) 时调 OnConnected()。
public sealed class BaClient : BaseClient
{
    public string Role;
    public byte[] Hail;
    public string Token;
    public string LobbyName;
    public byte LobbyTypeByte = (byte)LobbyType.Custom;
    public bool Entered;
    public TeamSide Team = TeamSide.Alpha;
    public int Slot;
    // 观察者模式（官方 ClientInfo.SpectatorMode 字段语义，isil_1216 OnClientChangeSpectatorMode：
    //   16 只写此字段⛔不移队；255=NotDefined=参战，其余=观战）。随 match.bin 交接进 room。
    public TeamSide SpectatorMode = TeamSide.NotDefined;
    // ★ 默认 NotReady（官方口径：进厅不自动准备，手动点准备发20；19:0x 用户点名B自动准备=异常）
    public bool Ready = false;
    public ClientShortDeck ShortDeck;

    protected override void OnConnected()
    {
        Diag.Info("client " + Id + " confirmed (internal=5) role=" + Role);
        try { Host.Instance.OnClientConfirmed(this); }
        catch (Exception e) { Diag.Err("OnConnected handler: " + e); }
    }

    protected override void OnDisconnected(string reason)
    {
        Diag.Info("client " + Id + " disconnected: " + reason);
        try { Host.Instance?.OnClientGone(this); }
        catch (Exception e) { Diag.Err("OnClientGone: " + e.Message); }
    }

    // 该队允许国家首元（非0），供未上报70时回退，保证所有客户端渲染一致。
    private Country TeamCountry()
    {
        try
        {
            var ac = Host.Instance?.LobbyFor(Id)?.State?.Options?.AllowedCountries;
            if (ac != null && ac.TryGetValue(Team, out var pool) && pool != null && pool.Length > 0 && pool[0] != Country.Random)
                return pool[0];
        }
        catch { }
        return Team == TeamSide.Alpha ? Country.Russia : Country.USA;
    }

    // 202 的 Clients[].Data = 一份 ClientInfo（官方抓包 match31128 实读形状）
    public override byte[] GetBaseData()
    {
        try
        {
            var ci = new ClientInfo
            {
                Id = Id,
                Name = string.IsNullOrEmpty(Name) ? ("" + Id) : Name,
                TeamSide = Team,
                Status = Ready ? ClientLobbyStatus.Ready : ClientLobbyStatus.NotReady,
                SlotIdx = (byte)Slot,
                SpectatorMode = SpectatorMode,
                AccessLevel = AccessLevel.Player,
                // ★ ⛔0(Random)：客户端对0用观看者本地国家渲染→两机不一致。回退=该队国家(非0)。
                Country = ShortDeck?.Country ?? TeamCountry(),
                ShortDeck = ShortDeck,   // ★ null 直到客户端70上报（官方口径，解锁215默认deck分支）
                Online = true,
            };
            return ci.Serialize();
        }
        catch (Exception e) { Diag.Err("GetBaseData: " + e); return Array.Empty<byte>(); }
    }
}