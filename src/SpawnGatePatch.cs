using System;
using System.Reflection;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;

namespace HostPermission
{
    /// <summary>
    /// 拦截客户端发来的 Photon Instantiate 事件（事件码 202 → PhotonNetwork.NetworkInstantiate(Hashtable, Player)）。
    /// 房主端按 prefab 类型检查生成权限：
    ///   - 0_Items/ 开头的物品 prefab → ItemSpawn（默认放行）
    ///   - 生物 prefab（僵尸 / 童军领队 / 龙卷风 / 甲虫 / 蝎子 等）→ MobSpawn（默认禁止）
    /// 房主自己（LocalPlayer）与真实房主发起的生成不拦。
    /// </summary>
    [HarmonyPatch]
    internal static class SpawnGatePatch
    {
        [HarmonyTargetMethod]
        private static MethodBase? TargetMethod()
            => AccessTools.Method(typeof(PhotonNetwork), "NetworkInstantiate",
                new[] { typeof(ExitGames.Client.Photon.Hashtable), typeof(Photon.Realtime.Player) });

        private static bool Prefix(ExitGames.Client.Photon.Hashtable networkEvent, Photon.Realtime.Player creator)
        {
            try
            {
                if (!Plugin.Enabled.Value) return true;
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return true;
                if (creator == null || creator.IsLocal || creator.IsMasterClient) return true;
                if (networkEvent == null || networkEvent.Count == 0) return true;

                string? prefab = networkEvent.ContainsKey((byte)0) ? networkEvent[(byte)0] as string : null;
                if (string.IsNullOrEmpty(prefab)) return true;

                if (prefab!.StartsWith("0_Items/", StringComparison.OrdinalIgnoreCase))
                {
                    if (PermissionStore.Has(creator, Perm.ItemSpawn)) return true;
                    Plugin.Log.LogInfo($"[hostpermission] 拦截未授权的物品生成 {prefab}，来自 {creator.NickName} ({creator.UserId})");
                    return false;
                }

                if (IsCreaturePrefab(prefab))
                {
                    if (PermissionStore.Has(creator, Perm.MobSpawn)) return true;
                    Plugin.Log.LogInfo($"[hostpermission] 拦截未授权的生物生成 {prefab}，来自 {creator.NickName} ({creator.UserId})");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] SpawnGate 异常: " + ex);
                return true;
            }
        }

        private static bool IsCreaturePrefab(string prefab)
        {
            if (prefab.IndexOf("MushroomZombie", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (prefab.IndexOf("Scoutmaster", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (prefab.IndexOf("Tornado", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (prefab.IndexOf("Beetle", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (prefab.IndexOf("BeeSwarm", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (prefab.IndexOf("GhostBall", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
    }
}
