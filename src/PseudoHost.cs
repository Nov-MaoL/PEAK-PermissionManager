using System;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;

namespace HostPermission
{
    /// <summary>
    /// 客户端侧「伪房主」兜底。
    ///
    /// 客户端也装了本模组、且房主授权（SecureChannel 单播加密下发）时：
    ///   - 本机 PhotonNetwork.IsMasterClient / LocalPlayer.IsMasterClient 返回 true
    ///   - 其它模组里所有用本地 IsMasterClient 门控的分支会打开（走房主路径）
    /// 只影响这一台客户端。其他客户端和 Photon 服务器仍然按真实 MasterClientId 判定，
    /// 所以它发出的房主专属 RPC 仍会被别人拒绝 —— 由房主端的 ExecuteRpcRelayPatch 代播。
    /// 授权状态通过 SecureChannel（Hello 247 / State 248，RSA-OAEP 单播）下发。
    /// </summary>
    internal static class PseudoHost
    {
        internal static bool Active { get; private set; }
        /// <summary>本机是否被房主授权（SecureChannel 解密出的 granted）。</summary>
        internal static bool ClientGranted { get; private set; }
        /// <summary>房主端是否允许被授权玩家启用伪房主（SecureChannel 解密出的 hostAllows，缺省 true）。</summary>
        internal static bool HostAllows { get; private set; } = true;

        internal static void ApplySecureState(bool granted, bool hostAllows)
        {
            Refresh();
        }

        internal static void Refresh()
        {
            bool granted = SecureChannel.HasState && SecureChannel.Granted;
            bool hostAllows = SecureChannel.HasState ? SecureChannel.HostAllows : true;

            ClientGranted = granted;
            HostAllows = hostAllows;

            // 伪房主条件：本机开关（ClientUse）+ 房主授权 + 房主允许 + 在房间 + 不是真房主
            bool active = Plugin.Enabled.Value && Plugin.ClientUsePseudoHost.Value
                          && granted && hostAllows
                          && PhotonNetwork.InRoom && !HostState.IsRealMaster;

            if (active != Active)
                Plugin.Log.LogInfo($"[hostpermission] 伪房主 {(active ? "开启" : "关闭")}。");

            Active = active;
        }

        internal static void Clear()
        {
            Active = false;
            ClientGranted = false;
            HostAllows = true;
        }

        /// <summary>
        /// 房主端调用：把授权状态推给已知的 HostPermission 客户端（RSA-OAEP 单播加密），
        /// 不写房间属性——授权名单不对全房间可见。
        /// </summary>
        internal static void PublishGrant()
        {
            try
            {
                if (!HostState.IsRealMaster || !PhotonNetwork.InRoom || PhotonNetwork.CurrentRoom == null) return;
                SecureChannel.BroadcastStates();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] 发布授权名单失败: " + ex);
            }
        }
    }

    /// <summary>骗「本机」觉得自己是房主。只在 PseudoHost.Active 时生效。</summary>
    [HarmonyPatch(typeof(PhotonNetwork), "get_IsMasterClient")]
    internal static class PhotonNetworkIsMasterClientPatch
    {
        private static void Postfix(ref bool __result)
        {
            if (PseudoHost.Active) __result = true;
        }
    }

    [HarmonyPatch(typeof(Photon.Realtime.Player), "get_IsMasterClient")]
    internal static class PlayerIsMasterClientPatch
    {
        private static void Postfix(Photon.Realtime.Player __instance, ref bool __result)
        {
            if (!PseudoHost.Active || __instance == null || !__instance.IsLocal) return;
            __result = true;
        }
    }
}
