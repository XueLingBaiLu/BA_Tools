using System;
using GalaxyCoreServer;

namespace BaServer;

// 框架 Instance 最小实现。客户端业务消息 = internal=1(routeInstance)+code，
// 框架路由到 Instanse.InMessage；没有实例整条丢弃（GalaxyCoreServer.cs:13740-13745）。
public sealed class BaInstance : Instance
{
    public string Role = "lobby";
    public byte[] CustomDataBytes;

    // 框架 SussesIncoming 把 InstanceInfo() 塞进 202 的 CustomData（GalaxyCoreServer.cs:2282-2306）。
    public override byte[] InstanceInfo() => CustomDataBytes ?? Array.Empty<byte>();

    public override void Start() => Diag.Info("instance " + Id + " ('" + Name + "') started role=" + Role);

    // 帧线程（Lidgren 非线程安全，定时发送必须在这里）。
    public override void Update()
    {
        try { Host.Instance?.OnInstanceUpdate(); } catch (Exception e) { Diag.Err("Update: " + e); }
    }

    public override void IncomingClient(BaseClient client)
    {
        Diag.Info("instance " + Id + ": client " + client.Id + " confirmed entry (199)");
        try { Host.Instance?.OnClientEntered(client); } catch (Exception e) { Diag.Err("OnClientEntered: " + e); }
        base.IncomingClient(client);
    }

    protected override void Close()
    {
        Diag.Info("instance " + Id + " ('" + Name + "') closed");
        base.Close();
    }

    public override void OutgoingClient(BaseClient client)
    {
        Diag.Info("instance " + Id + ": client " + client.Id + " left");
        base.OutgoingClient(client);
    }

    public override void InMessage(byte code, byte[] data, BaseClient client)
    {
        try { Host.Instance.OnInstanceMessage(this, code, data, client); }
        catch (Exception e) { Diag.Err("InMessage code=" + code + ": " + e); }
    }
}