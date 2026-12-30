using System;
using System.Reflection;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace HostPermission
{
    /// <summary>
    /// 房主本地已安装原模组时：**只**拦「需要房主权限」的请求入口。
    ///
    /// 原模组的握手、广播、客户端本地玩法全部照常运行（HostPermission 的伪装在 Installed 时跳过）。
    /// 这里挂的 Harmony 前缀只做一件事：请求消息的发送者不在授权名单 → 跳过一次原处理；
    /// 已授权 → 放行原模组自己执行（不重复执行）。
    ///
    /// 覆盖：PEAK_MENU 193/194、SimpleTeleportFix 199、PEAK_Skygear 172/4、PeakTrolls 173/201|202、
    /// Self_to_Shelf 163/3、PEAK_Blow_Darts sub4。
    /// 其余「用不到房主权限」的消息不做拦截。
    /// </summary>
    internal static class HostAuthorityGates
    {
        private const string PeakMenuGuid = "ruangfafa.peakmenu";
        private const string SimpleTeleportFixGuid = "com.meow.simpleteleportfix";
        private const string SkygearGuid = "tony4twentys.PEAK_Skygear";
        private const string PeakTrollsGuid = "trainergre3n.peaktrolls";
        private const string SelfToShelfGuid = "tony4twentys.Self_To_Shelf";
        private const string BlowDartsGuid = "tony4twentys.PEAK_Blow_Darts";

        private static bool _installed;

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;

            if (AdapterUtil.Installed(PeakMenuGuid))
            {
                Gate(harmony, "P.E.A.K_MENU.Features.Teleport.TeleportNetwork", "Receive",
                    new[] { typeof(EventData) }, nameof(GatePeakMenu));
            }
            if (AdapterUtil.Installed(SimpleTeleportFixGuid))
            {
                Gate(harmony, "SimpleTeleportFix.HostRelay", "HandleRequest",
                    new[] { typeof(EventData) }, nameof(GateSimpleTeleportFix));
            }
            if (AdapterUtil.Installed(SkygearGuid))
            {
                Gate(harmony, "PeakSkygear.FlightNet", "OnEvent",
                    new[] { typeof(EventData) }, nameof(GateSkygear));
            }
            if (AdapterUtil.Installed(PeakTrollsGuid))
            {
                Gate(harmony, "PeakTrolls.Plugin", "OnEvent",
                    new[] { typeof(EventData) }, nameof(GatePeakTrolls));
            }
            if (AdapterUtil.Installed(SelfToShelfGuid))
            {
                Gate(harmony, "ShelfToShelfNetProxy", "OnEvent",
                    new[] { typeof(EventData) }, nameof(GateSelfToShelf));
            }
            if (AdapterUtil.Installed(BlowDartsGuid))
            {
                Gate(harmony, "PEAK_Blow_Darts.PEAKBlowDartsPlugin+NetProxy", "OnEvent",
                    new[] { typeof(EventData) }, nameof(GateBlowDarts));
            }

            // 11 个规格书适配器的「房主权限闸门」（各适配器内部先查 Installed）
            Adapter_OnTheLookout.InstallGates(harmony);
            Adapter_RollOfTheScout.InstallGates(harmony);
            Adapter_AntiCheatContinuum.InstallGates(harmony);
            Adapter_PeakMx.InstallGates(harmony);
            Adapter_Thunderfen.InstallGates(harmony);
            Adapter_TrappedLuggage.InstallGates(harmony);
            Adapter_PointsChallenge.InstallGates(harmony);
            Adapter_LastFlight.InstallGates(harmony);
            Adapter_SaveManager.InstallGates(harmony);
            Adapter_ToozysMinigames.InstallGates(harmony);
            Adapter_HunterMode.InstallGates(harmony);
        }

        private static void Gate(Harmony harmony, string typeName, string methodName, Type[] args, string prefixName)
        {
            try
            {
                Type? t = AccessTools.TypeByName(typeName);
                if (t == null) { Plugin.Log.LogDebug($"[hostpermission] 找不到类型 {typeName}"); return; }
                MethodInfo? m = AccessTools.Method(t, methodName, args);
                if (m == null) { Plugin.Log.LogDebug($"[hostpermission] 找不到方法 {typeName}.{methodName}"); return; }

                MethodInfo? prefix = typeof(HostAuthorityGates).GetMethod(prefixName,
                    BindingFlags.Static | BindingFlags.NonPublic);
                if (prefix == null) { Plugin.Log.LogDebug($"[hostpermission] 找不到前缀 {prefixName}"); return; }

                harmony.Patch(m, prefix: new HarmonyMethod(prefix));
                Plugin.Log.LogInfo($"[hostpermission] 房主权限闸门：{typeName}.{methodName}（仅拦未授权请求）。");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[hostpermission] gate {typeName}.{methodName} 失败: " + ex);
            }
        }

        private static bool Granted(int actor, Perm perm)
        {
            Photon.Realtime.Player? p = PhotonNetwork.CurrentRoom?.GetPlayer(actor);
            return PermissionStore.Has(p, perm);
        }

        // ---- 各模组的「需要房主权限的请求」判定：true = 放行，false = 拦掉 ----

        private static bool GatePeakMenu(EventData ev)
        {
            if (ev == null) return true;
            if (ev.Code != 193 && ev.Code != 194) return true;
            return Granted(ev.Sender, ev.Code == 193 ? Perm.Teleport : Perm.Status);
        }

        private static bool GateSimpleTeleportFix(EventData e)
        {
            // SimpleTeleportFix 豁免权限限制：不拦它的任何请求
            return true;
        }

        private static bool GateSkygear(EventData e)
        {
            if (e.CustomData is not object[] a || a.Length < 2) return true;
            if (!(a[0] is int ver) || ver != 117) return true;
            if (Convert.ToByte(a[1]) != 4) return true;   // 只拦 SubDropUnpacked（要房主生成）
            return Granted(e.Sender, Perm.ItemSpawn);
        }

        private static bool GatePeakTrolls(EventData ev)
        {
            if (ev.CustomData is not object[] a || a.Length < 1) return true;
            byte type = Convert.ToByte(a[0]);
            if (type != 201 && type != 202) return true;   // 只拦 SwapRelay / StatusRelay
            return Granted(ev.Sender, type == 201 ? Perm.Teleport : Perm.Status);
        }

        private static bool GateSelfToShelf(EventData e)
        {
            if (e.CustomData is not object[] a || a.Length < 3) return true;
            if (!(a[0] is string magic) || magic != "tony4twentys.Self_To_Shelf") return true;
            if (Convert.ToInt32(a[1]) != 203) return true;
            if (Convert.ToByte(a[2]) != 3) return true;     // 只拦 SubUniqueRequest
            return Granted(e.Sender, Perm.ItemSpawn);
        }

        private static bool GateBlowDarts(EventData photonEvent)
        {
            if (photonEvent.CustomData is not object[] a || a.Length < 3) return true;
            if (!(a[0] is string magic) || magic != "tony.PEAK_Blow_Darts") return true;
            if (Convert.ToInt32(a[1]) != 100) return true;
            if (Convert.ToByte(a[2]) != 4) return true;     // 只拦 SubDartRequest
            return Granted(photonEvent.Sender, Perm.Status);
        }
    }
}
