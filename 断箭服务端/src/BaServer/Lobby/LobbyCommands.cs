using System;
using System.Collections.Generic;
using GalaxyCoreCommon;
using GalaxyCoreServer;
using NetworkCommon.Enums;
using NetworkCommon.Messages.Clients;
using NetworkCommon.Messages.Game;
using NetworkCommon.Messages.Lobby;
using BaProto.Generated;

namespace BaServer.Lobby;

// 大厅命令层：一条客户端命令 = 一个处理函数（表是唯一清单）。
// 回声策略与重编码口径全来自二代真机/抓包 A 级读数（BaHost.Lobby.cs 继承，重做干净重写）：
//   ⛔ 18/19/23/25/29/30/31 绝不回推（19 回推客户端拿 Difficulty-1 越界崩）
//   16/21/24 回推（24 重编码补 botId：上行 5B → 下行 11B）
//   22 重编码 int clientId+byte team+byte slot（裁决结果，非请求值）
//   20 重编码必须补 Ids（客户端 IsNullOrEmpty(Ids) 整条 return）
//   152(10=Launching) → 发 150 给全员（房主点开始的真实触发）
//   70 ClientId=发送者；27 改写房型+合并权威设置；28 必须落库；三者广播含发送者
public static class LobbyCommands
{
    public static void Handle(Host host, byte code, byte[] data, BaseClient client)
    {
        try
        {
            // 多厅（2026-12-01）：解析发送者会话；座位绝对，入站不翻译。
            var sess = host.SessionOf(client.Id);
            if (sess == null) { Diag.Info("lobby cmd " + code + " from sessionless client " + client.Id + " (dropped)"); return; }
            switch (code)
            {
                case MsgCodes.ClientChangeDeck: Deck(host, data, client); return;
                case MsgCodes.LobbyOptions: Options(host, data, client); return;
                case MsgCodes.LobbyScenarioMeta: Meta(host, data, client); return;
                case MsgCodes.LobbyClientChangeSlot: ChangeSlot(host, data, client); return;
                case MsgCodes.LobbyClientStatus: ClientStatus(host, data, client); return;
                case MsgCodes.RoomChangedStatus: LobbyStatus(host, data, client); return;
                case MsgCodes.LobbyClientSpectatorMode: Spectator(host, data, client); return;
                case MsgCodes.LobbyScenarioDifficulty: Difficulty(host, data, client); return;
                case MsgCodes.LobbyChangeTeamCountriesFilter: Countries(host, data, client); return;
                case MsgCodes.LobbyScenarioPublicOptions: PublicOption(host, data, client); return;
                case MsgCodes.LobbyKickClient: Kick(host, data, client); return;
                case MsgCodes.LobbyFightFormat: host.LobbyFor(client.Id).State.Options.FightFormat = new BitGalaxy(data).ReadByte(); return;
                case MsgCodes.LobbySpectatorJoinTeamChats: host.LobbyFor(client.Id).State.Options.SpectatorJoinTeamChats = data != null && data.Length > 0 && data[0] != 0; return;
                case MsgCodes.LobbyChangeVisibility: host.LobbyFor(client.Id).State.Options.IsPrivate = data != null && data.Length > 0 && data[0] != 0; return;
                case MsgCodes.LobbyChangeMirrorMatch: host.LobbyFor(client.Id).State.Options.AllowMirrorMatch = data != null && data.Length > 0 && data[0] != 0; return;
                case MsgCodes.LobbyChangeSlotStatus: SlotStatus(host, data, client); return;
                case MsgCodes.LobbyScenarioHash: Diag.Info("29 scenario hash (log only) len=" + (data?.Length ?? 0)); return;
                default: Diag.Info("lobby: unhandled code=" + code + " len=" + (data?.Length ?? 0)); return;
            }
        }
        catch (Exception ex) { Diag.Warn("lobby cmd " + code + " decode fail (dropped): " + ex.Message); }
    }

    private static void Deck(Host host, byte[] data, BaseClient client)
    {
        if (data == null || data.Length == 0) { Diag.Info("70 empty (ignored, keep null until real deck)"); return; }
        var sd = BaseMessage.Deserialize<ClientShortDeck>(data);
        if (sd == null) { Diag.Warn("70 deserialize null (dropped)"); return; }
        sd.ClientId = client.Id;   // ★ 用发这条消息的人（非房主）
        var c = host.FindClient(client.Id);
        if (c != null) c.ShortDeck = sd;
        // ★ 2026-12-04（读当前版 ISIL 后定的口径）：⛔ 既不改写卡组元组，也不借 70 改队伍国家。
        //   依据①：官方抓包（conn1-lobbyroom 20261204）里 c2s 70 与 s2c 70 **除 ClientId 外逐字节相同**
        //          （`10 02 18 04 20 05 28 …` → `08 f9 48 10 02 18 04 20 05 28 …`）⇒ 官方从不做国家钳制。
        //   依据②：客户端 `TeamPanelPlayerInfo.SetDeckInfo` 判的是「这张卡在不在允许集里」；
        //          把 Country 换成队伍国家而 Spec/Hash 仍是原卡，客户端本地就**反查不到任何一张卡** ⇒ 回落默认卡组。
        //   队伍国家只由 21（房主设定）决定；BA_LEGACY_DECK_CLAMP=1 可退回旧行为做 A/B。
        bool clamp = Environment.GetEnvironmentVariable("BA_LEGACY_DECK_CLAMP") == "1";
        if (c != null && host.LobbyFor(client.Id)?.State?.Teams != null
            && host.LobbyFor(client.Id).State.Teams.TryGetValue(c.Team, out var team))
        {
            if (clamp)
            {
                Country[] pool = null;
                if (host.LobbyFor(client.Id).State.Options.AllowedCountries != null)
                    host.LobbyFor(client.Id).State.Options.AllowedCountries.TryGetValue(c.Team, out pool);
                Country tc;
                if (c.Id == host.LobbyFor(client.Id).State.HostId)
                {
                    tc = sd.Country != Country.Random ? sd.Country : (pool != null && pool.Length > 0 ? pool[0] : Country.Russia);
                    ApplyTeamCountry(host, client, c.Team, tc);
                }
                else
                {
                    tc = (pool != null && pool.Length > 0) ? pool[0] : sd.Country;
                    if (sd.Country != tc) sd.Country = tc;
                }
                if (team.Clients != null && team.Clients.TryGetValue(c.Id, out var ci0)) { ci0.ShortDeck = sd; ci0.Country = tc; }
                if (c.Slot >= 0 && c.Slot < team.Slots.Length) { team.Slots[c.Slot].ClientShortDeck = sd; team.Slots[c.Slot].Country = tc; }
            }
            else
            {
                if (team.Clients != null && team.Clients.TryGetValue(c.Id, out var ci)) ci.ShortDeck = sd;   // 原样存
                if (c.Slot >= 0 && c.Slot < team.Slots.Length) team.Slots[c.Slot].ClientShortDeck = sd;      // 原样存
            }
        }
        host.SyncSession(host.SessionOf(client.Id));
        // ★ 2026-12-04 对齐官方：官方抓包（当前版本）里 4 条 c2s 70 → 3 条 s2c 70 **发回给发送者**
        //   （s2c 带 ClientId=285458）。我们上一版删掉了回声，与官方不一致 ⇒ 恢复包含发送者。
        host.BroadcastLobby(host.SessionOf(client.Id), MsgCodes.ClientChangeDeck, sd.Serialize());
        Diag.Info("70 deck stored client=" + sd.ClientId + " country=" + sd.Country + "（只存不校验，永不发 72）");
    }

    private static void Options(Host host, byte[] data, BaseClient client)
    {
        var opt = BaseMessage.Deserialize<LobbyOptions>(data);
        if (opt == null) return;
        // 客户端 27 里的 LobbyType 是建房旧值 ⇒ 必须改写回 hail 房型（否则 IsSkirmishLobby 翻假）
        opt.LobbyType = (LobbyType)host.LobbyTypeByte;
        var cur = host.LobbyFor(client.Id).State.Options;
        if (cur != null)
        {
            opt.Difficulty = cur.Difficulty;
            opt.IsPrivate = cur.IsPrivate;
            opt.AllowMirrorMatch = cur.AllowMirrorMatch;
            opt.FightFormat = cur.FightFormat;
            opt.SpectatorJoinTeamChats = cur.SpectatorJoinTeamChats;
            if (cur.AllowedCountries != null) opt.AllowedCountries = cur.AllowedCountries;
        }
        if (opt.Map == null || string.IsNullOrEmpty(opt.Map.Name) || opt.Map.Name == "local")
        {
            var auth = host.LobbyFor(client.Id).State.ScenarioMeta?.Map;
            if (auth != null && !string.IsNullOrEmpty(auth.Name)) opt.Map = auth;
        }
        // uid 51 = ui_lobby_Timer（分钟）→ 本局时长
        if (opt.ScenarioPublicOptions != null && opt.ScenarioPublicOptions.TryGetValue(51, out var t) && t != null && t.Value > 0)
            host.LobbyTimerMinutes = t.Value;
        host.LobbyFor(client.Id).State.Options = opt;
        host.SyncSession(host.SessionOf(client.Id));
        // ★ 2026-12-04 对齐官方：官方当前版本对 27 是**原样回声 79 B**（不发我们拼的 106 B 合并版）。
        //   合并后的 opt 只用于服务端状态（opt 已在上面写进 State），对外发原始字节。
        host.BroadcastLobby(host.SessionOf(client.Id), MsgCodes.LobbyOptions, data);
        Diag.Info("27 options merged lobbyType=" + opt.LobbyType + " map=" + opt.Map?.Name);
    }

    private static void Meta(Host host, byte[] data, BaseClient client)
    {
        var sm = BaseMessage.Deserialize<ScenarioMeta>(data);
        if (sm == null) return;
        if (sm.Map == null || string.IsNullOrEmpty(sm.Map.Name) || sm.Map.Name == "local")
        {
            var cur = host.LobbyFor(client.Id).State.Options?.Map;
            if (cur != null && cur.Name != "local") sm.Map = cur;
        }
        host.LobbyFor(client.Id).State.ScenarioMeta = sm;   // ★ 必须落库（202 用它，否则国旗/预设乱）
        if (sm.Map != null) host.LobbyFor(client.Id).State.Options.Map = sm.Map;
                host.ApplyScenarioMeta(host.LobbyFor(client.Id), sm);
host.SyncSession(host.SessionOf(client.Id));
        // ★ 2026-12-04：28 **直传原始字节**（官方口径=原样转达）。
        //   原来走「反序列化→再序列化」：ScenarioMeta.Slots 是 Dictionary，protobuf-net 重编码
        //   不保证与原文逐字节一致（顺序/长度前缀都可能变）。客户端按 28 重建场景状态，
        //   任何差异都可能让它算出的可用卡组/槽位与本地场景文件对不上（症状：选完卡组弹回默认）。
        byte[] reser = sm.Serialize();
        host.BroadcastLobby(host.SessionOf(client.Id), MsgCodes.LobbyScenarioMeta, data);
        Diag.Info("28 relay=raw(" + (data?.Length ?? 0) + "B) 再序列化长度=" + (reser?.Length ?? 0)
                  + "（相同=无损；不同=旧口径会改动字节） name=" + sm.Name + " map=" + sm.Map?.Name);
    }

    private static void ChangeSlot(Host host, byte[] data, BaseClient client)
    {
        var c = host.FindClient(client.Id);
        if (c == null || data == null || data.Length == 0) return;
        var bg = new BitGalaxy(data);
        byte team = bg.ReadByte();
        byte slot = bg.ReadByte();
        var seat = host.LobbyFor(client.Id).MoveHuman(c.Id, c.Name, (TeamSide)team, slot);
        c.Team = seat.team; c.Slot = seat.slot;
        // 防御不变量：坐进参战队=参战（清观战标记）。否则残留 SpectatorMode≠255 会让 AllLoaded 排除
        //   唯一参战者→players=0 死锁。官方 22 接收端不触 SpectatorMode（isil 实读），此为服务端自保口径。
        if (seat.team == TeamSide.Alpha || seat.team == TeamSide.Bravo)
        {
            c.SpectatorMode = TeamSide.NotDefined;
            var ci = host.LobbyFor(client.Id).FindHuman(c.Id);
            if (ci != null) ci.SpectatorMode = TeamSide.NotDefined;
        }
        host.SyncSession(host.SessionOf(client.Id));
        // 重编码：int clientId + byte team + byte slot（裁决结果）
        var w = new BitGalaxy();
        w.WriteValue(client.Id);
        w.WriteValue((byte)seat.team);
        w.WriteValue((byte)seat.slot);
        byte[] enc = w.Data;
        if (enc.Length != w.LengthBytes) Array.Resize(ref enc, w.LengthBytes);
        host.BroadcastLobby(host.SessionOf(client.Id), MsgCodes.LobbyClientChangeSlot, enc);
        Diag.Info("22 slot request " + team + "/" + slot + " => " + seat.team + "[" + seat.slot + "]");
    }

    private static void ClientStatus(Host host, byte[] data, BaseClient client)
    {
        var csd = BaseMessage.Deserialize<ClientsStatusData>(data);
        byte st = (byte)(csd?.Status ?? ClientLobbyStatus.NotReady);
        var c = host.FindClient(client.Id);
        if (c != null) c.Ready = st == (byte)ClientLobbyStatus.Ready;
        var applied = host.LobbyFor(client.Id).SetReady(client.Id, st);
        host.SyncSession(host.SessionOf(client.Id));
        var outData = new ClientsStatusData { Ids = new[] { client.Id }, Status = applied }.Serialize();
        host.BroadcastLobby(host.SessionOf(client.Id), MsgCodes.LobbyClientStatus, outData);
        Diag.Info("20 status=" + st + " applied=" + (int)applied);
    }

    private static void LobbyStatus(Host host, byte[] data, BaseClient client)
    {
        byte st = data != null && data.Length > 0 ? data[0] : (byte)NetworkCommon.Enums.LobbyStatus.Pending;
        Diag.Info("152 lobby-status=" + st + (st == 10 ? " (Launching => 150)" : ""));
        if (st == (byte)NetworkCommon.Enums.LobbyStatus.Launching)
        {
            host.WriteMatchFile(host.SessionOf(client.Id));
            host.Send150ToAll(host.SessionOf(client.Id));
        }
        host.SyncSession(host.SessionOf(client.Id));
        host.BroadcastLobby(host.SessionOf(client.Id), MsgCodes.RoomChangedStatus, data);
    }

    // ★ 16 官方语义（isil_1216 NetworkLobbyMessageHandler.OnClientChangeSpectatorMode，A 级）：
    //   ReadInt(cid)+ReadByte(side) → LobbyState.TryGetClientById(cid) → ci.SpectatorMode=side → 事件。
    //   ⛔ 目标是 payload 里的 cid（房主可对任意玩家设观战），⛔ 不是发送者；⛔ 不移队/不动槽。
    //   旧实现 FindClient(client.Id)+MoveHuman 把房主自己移进 Spectators 队 ⇒ 04_25 真机全员卡场景
    //   （match.bin 实读 host Team=100；AllLoaded players=0 永不切 Battle）。probe-spec 正控红→绿。
    private static void Spectator(Host host, byte[] data, BaseClient client)
    {
        if (data == null || data.Length == 0) return;
        var bg = new BitGalaxy(data);
        int cid = bg.ReadInt();
        int side = bg.ReadInt();
        var c = host.FindClient(cid);
        if (c == null) { Diag.Info("16 spectator-mode target not found cid=" + cid + " (ignored)"); return; }
        c.SpectatorMode = (TeamSide)side;
        var ci = host.LobbyFor(client.Id).FindHuman(cid);
        if (ci != null) ci.SpectatorMode = (TeamSide)side;
        host.SyncSession(host.SessionOf(client.Id));
        host.BroadcastLobby(host.SessionOf(client.Id), MsgCodes.LobbyClientSpectatorMode, data);   // 原样回声（官方接收端按 cid 应用）
        Diag.Info("16 spectator-mode cid=" + cid + " side=" + side + " by=" + client.Id + " (field only, no team move)");
    }

    private static void Difficulty(Host host, byte[] data, BaseClient client)
    {
        // 有效域 1..3（客户端 Difficulty-1 当列表下标，0 崩）；⛔ 不回推
        byte d = new BitGalaxy(data).ReadByte();
        host.LobbyFor(client.Id).State.Options.Difficulty = (byte)Math.Max(1, Math.Min(3, (int)d));
        host.SyncSession(host.SessionOf(client.Id));
        Diag.Info("19 difficulty clamped -> " + host.LobbyFor(client.Id).State.Options.Difficulty + " (no echo)");
    }

    // ★ 统一国家变更：写Options/队/槽/所有ClientInfo.Country，广播21＋重推205刷新卡旗（卡旗读ClientInfo.Country，不刷就停旧值）。
    private static void ApplyTeamCountry(Host host, BaseClient client, TeamSide team, Country tc)
    {
        var st = host.LobbyFor(client.Id).State;
        if (st.Options.AllowedCountries == null) st.Options.AllowedCountries = new Dictionary<TeamSide, Country[]>();
        st.Options.AllowedCountries[team] = new[] { tc };
        if (st.Teams.TryGetValue(team, out var t))
        {
            t.Country = tc;
            foreach (var s in t.Slots) s.Country = tc;
            if (t.Clients != null)
                foreach (var ci in t.Clients.Values)
                {
                    ci.Country = tc;
                    host.BroadcastLobby(host.SessionOf(client.Id), 205, ci.Serialize());   // IncomingClient=205 刷新卡旗
                }
        }
        host.LobbyFor(client.Id).StampAllowedCountries();
        host.SyncSession(host.SessionOf(client.Id));
        host.BroadcastLobby(host.SessionOf(client.Id), MsgCodes.LobbyChangeTeamCountriesFilter,
            new LobbyTeamCountriesFilter { TeamSide = team, Countries = new[] { tc } }.Serialize());
    }

    private static void Countries(Host host, byte[] data, BaseClient client)
    {
        if (data == null || data.Length < 2) return;
        var f = BaseMessage.Deserialize<LobbyTeamCountriesFilter>(data);
        if (f == null) return;
        // ★ 只有房主能设定队伍国家；客机被限制，发21忽略
        if (client.Id != host.LobbyFor(client.Id)?.State?.HostId) { Diag.Info("21 ignored (non-host)"); return; }
        var pool = f.Countries ?? Array.Empty<Country>();
        if (pool.Length > 0) ApplyTeamCountry(host, client, f.TeamSide, pool[0]);
        Diag.Info("21 countries team=" + f.TeamSide + " pool=[" + string.Join(",", pool) + "]");
    }

    private static void PublicOption(Host host, byte[] data, BaseClient client)
    {
        var po = BaseMessage.Deserialize<LobbyScenarioPublicOption>(data);
        if (po == null) return;
        if (host.LobbyFor(client.Id).State.Options.ScenarioPublicOptions == null)
            host.LobbyFor(client.Id).State.Options.ScenarioPublicOptions = new Dictionary<int, LobbyScenarioPublicOption>();
        host.LobbyFor(client.Id).State.Options.ScenarioPublicOptions[po.Uid] = po;
        host.SyncSession(host.SessionOf(client.Id));
        Diag.Info("18 public-option uid=" + po.Uid + " value=" + po.Value + " (no echo)");
    }

    private static void Kick(Host host, byte[] data, BaseClient client)
    {
        if (data == null || data.Length < 4) return;
        int id = BitConverter.ToInt32(data, 0);
        var victim = host.FindClient(id);
        if (victim != null) host.RemoveClient(victim);
        Diag.Info("26 kick client=" + id + " found=" + (victim != null));
    }

    private static void SlotStatus(Host host, byte[] data, BaseClient client)
    {
        if (data == null || data.Length < 5) return;
        var bg = new BitGalaxy(data);
        byte team = bg.ReadByte(), slot = bg.ReadByte(), status = bg.ReadByte(), preset = bg.ReadByte(), nameIdx = bg.ReadByte();
        var side = (TeamSide)team;
        bool humanHere = false;
        foreach (var c in host.SessionOf(client.Id).Roster) if (c.Team == side && c.Slot == slot) humanHere = true;
        int botId = 0;
        if (status == (byte)LobbySlotStatus.OccupiedByBot)
        {
            if (humanHere) { Diag.Info("24 ignored: human at " + side + "[" + slot + "]"); return; }   // ⛔ AI 不许覆盖真人
            int metaId = MetaBotId(host.LobbyFor(client.Id).State, side, slot);
            var bot = host.Bots.Find(b => b.Team == side && b.Slot == slot);
            if (bot == null) { bot = new BaBot { Team = side, Slot = slot, BotId = metaId > 0 ? metaId : host.NextBotId() }; host.Bots.Add(bot); }
            else if (metaId > 0) bot.BotId = metaId;
            bot.Preset = preset; bot.NameIdx = nameIdx;
            botId = bot.BotId;
            host.LobbyFor(client.Id).SetSlot(side, slot, LobbySlotStatus.OccupiedByBot, preset, nameIdx, botId);
        }
        else if (status == (byte)LobbySlotStatus.Free)
        {
            host.Bots.RemoveAll(b => b.Team == side && b.Slot == slot);
            host.LobbyFor(client.Id).SetSlot(side, slot, LobbySlotStatus.Free, 0, 0, 0);
        }
        else if (status == (byte)LobbySlotStatus.Locked)
        {
            // ★ 允许锁任意槽（含本队最后一格）：客户端允许发（真机 6 次点击），全 AI 队是合法配置。
            //   二代 J6「per-team 最后可玩槽守卫」过度——2026-11-27 02:07 真机用户被拒 6 次点名。
            //   房间仍可加入 Alpha/候补；房主配置自由，⛔ 不替用户做决定。
            host.LobbyFor(client.Id).SetSlot(side, slot, LobbySlotStatus.Locked, 0, 0, 0);
        }
        host.SyncSession(host.SessionOf(client.Id));
        // 下行 11B：team slot status botId(int32 LE) preset nameIdx 00 00（官方抓包形状）
        byte[] enc = new byte[11];
        enc[0] = team; enc[1] = slot; enc[2] = status;
        BitConverter.GetBytes(botId).CopyTo(enc, 3);
        enc[7] = preset; enc[8] = nameIdx;
        host.BroadcastLobby(host.SessionOf(client.Id), MsgCodes.LobbyChangeSlotStatus, enc);
        Diag.Info("24 slot-status " + side + "[" + slot + "]=" + status + " botId=" + botId);
    }

    // 24 下行的 botId：官方抓包里它是**场景 meta 声明的 BotId**（conn1/lobbyroom 抓包 43.733：
    // Alpha[1]=3、Alpha[2]=10、Alpha[3]=11、Alpha[4]=12、Bravo[0]=5…，与 28 的 Slots[side][slot].BotId
    // 逐槽相同），不是自增计数器。我们原来用 NextBotId()（1001+），客户端按 meta 值校验 ⇒ 立刻重发 24
    // （真机 11:16:34–41：每 ~0.7s 一轮 70 + 4×24，同期客户端每 ~0.5s 打一次 US_DEFAULT_DECK）。
    // 没有 meta 声明（未发 28 的纯手点 AI）时回退计数器。
    internal static int MetaBotId(LobbyState st, TeamSide side, int slot)
    {
        var meta = st?.ScenarioMeta;
        if (meta?.Slots == null) return 0;
        if (!meta.Slots.TryGetValue(side, out var list) || list == null) return 0;
        if (slot < 0 || slot >= list.Count) return 0;
        var ms = list[slot];
        return ms != null && ms.IsBot && ms.BotId > 0 ? ms.BotId : 0;
    }
}