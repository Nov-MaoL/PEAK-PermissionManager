using System;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace HostPermission
{
    /// <summary>
    /// 「清理模组生物」：把模组生成出来的生物（僵尸 / 童军领队 / 龙卷风 / 甲虫 / 蝎子 / 蜂群 / 幽灵球）从房间里删掉。
    ///
    /// PUN 的 PhotonNetwork.Destroy 只允许 owner 调（RemoveInstantiatedGO 里查 photonView.IsMine），
    /// 这里照 khalil-Scrap_Clean 的做法临时伪造所有权：把 OwnerActorNr / ControllerActorNr 改成自己
    /// → PhotonNetwork.Destroy(go) → 失败再还原。
    ///
    /// 只删模组生成的生物，不碰房间/场景/道具/游戏原本就该生成的：
    ///   - 必须运行时 Photon 实例化（isRuntimeInstantiated），排除场景物与资源
    ///   - 不是房间对象（IsRoomView / CreatorActorNr == 0）—— InstantiateRoomObject 的比如 Character_Scoutmaster 不动
    ///   - 创建者不是房主（CreatorActorNr != MasterClientId）—— 游戏原生刷的怪由房主创建，保留
    ///   - prefab 名命中生物名单
    ///   - 不是 Item 道具、不是玩家角色（Character.IsPlayerControlled）
    /// </summary>
    internal static class CreatureCleanup
    {
        private static readonly string[] CreatureKeywords =
        {
            "MushroomZombie", "Scoutmaster", "Tornado", "Beetle", "Scorpion", "BeeSwarm", "GhostBall",
        };

        internal static int CleanAll()
        {
            int removed = 0;
            try
            {
                if (!PhotonNetwork.InRoom || PhotonNetwork.CurrentRoom == null || PhotonNetwork.LocalPlayer == null)
                    return 0;

                int me = PhotonNetwork.LocalPlayer.ActorNumber;
                int master = PhotonNetwork.CurrentRoom.MasterClientId;

                PhotonView[] views = Resources.FindObjectsOfTypeAll<PhotonView>();
                for (int i = 0; i < views.Length; i++)
                {
                    PhotonView view = views[i];
                    if (view == null) continue;
                    if (!IsTarget(view, master)) continue;
                    if (DestroyWithOwnership(view, me)) removed++;
                }

                Plugin.Log.LogInfo($"[hostpermission] 清理模组生物：已删除 {removed} 个。");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] 清理模组生物异常: " + ex);
            }
            return removed;
        }

        private static bool IsTarget(PhotonView view, int masterActor)
        {
            if (view == null || view.gameObject == null) return false;
            if (!view.isRuntimeInstantiated) return false;
            if (view.IsRoomView) return false;
            if (view.CreatorActorNr <= 0) return false;
            if (masterActor > 0 && view.CreatorActorNr == masterActor) return false;

            GameObject go = view.gameObject;
            if (!IsCreatureName(go.name)) return false;
            if (view.GetComponent<Item>() != null) return false;
            if (go.name.StartsWith("0_Items/", StringComparison.OrdinalIgnoreCase)) return false;

            Character? ch = view.GetComponent<Character>();
            if (ch != null && ch.IsPlayerControlled) return false;

            return true;
        }

        private static bool IsCreatureName(string name)
        {
            for (int i = 0; i < CreatureKeywords.Length; i++)
            {
                if (name.IndexOf(CreatureKeywords[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static bool DestroyWithOwnership(PhotonView view, int actor)
        {
            if (view == null) return false;
            int oldOwner = view.OwnerActorNr;
            int oldController = view.ControllerActorNr;
            bool forged = false;
            try
            {
                if (!view.IsMine)
                {
                    view.OwnerActorNr = actor;
                    view.ControllerActorNr = actor;
                    forged = true;
                    if (!view.IsMine)
                    {
                        Restore(view, oldOwner, oldController);
                        return false;
                    }
                }
                PhotonNetwork.Destroy(view.gameObject);
                return true;
            }
            catch (Exception ex)
            {
                if (forged) Restore(view, oldOwner, oldController);
                Plugin.Log.LogWarning($"[hostpermission] 删除生物失败 {view?.gameObject?.name}: {ex.Message}");
                return false;
            }
        }

        private static void Restore(PhotonView view, int owner, int controller)
        {
            try
            {
                if (view == null) return;
                if (owner != 0) view.OwnerActorNr = owner;
                if (controller != 0) view.ControllerActorNr = controller;
            }
            catch { }
        }
    }
}
