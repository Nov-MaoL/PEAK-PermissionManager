using System;
using System.Collections.Generic;
using System.Reflection;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace HostPermission
{
    /// <summary>
    /// 房主端拦截入站 RPC。
    ///
    /// PUN 的 <c>PhotonNetwork.ExecuteRpc(Hashtable rpcData, Player sender)</c> 在本地
    /// 执行每一条收到的 RPC（本地 RPC 也会走这里，sender 是 LocalPlayer）。
    ///
    /// 规则：
    ///   - 只在「我是房主、发送者不是房主、发送者在授权名单里」时动手；
    ///   - 只处理白名单里「全端都强制校验 <c>info.Sender.IsMasterClient</c>」的 RPC；
    ///   - 把同样的 RPC 用房主自己的身份重播（接收端看到的 Sender 就是 MasterClient，校验通过）；
    ///   - return false 跳过本机原先那条（sender 非房主）的执行。
    ///
    /// 不处理：只有目标本地校验的 RPCA_Die / RPCA_SetDead / StopClimbingRpc（重播会让
    /// 其它客户端执行两次），以及本来就没校验的 RPCEndGame 之类。
    /// </summary>
    [HarmonyPatch]
    internal static class ExecuteRpcRelayPatch
    {
        private const byte KeyViewId = 0;
        private const byte KeyMethodName = 3;
        private const byte KeyParameters = 4;
        private const byte KeyMethodIndex = 5;

        /// <summary>「全端都拒绝非房主」的房主专属 RPC。</summary>
        private static readonly HashSet<string> Whitelist = new HashSet<string>(StringComparer.Ordinal)
        {
            "WarpPlayerRPC",
            "RPC_ApplyStatusesFromFloatArray",
            "RPC_GetKicked",
            "RPC_NewPlayerSpawn",
            "RPC_MiniRunPlayerSpawn",
        };

        /// <summary>当前正在执行的 RPC 的发送者（供没有 PhotonMessageInfo 参数的 RPC 守卫使用）。</summary>
        internal static Photon.Realtime.Player? CurrentSender { get; private set; }

        [HarmonyTargetMethod]
        private static MethodBase? TargetMethod()
            => AccessTools.Method(typeof(PhotonNetwork), "ExecuteRpc",
                new[] { typeof(Hashtable), typeof(Photon.Realtime.Player) });

        private static bool Prefix(Hashtable rpcData, Photon.Realtime.Player sender)
        {
            CurrentSender = sender;
            try
            {
                if (!Plugin.Enabled.Value) return true;
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return true;
                if (sender == null || sender.IsLocal || sender.IsMasterClient) return true;

                if (rpcData == null || !rpcData.ContainsKey(KeyViewId)) return true;

                string? method = GetMethodName(rpcData);
                if (method == null) return true;

                // 游戏原生「物品生成」RPC 本来不需要房主身份（只要发给 MasterClient 就执行）：
                // ItemSpawnerEnhanced -> CharacterItems.SpawnItemInHand -> RPC_SpawnItemInHandMaster
                // PEAK_MENU 物品生成 -> GameUtils.InstantiateAndGrab -> InstantiateAndGrabRPC
                // 在这里按「生成 Spawn」权限把关：未授权 → 拦掉；已授权 → 交给原版房主逻辑照常生成。
                if (IsSpawnGateRpc(method))
                {
                    if (!PermissionStore.Has(sender, Perm.ItemSpawn))
                    {
                        Plugin.Log.LogInfo($"[hostpermission] 拦截未授权的物品生成 {method}，来自 {sender.NickName} ({sender.UserId})");
                        return false;
                    }
                    return true;
                }

                // 状态/传送类无校验 RPC：房主端改前快照 + 反向广播回退（需要 Permission）
                {
                    int viewId0 = (int)rpcData[KeyViewId];
                    object[]? args0 = rpcData.ContainsKey(KeyParameters) ? rpcData[KeyParameters] as object[] : null;
                    if (RpcRevert.TryHandle(viewId0, method, args0, sender)) return false;
                }

                if (!Whitelist.Contains(method)) return true;
                if (!PermissionStore.Has(sender, PermFor(method))) return true;

                int viewId = (int)rpcData[KeyViewId];
                PhotonView? view = PhotonNetwork.GetPhotonView(viewId);
                if (view == null) return true;

                object[]? args = rpcData.ContainsKey(KeyParameters) ? rpcData[KeyParameters] as object[] : null;
                if (!ValidateArgs(method, args)) return true;

                if (!Relay(view, method, args, sender)) return true;

                Plugin.Log.LogInfo($"[hostpermission] 代 {sender.NickName} ({sender.UserId}) 执行 {method} (view={viewId})");
                return false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] 代执行异常: " + ex);
                return true;
            }
        }

        private static void Postfix()
        {
            CurrentSender = null;
        }

        /// <summary>
        /// 重播。接收目标按各 RPC 原版用法区分：
        ///   WarpPlayerRPC / RPC_ApplyStatusesFromFloatArray → 全房（RpcTarget.All）
        ///   RPC_GetKicked                                  → 该 PhotonView 的 Owner（被踢的人）
        ///   RPC_NewPlayerSpawn / RPC_MiniRunPlayerSpawn    → 发起者本人（给自己复活/重生）
        /// </summary>
        private static bool Relay(PhotonView view, string method, object[]? args, Photon.Realtime.Player sender)
        {
            switch (method)
            {
                case "RPC_GetKicked":
                {
                    Photon.Realtime.Player? owner = view.Owner;
                    if (owner == null) return false;
                    if (args == null || args.Length == 0) view.RPC(method, owner);
                    else view.RPC(method, owner, args);
                    return true;
                }
                case "RPC_NewPlayerSpawn":
                case "RPC_MiniRunPlayerSpawn":
                {
                    if (args == null || args.Length == 0) view.RPC(method, sender);
                    else view.RPC(method, sender, args);
                    return true;
                }
                default:
                {
                    if (args == null || args.Length == 0) view.RPC(method, RpcTarget.All);
                    else view.RPC(method, RpcTarget.All, args);
                    return true;
                }
            }
        }

        private static bool IsSpawnGateRpc(string method)
            => method == "RPC_SpawnItemInHandMaster" || method == "InstantiateAndGrabRPC";

        private static Perm PermFor(string method)
        {
            switch (method)
            {
                case "WarpPlayerRPC": return Perm.Teleport;
                case "RPC_ApplyStatusesFromFloatArray": return Perm.Status;
                case "RPC_GetKicked": return Perm.Kick;
                default: return Perm.Revive; // RPC_NewPlayerSpawn / RPC_MiniRunPlayerSpawn
            }
        }

        private static string? GetMethodName(Hashtable data)
        {
            if (data.ContainsKey(KeyMethodIndex))
            {
                int index = (byte)data[KeyMethodIndex];
                List<string>? list = PhotonNetwork.PhotonServerSettings?.RpcList;
                if (list == null || index < 0 || index >= list.Count) return null;
                return list[index];
            }

            return data.ContainsKey(KeyMethodName) ? data[KeyMethodName] as string : null;
        }

        private static bool ValidateArgs(string method, object[]? args)
        {
            switch (method)
            {
                case "WarpPlayerRPC":
                    return args != null && args.Length == 2 && args[0] is Vector3 v && Fin(v) && args[1] is bool;

                case "RPC_ApplyStatusesFromFloatArray":
                    if (args == null || args.Length != 1 || args[0] is not float[] values) return false;
                    if (values.Length > CharacterAfflictions.NumStatusTypes) return false;
                    for (int i = 0; i < values.Length; i++)
                    {
                        if (float.IsNaN(values[i]) || float.IsInfinity(values[i])) return false;
                    }
                    return true;

                case "RPC_GetKicked":
                    return args == null || args.Length == 0;

                case "RPC_NewPlayerSpawn":
                    return args != null && args.Length == 3 && args[1] is bool;

                case "RPC_MiniRunPlayerSpawn":
                    return args != null && args.Length == 1;

                default:
                    return false;
            }
        }

        private static bool Fin(Vector3 v)
            => !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z)
               && !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && !float.IsInfinity(v.z);
    }
}
