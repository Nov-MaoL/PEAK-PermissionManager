using System;
using System.Reflection;
using BepInEx.Bootstrap;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace HostPermission
{
    /// <summary>
    /// 握手适配器共用工具：授权判断、Harmony 拦截、数值校验。
    /// 每个 Adapter_* 适配器遵循同一套入口：
    ///   Guid          — 模组 BepInPlugin GUID（Chainloader.PluginInfos 检测用）
    ///   OnEvent(e)    — 房主在房间内、已启用时，对每个收到的 Photon 事件调用
    ///   Tick()        — 房主在房间内时每帧调用（属性类握手写在这里）
    ///   InstallBlocks(harmony) — 房主本地已装该模组时，拦掉它自己的握手/广播入口
    /// </summary>
    internal static class AdapterUtil
    {
        internal static bool Installed(string guid) => Chainloader.PluginInfos.ContainsKey(guid);

        internal static bool Allowed(int actor, Perm perm)
        {
            Photon.Realtime.Player? p = PhotonNetwork.CurrentRoom?.GetPlayer(actor);
            return PermissionStore.Has(p, perm);
        }

        internal static bool Finite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

        internal static bool BlockInstalledHandler() => false;

        internal static void Block(Harmony harmony, string typeName, string methodName, Type[]? args)
        {
            try
            {
                Type? t = AccessTools.TypeByName(typeName);
                if (t == null) { Plugin.Log.LogDebug($"[hostpermission] 找不到类型 {typeName}"); return; }
                MethodInfo? m = args == null ? AccessTools.Method(t, methodName) : AccessTools.Method(t, methodName, args);
                if (m == null) { Plugin.Log.LogDebug($"[hostpermission] 找不到方法 {typeName}.{methodName}"); return; }
                harmony.Patch(m, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(AdapterUtil), nameof(BlockInstalledHandler))));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[hostpermission] patch {typeName}.{methodName} 失败: " + ex);
            }
        }

        /// <summary>挂一个自定义 Harmony 前缀（用于「只拦需要房主权限的请求」闸门）。</summary>
        internal static void PatchPrefix(Harmony harmony, string typeName, string methodName, Type[]? args, MethodInfo? prefix)
        {
            try
            {
                if (prefix == null) { Plugin.Log.LogDebug($"[hostpermission] prefix 为空: {typeName}.{methodName}"); return; }
                Type? t = AccessTools.TypeByName(typeName);
                if (t == null) { Plugin.Log.LogDebug($"[hostpermission] 找不到类型 {typeName}"); return; }
                MethodInfo? m = args == null ? AccessTools.Method(t, methodName) : AccessTools.Method(t, methodName, args);
                if (m == null) { Plugin.Log.LogDebug($"[hostpermission] 找不到方法 {typeName}.{methodName}"); return; }
                harmony.Patch(m, prefix: new HarmonyMethod(prefix));
                Plugin.Log.LogInfo($"[hostpermission] 房主权限闸门：{typeName}.{methodName}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[hostpermission] gate patch {typeName}.{methodName} 失败: " + ex);
            }
        }
    }
}
