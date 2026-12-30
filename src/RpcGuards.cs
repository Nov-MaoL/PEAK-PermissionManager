using System;
using System.Reflection;
using HarmonyLib;
using Peak;
using Photon.Pun;
using Photon.Realtime;
using Zorro.Core;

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
    ///   RPCEndGame / RPCEndGame_ForceWin（Character，private，无 PhotonMessageInfo）
    ///     —— sender 从 ExecuteRpc 上下文取：
    ///        放行：房主 / 有管理员（All）权限者 / 正常结算（参考 SummitWatchCN.CursorFix.EndGameRpcGuard）：
    ///        发起角色在结算点（山顶/传送门/最后进度点附近）、迷你局、或天底（inNadir）段。
    ///        不把「全员阵亡」当放行条件（恶意玩家可先杀光再发结算）。
    ///   RPCA_PassOut / RPCA_Zombify（Character，无 PhotonMessageInfo）
    ///     —— 参考本地 SummitWatchCN.Blacklist 反作弊 watchlist 的同类 RPC：只拦截，不做拉黑/踢人。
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

        /// <summary>RPCEndGame 的放行判定（sender 来自 ExecuteRpc 上下文；character 是该 RPC 的目标角色）。</summary>
        internal static bool AllowEndGame(Character? character)
        {
            try
            {
                if (!Plugin.Enabled.Value) return true;

                Photon.Realtime.Player? sender = ExecuteRpcRelayPatch.CurrentSender;
                if (sender == null) return true;          // 非 RPC 调用
                if (sender.IsMasterClient) return true;
                if (PermissionStore.Has(sender, Perm.All)) return true;

                if (IsLegalEndGame(character)) return true;

                Plugin.Log.LogInfo($"[hostpermission] 拦截未授权的 RPCEndGame，来自 {sender.NickName} ({sender.UserId})");
                return false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] RpcGuards.AllowEndGame: " + ex);
                return true;
            }
        }

        /// <summary>
        /// SummitWatchCN 反作弊 watchlist 里其它无 PhotonMessageInfo 的 RPC（RPCA_PassOut / RPCA_Zombify）：
        /// 放行房主 / 本机 / 角色 owner 自己 / 原版「被吃」情形 / 有 Status 权限者，其余跳过。
        /// 参考本地 SummitWatchCN.Blacklist（但只拦截，不做拉黑/踢人那部分）。
        /// </summary>
        internal static bool AllowAntiCheatRpc(Character? character, string rpc)
        {
            try
            {
                if (!Plugin.Enabled.Value) return true;

                Photon.Realtime.Player? sender = ExecuteRpcRelayPatch.CurrentSender;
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
                Plugin.Log.LogDebug("[hostpermission] RpcGuards.AllowAntiCheatRpc: " + ex);
                return true;
            }
        }

        /// <summary>正常结算的合法性判断（移植自 SummitWatchCN.CursorFix 的 EndGameRpcGuard.IsLegalEndGame）。</summary>
        private static bool IsLegalEndGame(Character? character)
        {
            // 1) 发起角色站在结算点（大门 / Peak 之上 / 最后进度点）—— 正常结算的真实入口
            if (character != null && AtSettlementPoint(character)) return true;

            // 2) 迷你局：结算规则不同
            try
            {
                if (RunSettings.isMiniRun) return true;
            }
            catch
            {
                // RunSettings 未就绪
            }

            // 3) 天底（Void 段）兜底
            try
            {
                if (character != null && MapHandler.Exists && Singleton<MapHandler>.Instance.inNadir) return true;
            }
            catch
            {
                // MapHandler 未初始化
            }

            return false;
        }

        private static bool AtSettlementPoint(Character character)
        {
            UnityEngine.Vector3 position;
            try
            {
                position = character.Center;
            }
            catch
            {
                return false;
            }

            // 1) 游戏自己的到顶判定
            try
            {
                MountainProgressHandler? progress = Singleton<MountainProgressHandler>.Instance;
                if (progress != null && progress.IsAtPeak(position)) return true;
            }
            catch
            {
            }

            // 2) 结算大门（Peak / Nadir 的 portal）
            try
            {
                PeakGatePortal[] portals = UnityEngine.Object.FindObjectsByType<PeakGatePortal>(UnityEngine.FindObjectsSortMode.None);
                for (int i = 0; i < portals.Length; i++)
                {
                    PeakGatePortal? portal = portals[i];
                    if (portal == null) continue;
                    if (UnityEngine.Vector3.Distance(portal.transform.position, position) <= 30f) return true;
                }
            }
            catch
            {
            }

            // 3) 最后两个进度点（NADIR / PEAK）附近
            try
            {
                MountainProgressHandler? progress = Singleton<MountainProgressHandler>.Instance;
                if (progress != null && progress.progressPoints != null && progress.progressPoints.Length > 0)
                {
                    MountainProgressHandler.ProgressPoint[] points = progress.progressPoints;
                    int start = Math.Max(0, points.Length - 2);
                    for (int i = start; i < points.Length; i++)
                    {
                        MountainProgressHandler.ProgressPoint? point = points[i];
                        if (point == null || point.transform == null) continue;
                        if (UnityEngine.Vector3.Distance(point.transform.position, position) <= 60f) return true;
                    }
                }
            }
            catch
            {
            }

            return false;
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
        private static bool Prefix(Character __instance) => RpcGuards.AllowEndGame(__instance);
    }

    [HarmonyPatch(typeof(Character), "RPCEndGame_ForceWin")]
    internal static class RpcEndGameForceWinGuardPatch
    {
        private static bool Prefix(Character __instance) => RpcGuards.AllowEndGame(__instance);
    }

    [HarmonyPatch(typeof(Character), "RPCA_PassOut")]
    internal static class RpcPassOutGuardPatch
    {
        private static bool Prefix(Character __instance) => RpcGuards.AllowAntiCheatRpc(__instance, "RPCA_PassOut");
    }

    [HarmonyPatch(typeof(Character), "RPCA_Zombify")]
    internal static class RpcZombifyGuardPatch
    {
        private static bool Prefix(Character __instance) => RpcGuards.AllowAntiCheatRpc(__instance, "RPCA_Zombify");
    }
}
