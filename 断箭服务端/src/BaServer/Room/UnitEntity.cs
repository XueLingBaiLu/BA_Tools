using System;
using GalaxyCoreCommon;
using GalaxyCoreServer;
using NetworkCommon.Enums;

namespace BaServer.Room;

// 单位变量存储（继承二代真机验证 BaUnitVars，归档 BaHost.Room.cs:440）。
// ⛔ 单位⛔注册 var3（SupplyPoints）：var3 是补给组件变量（NetworkSupplyValuesSync），单位带 var3 会被客户端
//   当成补给源→自己补给自己→粘住动不了（2026-11-27 用户「吃补给粘在补给上」）。var3 只补给点有（SupplyVars）。
// [GalaxyVar(n)]：n=1 血量·n=2 舱内载重·n=4 燃油·n=5 压力·n=7 限速·n=8 补给能力点（NetworkUnitValuesSync）。
public sealed class UnitVars
{
    [GalaxyVar(1)] public float Health;
    [GalaxyVar(2)] public float SupplyWeight;
    [GalaxyVar(4)] public float Fuel;
    [GalaxyVar(5)] public float Stress;
    [GalaxyVar(7)] public float MaxSpeed;
    [GalaxyVar(8)] public float SupplyAbilityPoints;
    internal float StressLimit = 1000f;

    // 施加一次增量；返回 true＝血量降到 0（只有 Health 会）。
    public bool Apply(byte id, bool sub, float v, float limit)
    {
        switch (id)
        {
            case 1:
                Health = sub ? Math.Max(0f, Health - v) : Math.Min(limit, Health + v);
                return Health <= 0f;
            case 2:
                SupplyWeight = sub ? Math.Max(0f, SupplyWeight - v) : Math.Min(limit, SupplyWeight + v);
                return false;
            case 4:
                Fuel = sub ? Math.Max(0f, Fuel - v) : Math.Min(limit, Fuel + v);
                return false;
            case 5:
                Stress = sub ? Math.Max(0f, Stress - v) : Math.Min(StressLimit, Stress + v);
                return false;
            case 7:
                MaxSpeed = Math.Max(0f, v);
                return false;
            case 8:
                SupplyAbilityPoints = sub ? Math.Max(0f, SupplyAbilityPoints - v) : Math.Min(limit, SupplyAbilityPoints + v);
                return false;
            default:
                return false;
        }
    }
}

// 补给点变量（var3 SupplyPoints 服务端权威，客户端 [GalaxyVar(3,False,True)] 只收）。⛔ 与单位变量分离。
public sealed class SupplyVars
{
    [GalaxyVar(3)] public float SupplyPoints;
}

// 单位实体（继承二代 BaUnitEntity : NetEntityStandard，归档 BaHost.Room.cs:495）。
// 实体帧变量规则表（二代 EntityCodePolicy，A 级 ISIL）：
//   code 15 UnitGetDamage：Sub var1(Health)，载荷 f32 伤害 + int32 shooterNetId@4；降到 0 判死。
//   code 23 UnitGetStressDamage：Add var5(Stress)，上限 StressLimit。
//   其余码：SendMessageExcept 中继（永不回发送者）；伤害码额外回发 origin（单客户端局伤害落地，二代真机证）。
public sealed class UnitEntity : NetEntityStandard
{
    public UnitVars Vars;
    public SupplyVars SVars;   // 补给点专用 var3（⛔ 单位不用，避免被当补给源自锁）。
    public bool DeadSent;
    public int LastShooterNetId = -1;
    public float UnitCost;
    public int UnitId;
    public TeamSide OwnerTeam;
    public int GameOwnerId;   // ★ 真实游戏归属（AI=bot id 5／人类=玩家 id），供 Tab/判死记账。
                              //   ⛔ 不能用 OwnerClientId 记归属：框架 SyncVars 要求 OwnerClientId==发送连接 id 才应用血量变量（补给回血），
                              //   故 OwnerClientId 必须=模拟它的客户端（房主），归属另记 GameOwnerId（二代同款）。
    public RoomController Controller;
    public bool IsSupply;   // 补给点实体（框架内部码 210 spawn，name=="Supply"）；var3 服务端权威。
    public float SupplyPointsTarget;   // 补给点数目标值（Start 后置入 var3，经 221 推送）。
    public bool SupplyInfinity;   // InfinityPoints 旗标：置位→var3≤0 不销毁（永不耗尽）。

    public UnitEntity(Instance instance, GalaxyVector3 position, GalaxyQuaternion rotation)
        : base(instance, position, rotation) { }

    // ★ 补给点 var3 必须在 Init/210 之后置值：客户端 OnNetStart 才注册 NetworkSupplyValuesSync（var3 处理器），
    //   210 携带的 var3 早于注册⇒不被应用⇒CurrentPoints=0⇒不补给（官方抓包：var3 经 spawn 后的 221 帧推送）。
    //   Start 在 210 发送后调用，此处置 var3⇒框架 Update 经 221 推送⇒客户端注册后收到⇒CurrentPoints 生效。
    protected override void Start()
    {
        if (IsSupply && SVars != null) SVars.SupplyPoints = SupplyPointsTarget;
    }

    public override void InMessage(byte externalCode, byte[] data, BaseClient baseClient)
    {
        // ★ 补给点码 1＝SupplyConsumeDataList 消耗（客户端只发不收，服务端消费）：扣 var3 并推送。
        //   证据：研究-补给系统.md Q3/Q4（NetworkSupplyService:949/1205 发码1，全树无客户端解包，var3 sendChanges=false）。
        if (IsSupply && externalCode == 1)
        {
            try
            {
                var list = BaseMessage.Deserialize<NetworkCommon.Messages.SupplyConsumeDataList>(data);
                if (list?.Data != null && SVars != null)
                {
                    // ★ SupplyConsumeData.NetID 是【消耗单位】的 id（真机实证 entry netId=12 ≠ 补给点 self=29），
                    //   ⛔ 拿它匹配补给点 NetId 永远不等⇒永不扣。补给点应扣所有 entry 的 Diff 总和。
                    float total = 0f;
                    foreach (var d in list.Data) total += d.Diff;   // Diff 负＝消耗
                    SVars.SupplyPoints = Math.Max(0f, SVars.SupplyPoints + total);
                    Diag.Tx("<- supply consume netId=" + NetId + " entries=" + list.Data.Count + " totalDiff=" + total.ToString("F2") + " var3=" + SVars.SupplyPoints.ToString("F1"));
                    // ★ var3≤0 且非 InfinityPoints→服务端主动 Destroy 兜底（reason=Ended=10，防客户端不发 255）。
                    if (SVars.SupplyPoints <= 0f && !SupplyInfinity)
                    {
                        var bg = new BitGalaxy();
                        bg.WriteValue((byte)10);   // SupplyDestroyReason.Ended
                        bg.WriteValue(0);          // destroyerNetId=0
                        Diag.Tx("<- supply exhausted destroy netId=" + NetId);
                        Destroy(bg.Data);
                    }
                }
            }
            catch (Exception ex) { Diag.Warn("supply consume: " + ex.Message); }
            return;   // 服务端消费，⛔ 不回客户端（客户端无码1接收端）
        }
        if (IsSupply) Diag.Tx("<- supply msg code=" + externalCode + " netId=" + NetId + " len=" + (data?.Length ?? 0));
        // ★ 补给能力旗标码 20/30：客户端 SendSupplyAbility 发起，服务端路由。回发 origin（单客户端局 owner=发送者，
        //   能力激活若靠接收则 owner 需收到自己的回声；同码15逻辑）。
        if (IsSupply && (externalCode == 20 || externalCode == 30))
        {
            SendMessageExcept(baseClient, externalCode, data);
            SendToParticular(baseClient, externalCode, data);
            return;
        }
        // ★ 补给码 255＝销毁请求（客户端 DestroySupply 发，BitGalaxy{reason,destroyerNetId}）。服务端 Destroy(data)
        //   →框架 212（Reason=ServerLogic，CustomData 原样转发）→客户端 OnNetDestroy 清理。⛔ 缺此分支⇒实体永不销毁＝0kg 堆＋收不回。
        //   ⚠ 255 对单位＝判死（SendUnitDeath）、对补给＝销毁，按 IsSupply 分流（研究-补给回收销毁.md Q2）。
        if (IsSupply && externalCode == 255)
        {
            Diag.Tx("<- supply destroy(255) netId=" + NetId + " data=" + Diag.Hex(data, 12));
            Destroy(data);
            return;
        }
        // 变量规则（15 伤害 / 23 压力）——服务端权威扣减＋GalaxyVar 自动推客户端
        if (externalCode == 15 || externalCode == 23)
        {
            if (data != null && data.Length >= 4 && Vars != null)
            {
                float v = BitConverter.ToSingle(data, 0);
                if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f || v > 100000f) v = 0f;
                if (externalCode == 15 && data.Length >= 8)
                    LastShooterNetId = BitConverter.ToInt32(data, 4);   // shooterNetId@4（二代 ShooterOffset）
                bool sub = externalCode == 15;
                byte varId = externalCode == 15 ? (byte)1 : (byte)5;
                float limit = externalCode == 15 ? 100000f : Vars.StressLimit;
                bool atFloor = Vars.Apply(varId, sub, v, limit);
                Diag.Tx("<- var" + varId + " netId=" + NetId + " v=" + v.ToString("F1") + " sub=" + sub);
                if (atFloor && externalCode == 15 && !DeadSent) SendUnitDeath();
            }
            // ★ 回发 origin：框架中继永不回发送者，单客户端局所有单位归同一人⇒目标受伤消息被丢⇒打不掉血。
            //   按白名单给 origin 补一份（二代真机证，默认 15）。
            SendToParticular(baseClient, externalCode, data);
            return;   // 服务端消费，不再走中继
        }
        if (externalCode == 18)   // UnitRefund 退兵（入向空载荷）→ 记账
            Controller?.NotifyRefund(OwnerClientId, UnitId);
        // 其余码：中继给除发送者外（框架官方语义）。
        // ⛔ 码 26（UnitResupply 补给命令）⛔ 回发 origin：客户端收 26 无 IsMy 闸→己方单位也 SetRemoteCommand
        //   →Cancel 当前命令＋重激活补给命令→OnActivate 无条件再发 26→无限循环→单位完全卡死
        //   （真机日志 code=26 回声 1710 行/23.7s；官方 s2c 26=0 从不回声）。研究-单位卡死真因.md。
        // ⛔ 码 31-40 是位置/速度补偿同步（非移动命令），码 10/31-40 对己方单位(IsMy=true)直接忽略⇒回声无意义。
        //   移动/攻击命令走码 10(UnitCommand)。单客户端局 SendMessageExcept 无接收者＝与官方逐位一致。
        SendMessageExcept(baseClient, externalCode, data);
    }

    // 判死（二代 SendUnitDeath，A 级：客户端 NetworkUnitComponent cmp 255 → RemoteUnitDeath）
    //   255 载荷 = BitGalaxy{byte deathType=1, int killerNetId, short achId=0}
    private void SendUnitDeath()
    {
        DeadSent = true;
        try
        {
            int killerNetId = 0;
            if (LastShooterNetId > 0 && Instance != null && Instance.Entities.GetById(LastShooterNetId) is UnitEntity)
                killerNetId = LastShooterNetId;   // 查不到填 0＝未知，⛔ 不编
            var bg = new BitGalaxy();
            bg.WriteValue((byte)1);
            bg.WriteValue(killerNetId);
            bg.WriteValue((short)0);
            byte[] payload = bg.Data;
            if (payload.Length != bg.LengthBytes) Array.Resize(ref payload, bg.LengthBytes);
            SendMessage(255, payload);
            Diag.Tx("-> unit death(255) netId=" + NetId + " killer=" + killerNetId);
            Controller?.OnUnitDeath(this, killerNetId);
        }
        catch (Exception ex) { Diag.Err("unit death: " + ex.Message); }
    }
}