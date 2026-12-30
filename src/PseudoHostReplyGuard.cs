using System;
using System.Reflection;
using HarmonyLib;

namespace HostPermission
{
    /// <summary>
    /// 伪房主守卫（收敛版）：只拦「原模组自己的房主广播 / 握手应答」这几个确认过是房主专属的入口，
    /// 在 PseudoHost.Active 时跳过，避免伪房主客户端把别人广播的握手当成发给房主的并回包 / 广播房主状态。
    ///
    /// 只放「Host 专属、不影响客户端正常收发」的方法：
    ///   - SoFly HostHandshake.BroadcastNow（广播权限状态；调用点都在 IsMasterClient 分支里）
    ///   - ShelfToShelfNetProxy.BroadcastNow（广播配置快照）
    ///   - PeakSkygear FlightNet.BroadcastNow（广播配置）
    ///   - PEAK_Blow_Darts BroadcastConfigNow（广播配置）
    ///   - PeakTrolls.Plugin.HostPush（房主推送房间配置属性）
    ///   - SimpleTeleportFix HostRelay.HandlePing（回应 Ping 的 Pong 里带 IsMasterClient，伪房主会误报 true）
    ///   - PEAK_MENU TeleportNetwork.Receive（194/193 房主处理入口）
    ///
    /// 不拦 OnEvent / Update / OnJoinedRoom / OnMasterClientSwitched / Tick / 客户端侧发送方法 ——
    /// 那些是模组客户端的正常收发逻辑，拦了会把伪房主客户端自己的模组功能打瘸。
    /// </summary>
    internal static class PseudoHostReplyGuard
    {
        private static bool _installed;

        private static readonly string[] Targets =
        {
            "SoFly.HostHandshake|BroadcastNow",
            "ShelfToShelfNetProxy|BroadcastNow",
            "PeakSkygear.FlightNet|BroadcastNow",
            "PEAK_Blow_Darts.PEAKBlowDartsPlugin|BroadcastConfigNow",
            "PeakTrolls.Plugin|HostPush",
            "SimpleTeleportFix.HostRelay|HandlePing",
            "P.E.A.K_MENU.Features.Teleport.TeleportNetwork|Receive",
        };

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;

            MethodInfo? prefix = typeof(PseudoHostReplyGuard).GetMethod(
                nameof(SkipWhenPseudoHost), BindingFlags.Static | BindingFlags.NonPublic);
            if (prefix == null) return;

            int ok = 0, miss = 0;
            foreach (string spec in Targets)
            {
                try
                {
                    int sep = spec.IndexOf('|');
                    if (sep <= 0) continue;
                    string typeName = spec.Substring(0, sep);
                    string methodName = spec.Substring(sep + 1);

                    Type? t = AccessTools.TypeByName(typeName);
                    if (t == null) { miss++; continue; }
                    MethodInfo? m = AccessTools.Method(t, methodName);
                    if (m == null) { miss++; continue; }
                    harmony.Patch(m, prefix: new HarmonyMethod(prefix));
                    ok++;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogDebug("[hostpermission] PseudoHostGuard " + spec + ": " + ex.Message);
                    miss++;
                }
            }

            Plugin.Log.LogInfo($"[hostpermission] 伪房主守卫：安装 {ok} 个入口（未找到 {miss}）。");
        }

        /// <summary>前缀返回 false = 跳过原方法。伪房主开启时跳过原模组的房主广播 / 回包。</summary>
        private static bool SkipWhenPseudoHost() => !PseudoHost.Active;
    }
}
