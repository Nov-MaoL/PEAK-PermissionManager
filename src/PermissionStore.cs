using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using Photon.Pun;
using Photon.Realtime;
using RPlayer = Photon.Realtime.Player;

namespace HostPermission
{
    /// <summary>可单独授予的权限位。</summary>
    [Flags]
    internal enum Perm
    {
        None = 0,
        /// <summary>传送类：PEAK_MENU 193、WarpPlayerRPC 代播等。</summary>
        Teleport = 1 << 0,
        /// <summary>状态类：PEAK_MENU 194、RPC_ApplyStatusesFromFloatArray 代播等。</summary>
        Status = 1 << 1,
        /// <summary>物品生成：物品 RPC 代播、Skygear 生成伞等。</summary>
        ItemSpawn = 1 << 2,
        /// <summary>复活（已从 UI 移除：没装本模组的客户端照样能复活，无法真正限制）。保留位以兼容旧名单。</summary>
        Revive = 1 << 3,
        /// <summary>生物生成（已从 UI 移除：该限制只对装了本模组的端生效，无法真正限制）。保留位以兼容旧名单。</summary>
        MobSpawn = 1 << 4,
        /// <summary>踢人：RPC_GetKicked 等。</summary>
        Kick = 1 << 5,
        /// <summary>伪房主：允许该玩家在本机把 IsMasterClient 伪装成 true（单独授予，需客户端已握手）。</summary>
        PseudoHost = 1 << 6,
        All = Teleport | Status | ItemSpawn | Kick | PseudoHost,
        /// <summary>没有配置过的玩家的默认权限（物品生成）。</summary>
        Default = ItemSpawn,
    }

    /// <summary>
    /// 授权名单 —— 只存在房主本地，按 SteamID64（Player.UserId）保存，跨房间/重启保留。
    /// 文件格式：每行 `SteamID=Teleport,Status,...`；旧版的纯 SteamID 行按管理员（All）读入。
    /// 没有出现在文件里的玩家使用 DefaultPerm。
    /// </summary>
    internal static class PermissionStore
    {
        internal static readonly Perm[] AllFlags =
        {
            Perm.Teleport, Perm.Status, Perm.ItemSpawn, Perm.Kick, Perm.PseudoHost,
        };

        private static Perm _defaultPerm = Perm.ItemSpawn;

        /// <summary>没有单独配置过的玩家默认拥有的权限（由配置文件 DefaultPermissions 决定）。</summary>
        internal static Perm DefaultPerm => _defaultPerm;

        /// <summary>从配置文本解析默认权限（逗号分隔：Teleport,Status,ItemSpawn,Kick,PseudoHost；None=全关）。</summary>
        internal static void ApplyDefaultFromConfig(string? text)
        {
            Perm flags = Perm.None;
            string t = (text ?? "").Trim();
            if (t.Length > 0)
            {
                foreach (string part in t.Split(','))
                {
                    string name = part.Trim();
                    if (name.Length == 0) continue;
                    if (string.Equals(name, "None", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(name, "All", StringComparison.OrdinalIgnoreCase)) { flags |= Perm.All; continue; }
                    if (Enum.TryParse<Perm>(name, true, out Perm f)) flags |= f & Perm.All;
                }
            }
            if (flags != _defaultPerm)
            {
                _defaultPerm = flags;
                Plugin.Log.LogInfo($"[hostpermission] 默认权限 = {FormatFlags(flags)}。");
            }
        }

        private static readonly Dictionary<string, Perm> Map = new Dictionary<string, Perm>(StringComparer.Ordinal);
        private static string? _path;

        internal static void Load()
        {
            try
            {
                _path = Path.Combine(Paths.ConfigPath, "meow.hostpermission.ids");
                Map.Clear();
                if (!File.Exists(_path))
                    return;

                foreach (string raw in File.ReadAllLines(_path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                        continue;

                    int eq = line.IndexOf('=');
                    if (eq < 0)
                    {
                        // 旧格式：纯 SteamID = 管理员
                        Map[line] = Perm.All;
                        continue;
                    }

                    string id = line.Substring(0, eq).Trim();
                    if (id.Length == 0) continue;
                    Perm flags = ParseFlags(line.Substring(eq + 1));
                    if (flags != DefaultPerm) Map[id] = flags;
                }

                Plugin.Log.LogInfo($"[hostpermission] 已载入 {Map.Count} 个授权账号。");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] 读取授权名单失败: " + ex);
            }
        }

        private static Perm ParseFlags(string text)
        {
            Perm flags = Perm.None;
            foreach (string part in text.Split(','))
            {
                string name = part.Trim();
                if (name.Length == 0) continue;
                if (string.Equals(name, "All", StringComparison.OrdinalIgnoreCase)) flags |= Perm.All;
                else if (Enum.TryParse<Perm>(name, true, out Perm f)) flags |= f;
            }
            return flags;
        }

        /// <summary>权限位的名字（不能用 ToString：Default 与 ItemSpawn 同值，ToString 会给出 "Default"）。</summary>
        internal static string NameOf(Perm flag)
        {
            switch (flag)
            {
                case Perm.Teleport: return "Teleport";
                case Perm.Status: return "Status";
                case Perm.ItemSpawn: return "ItemSpawn";
                case Perm.Revive: return "Revive";
                case Perm.MobSpawn: return "MobSpawn";
                case Perm.Kick: return "Kick";
                case Perm.PseudoHost: return "PseudoHost";
                default: return flag.ToString();
            }
        }
        internal static string FormatFlags(Perm flags)
        {
            if (flags == Perm.All) return "All";
            if (flags == Perm.None) return "None";
            var names = new List<string>();
            for (int i = 0; i < AllFlags.Length; i++)
            {
                if ((flags & AllFlags[i]) == AllFlags[i]) names.Add(NameOf(AllFlags[i]));
            }
            return string.Join(",", names);
        }

        private static void Save()
        {
            try
            {
                if (_path == null) return;
                var lines = new List<string>();
                foreach (var kv in Map)
                {
                    if (kv.Value != DefaultPerm)
                        lines.Add(kv.Key + "=" + FormatFlags(kv.Value));
                }
                lines.Sort(StringComparer.Ordinal);
                File.WriteAllLines(_path, lines);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] 保存授权名单失败: " + ex);
            }
        }

        /// <summary>该玩家当前生效的权限（未配置 → DefaultPerm）。</summary>
        internal static Perm Get(RPlayer? player)
            => player != null && !string.IsNullOrEmpty(player.UserId) ? Get(player.UserId) : DefaultPerm;

        internal static Perm Get(string? userId)
            => !string.IsNullOrEmpty(userId) && Map.TryGetValue(userId!, out Perm f) ? f : DefaultPerm;

        /// <summary>该玩家是否拥有指定权限（可传单个位或组合位，组合要求全部满足）。</summary>
        internal static bool Has(RPlayer? player, Perm perm)
            => (Get(player) & perm) == perm && perm != Perm.None;

        internal static bool Has(string? userId, Perm perm)
            => (Get(userId) & perm) == perm && perm != Perm.None;

        /// <summary>按 actor 查权限（房主端当前房间）。</summary>
        internal static bool HasActor(int actor, Perm perm)
        {
            Photon.Realtime.Player? p = PhotonNetwork.CurrentRoom?.GetPlayer(actor);
            return (Get(p) & perm) == perm && perm != Perm.None;
        }

        /// <summary>是否拥有默认之外的权限。</summary>
        internal static bool HasElevated(RPlayer? player) => (Get(player) & ~DefaultPerm) != Perm.None;

        internal static bool HasElevated(string? userId) => (Get(userId) & ~DefaultPerm) != Perm.None;

        /// <summary>兼容旧调用：是否拥有默认之外的权限。</summary>
        internal static bool IsGranted(RPlayer? player) => HasElevated(player);

        internal static bool IsGranted(string? userId) => HasElevated(userId);

        internal static void Set(RPlayer player, Perm flags)
        {
            if (string.IsNullOrEmpty(player.UserId)) return;
            string id = player.UserId;

            if (flags == DefaultPerm)
            {
                if (!Map.Remove(id)) return;
            }
            else
            {
                if (Map.TryGetValue(id, out Perm old) && old == flags) return;
                Map[id] = flags;
            }

            Save();
            PseudoHost.PublishGrant();
            Plugin.Log.LogInfo(flags == DefaultPerm
                ? $"[hostpermission] {player.NickName} ({id}) 权限重置为默认（{FormatFlags(DefaultPerm)}）。"
                : $"[hostpermission] 设置 {player.NickName} ({id}) 权限 = {FormatFlags(flags)}。");
        }

        /// <summary>翻转某一个权限位。</summary>
        internal static void Toggle(RPlayer player, Perm flag)
        {
            Perm cur = Get(player);
            Perm next = (cur & flag) == flag ? cur & ~flag : cur | flag;
            Set(player, next);
        }

        internal static void Grant(RPlayer player) => Set(player, Perm.All);

        internal static void Revoke(RPlayer player) => Set(player, DefaultPerm);
    }
}
