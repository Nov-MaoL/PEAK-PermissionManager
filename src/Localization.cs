using System;
using System.Collections.Generic;
using UnityEngine;

namespace HostPermission
{
    /// <summary>
    /// 极简多语言表（zh-CN / zh-TW / en）。
    /// 语言设置：auto（跟随游戏）/ zh-CN / zh-TW / en。
    /// </summary>
    internal static class Loc
    {
        private static int _idx; // 0=zh-CN 1=zh-TW 2=en

        private static readonly Dictionary<string, string[]> Table =
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["win.title"] = new[]
                {
                    "PermissionManager - 房主权限管理",
                    "PermissionManager - 房主權限管理",
                    "PermissionManager - Host Permissions",
                },
                ["win.not_in_room"] = new[] { "未进入房间。", "未進入房間。", "Not in a room." },
                ["win.host_only"] = new[]
                {
                    "只有房主能管理权限。",
                    "只有房主能管理權限。",
                    "Only the host can manage permissions.",
                },
                ["win.hint"] = new[]
                {
                    "勾选即时生效；「管理员」一键全开，且该玩家可在自己窗口管理其他人的权限。",
                    "勾選即時生效；「管理員」一鍵全開，且該玩家可在自己視窗管理其他人的權限。",
                    "Toggles apply instantly; Admin grants everything and lets that player manage others' permissions.",
                },
                ["win.admin_hint"] = new[]
                {
                    "你是管理员：可以管理其他玩家的权限。",
                    "你是管理員：可以管理其他玩家的權限。",
                    "You are an admin: you can manage other players' permissions.",
                },
                ["win.close"] = new[]
                {
                    "按 {0} 关闭。",
                    "按 {0} 關閉。",
                    "Press {0} to close.",
                },
                ["btn.admin"] = new[] { "管理员", "管理員", "Admin" },
                ["btn.clear"] = new[] { "清除", "清除", "Clear" },
                ["btn.rebind_key"] = new[] { "修改触发键", "修改觸發鍵", "Change trigger key" },
                ["win.waiting_key"] = new[] { "按下任意键…（Esc 取消）", "按下任意鍵…（Esc 取消）", "Press any key... (Esc cancels)" },
                ["perm.Teleport"] = new[] { "传送", "傳送", "Teleport" },
                ["perm.Status"] = new[] { "状态", "狀態", "Status" },
                ["perm.ItemSpawn"] = new[] { "物品生成", "物品生成", "Item spawn" },
                ["perm.Revive"] = new[] { "复活", "復活", "Revive" },
                ["perm.MobSpawn"] = new[] { "生物生成", "生物生成", "Mob spawn" },
                ["perm.Kick"] = new[] { "踢房", "踢房", "Kick" },
                ["perm.PseudoHost"] = new[] { "伪房主", "偽房主", "Pseudo-host" },
                ["pseudo.host_allow"] = new[]
                {
                    "允许被授权玩家启用伪房主",
                    "允許被授權玩家啟用偽房主",
                    "Allow granted players to use pseudo-host",
                },
                ["pseudo.client_use"] = new[]
                {
                    "启用伪房主（房主授权后默认开启）",
                    "啟用偽房主（房主授權後預設開啟）",
                    "Enable pseudo-host (on by default once granted)",
                },
                ["pseudo.waiting"] = new[]
                {
                    "等待房主授权伪房主权限…",
                    "等待房主授權偽房主權限…",
                    "Waiting for host to grant pseudo-host…",
                },
                ["pseudo.host_disabled"] = new[]
                {
                    "房主未授予伪房主权限",
                    "房主未授予偽房主權限",
                    "Host has not granted pseudo-host",
                },
                ["btn.clean_creatures"] = new[]
                {
                    "清理模组生物",
                    "清理模組生物",
                    "Clean mod creatures",
                },
                ["clean.result"] = new[]
                {
                    "已删除 {0} 个",
                    "已刪除 {0} 個",
                    "Removed {0}",
                },
            };

        internal static void Init(string? setting)
        {
            string s = (setting ?? "").Trim();
            if (s.Length == 0 || s.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                SystemLanguage sl = Application.systemLanguage;
                if (sl == SystemLanguage.ChineseTraditional) _idx = 1;
                else if (sl == SystemLanguage.ChineseSimplified || sl == SystemLanguage.Chinese) _idx = 0;
                else _idx = 2;
                return;
            }

            if (s.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase) || s == "zh-HK") _idx = 1;
            else if (s.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) _idx = 0;
            else _idx = 2;
        }

        internal static string T(string key)
        {
            if (Table.TryGetValue(key, out string[]? row))
                return row[Math.Min(_idx, row.Length - 1)];
            return key;
        }

        internal static string F(string key, params object[] args)
        {
            try { return string.Format(T(key), args); }
            catch { return T(key); }
        }
    }
}
