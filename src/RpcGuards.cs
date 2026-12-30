using System;
using System.Reflection;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;

namespace HostPermission
{
    /// <summary>
    /// 给「游戏原生校验不全 / 完全不校验」的 RPC 补一道权限门。
    /// 做法参考 SummitWatchCN.CursorFix 的 PetrifyRedirectGuard：Harmony 前缀直接挂在 RPC 方法上，
    /// return false 跳过原方法。
    ///
    ///   RPCA_Die / RPCA_SetDead（Character）
    ///   RPC_PetrifyInstantly（CharacterAfflictions）
    ///     —— 有 PhotonMessageInfo：原版只在受害者本机做 sender 校验
    ///        放行：房主 / 本机 / 角色拥有者自己 / 原版「被吃」情形 / 有 Status 权限者；其余跳过
    ///   RPCEndGame（Character，private，无 PhotonMessageInfo）
    ///     —— sender 从 ExecuteRpc 上下文取：只放行房主 / 有管理员（All）权限者
    /// </summary>
    internal static class RpcGuards
    {
        private static MethodInfo? _couldBeEatenBy;

        private static bool CouldBeEatenBy(Photon.Realtime.Player sender)
        {
            try
            {
                if (_couldBeEatenBy == null)
                    _couldBeEatenBy = AccessTools.Method(typeof(Character), "CouldBeEatenBy",
                        new[] { typeof(Photon.Realtime.Player) });
                if (_couldBeEatenBy == null) return false;
                object? result = _couldBeEatenBy.Invoke(null, new object[] { sender });
                return result is bool b && b;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>击杀类 RPC 的放行判定。</summary>
        internal static bool AllowKill(Character? character, PhotonMessageInfo info, string rpc)
        {
            try
            {
                if (!Plugin.Enabled.Value) return true;

                Photon.Realtime.Player? sender = info.Sender;
                if (sender == null) return true;
                if (sender.IsMasterClient || sender.IsLocal) return true;

                PhotonView? view = character?.photonView;
                if (view != null && view.OwnerActorNr == sender.ActorNumber) return true;

                if (CouldBeEatenBy(sender)) return true;
                if (PermissionStore.Has(sender, Perm.Status)) return true;

                Plugin.Log.LogInfo($"[hostpermission] 拦截未授权的 {rpc}（目标 {(character != null ? character.name : "?")}），来自 {sender.NickName} ({sender.UserId})");
                return false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] RpcGuards.AllowKill: " + ex);
                return true;
            }
        }

        /// <summary>RPCEndGame 的放行判定（sender 来自 ExecuteRpc 上下文）。</summary>
        internal static bool AllowEndGame()
        {
            try
            {
                if (!Plugin.Enabled.Value) return true;

                Photon.Realtime.Player? sender = ExecuteRpcRelayPatch.CurrentSender;
                if (sender == null) return true;          // 非 RPC 调用
                if (sender.IsMasterClient) return true;
                if (PermissionStore.Has(sender, Perm.All)) return true;

                Plugin.Log.LogInfo($"[hostpermission] 拦截未授权的 RPCEndGame，来自 {sender.NickName} ({sender.UserId})");
                return false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] RpcGuards.AllowEndGame: " + ex);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(Character), "RPCA_Die")]
    internal static class RpcDieGuardPatch
    {
        private static bool Prefix(Character __instance, PhotonMessageInfo info)
            => RpcGuards.AllowKill(__instance, info, "RPCA_Die");
    }

    [HarmonyPatch(typeof(Character), "RPCA_SetDead")]
    internal static class RpcSetDeadGuardPatch
    {
        private static bool Prefix(Character __instance, PhotonMessageInfo info)
            => RpcGuards.AllowKill(__instance, info, "RPCA_SetDead");
    }

    [HarmonyPatch(typeof(CharacterAfflictions), "RPC_PetrifyInstantly")]
    internal static class RpcPetrifyGuardPatch
    {
        private static bool Prefix(CharacterAfflictions __instance, PhotonMessageInfo info)
            => RpcGuards.AllowKill(__instance?.character, info, "RPC_PetrifyInstantly");
    }

    [HarmonyPatch(typeof(Character), "RPCEndGame")]
    internal static class RpcEndGameGuardPatch
    {
        private static bool Prefix() => RpcGuards.AllowEndGame();
    }
}
