using System;

namespace BaProto
{
    /// <summary>
    /// 玩家身份唯一口径（BaGate 与 BaServer 共用）。
    /// A 级依据（归档二代 2026-11-16 真机钉死，重做继承）：
    ///   客户端 NetworkLobbyMessageHandler.OnEnterLobby 用
    ///   LobbyState.TryGetClientById(state, authService.CurrentUser.Id) 找自己，
    ///   找不到 ⇒ 无保护解引用 NRE（真机日志固定点名 .cs:177）。
    ///   ⇒ 服务端写进 LobbyState/ClientInfo 的 Id 必须 == 客户端从 /auth 拿到的 Id。
    /// 口径：两边从同一 token（hail 带的就是 /auth 返回的 t）算同一个 31 位非零 int（FNV-1a）。
    /// </summary>
    public static class PlayerIds
    {
        public static int FromToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return 0;
            uint h = 2166136261u;
            for (int i = 0; i < token.Length; i++)
            {
                h ^= token[i];
                h *= 16777619u;
            }
            int v = (int)(h & 0x7FFFFFFFu);
            return v == 0 ? 1 : v;
        }

        public static bool SelfTest()
        {
            int a = FromToken("local-dev-token");
            int b = FromToken("token-probe");
            return a > 0 && b > 0 && a != b
                && FromToken("local-dev-token") == a
                && FromToken(null) == 0;
        }
    }
}