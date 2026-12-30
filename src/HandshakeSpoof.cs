using System;
using BepInEx.Bootstrap;
using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace HostPermission
{
    /// <summary>
    /// 对「自制握手协议」的模组：伪造握手成功，并在房主端接管它的代执行请求。
    ///
    /// 覆盖两种协议（房主没装对应模组时）：
    ///   1) PEAK_MENU（ruangfafa.peakmenu）
    ///      - 握手：房主的 Player.CustomProperties 上有
    ///        "peakmenu.freeTeleport.v1" = true 与 "peakmenu.statusReduction.v1" = true
    ///      - 请求：事件 193 = {"peakmenu.teleport.v1", targetViewId}
    ///              事件 194 = {"peakmenu.reduce.v1", targetViewId, statusType, amount}
    ///   2) SimpleTeleportFix 的 HostRelay（com.meow.simpleteleportfix）
    ///      - 握手：事件 198 Ping → 房主回 197 Pong
    ///      - 请求：事件 199 = {viewId, arrival}
    ///
    /// 只有授权名单里的发送者才会被回应 / 执行。
    /// 房主自己装了对应模组时跳过，交给原模组处理，避免重复执行。
    /// </summary>
    internal static class HandshakeSpoof
    {
        private const string PeakMenuGuid = "ruangfafa.peakmenu";
        private const string SimpleTeleportFixGuid = "com.meow.simpleteleportfix";

        // SimpleTeleportFix HostRelay 事件码
        private const byte StfPong = 197;
        private const byte StfPing = 198;
        private const byte StfReq = 199;

        // PEAK_MENU TeleportNetwork 事件码
        private const byte PeakMenuTeleport = 193;
        private const byte PeakMenuReduce = 194;

        private const string PeakMenuFreeTeleportKey = "peakmenu.freeTeleport.v1";
        private const string PeakMenuReductionKey = "peakmenu.statusReduction.v1";

        /// <summary>PEAK_MENU 允许的 status 编号（反编译 Receive 里的白名单）。</summary>
        private static readonly int[] PeakMenuStatusTypes = { 0, 1, 3, 2, 8, 6, 5, 10, 13 };

        private static float _lastPropTry = -10f;

        private static bool PeakMenuInstalled => Chainloader.PluginInfos.ContainsKey(PeakMenuGuid);
        private static bool SimpleTeleportFixInstalled => Chainloader.PluginInfos.ContainsKey(SimpleTeleportFixGuid);

        /// <summary>每帧调一次：房主端把 PEAK_MENU 的握手属性补上。</summary>
        internal static void Tick()
        {
            try
            {
                if (!Plugin.Enabled.Value) return;
                if (!HostState.IsRealMaster || !PhotonNetwork.InRoom) return;
                if (PeakMenuInstalled) return;
                if (Time.unscaledTime - _lastPropTry < 1f) return;
                _lastPropTry = Time.unscaledTime;

                Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
                if (local == null) return;

                var props = local.CustomProperties;
                bool needFree = props == null || !(props[PeakMenuFreeTeleportKey] is bool b1 && b1);
                bool needReduce = props == null || !(props[PeakMenuReductionKey] is bool b2 && b2);
                if (!needFree && !needReduce) return;

                var set = new Hashtable();
                if (needFree) set[PeakMenuFreeTeleportKey] = true;
                if (needReduce) set[PeakMenuReductionKey] = true;
                local.SetCustomProperties(set);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("HandshakeSpoof.Tick: " + ex);
            }
        }

        internal static void OnEvent(EventData? e)
        {
            try
            {
                if (!Plugin.Enabled.Value || e == null) return;
                if (!HostState.IsRealMaster || !PhotonNetwork.InRoom) return;

                switch (e.Code)
                {
                    case StfPing: OnStfPing(e); break;
                    case StfReq: OnStfReq(e); break;
                    case PeakMenuTeleport: OnPeakMenuTeleport(e); break;
                    case PeakMenuReduce: OnPeakMenuReduce(e); break;
                }

                // 其它扫描到的自制握手协议（So_Fly / Self_to_Shelf / PEAK_Blow_Darts）
                ModHandshakeSpoofs.OnEvent(e);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] 握手代处理异常: " + ex);
            }
        }

        // ------------------------------------------------------------ SimpleTeleportFix

        private static void OnStfPing(EventData e)
        {
            if (SimpleTeleportFixInstalled) return;
            if (!PermissionStore.HasActor(e.Sender, Perm.Teleport)) return;

            PhotonNetwork.RaiseEvent(
                StfPong,
                new object[] { true },
                new RaiseEventOptions { TargetActors = new[] { e.Sender } },
                SendOptions.SendReliable);
        }

        private static void OnStfReq(EventData e)
        {
            if (SimpleTeleportFixInstalled) return;
            if (!PermissionStore.HasActor(e.Sender, Perm.Teleport)) return;
            if (e.CustomData is not object[] payload || payload.Length < 2) return;
            if (payload[0] is not int viewId) return;
            if (payload[1] is not Vector3 arrival || !Finite(arrival)) return;

            PhotonView? view = PhotonNetwork.GetPhotonView(viewId);
            if (view == null || view.GetComponent<Character>() == null) return;

            view.RPC("WarpPlayerRPC", RpcTarget.All, arrival, true);
        }

        // ------------------------------------------------------------ PEAK_MENU

        private static void OnPeakMenuTeleport(EventData e)
        {
            if (PeakMenuInstalled) return;
            if (!PermissionStore.HasActor(e.Sender, Perm.Teleport)) return;
            if (e.CustomData is not object[] a || a.Length != 2) return;
            if (!(a[0] is string tag) || tag != "peakmenu.teleport.v1") return;
            if (!(a[1] is int targetViewId)) return;

            Character? senderChar = FindSenderCharacter(e.Sender);
            if (senderChar == null) return;

            PhotonView? targetView = PhotonView.Find(targetViewId);
            Character? target = targetView?.GetComponent<Character>();
            if (target == null || !IsUsablePlayerCharacter(target)) return;

            Vector3 arrival = CalculateArrivalPosition(senderChar, target);
            targetView!.RPC("WarpPlayerRPC", RpcTarget.All, arrival, false);
            Plugin.Log.LogInfo($"[hostpermission] PEAK_MENU 握手代执行：传送 {target.characterName}");
        }

        private static void OnPeakMenuReduce(EventData e)
        {
            if (PeakMenuInstalled) return;
            if (!PermissionStore.HasActor(e.Sender, Perm.Status)) return;
            if (e.CustomData is not object[] a || a.Length != 4) return;
            if (!(a[0] is string tag) || tag != "peakmenu.reduce.v1") return;
            if (!(a[1] is int viewId) || !(a[2] is int typeInt) || !(a[3] is float amount)) return;
            if (float.IsNaN(amount) || float.IsInfinity(amount) || amount >= 0f || amount < -2f) return;
            if (Array.IndexOf(PeakMenuStatusTypes, typeInt) < 0) return;
            if (FindSenderCharacter(e.Sender) == null) return;

            PhotonView? view = PhotonView.Find(viewId);
            Character? target = view?.GetComponent<Character>();
            if (target == null || !IsUsablePlayerCharacter(target)) return;

            float[] values = new float[CharacterAfflictions.NumStatusTypes];
            values[typeInt] = amount;
            view!.RPC("RPC_ApplyStatusesFromFloatArray", RpcTarget.All, values);
            Plugin.Log.LogInfo($"[hostpermission] PEAK_MENU 握手代执行：状态 {typeInt} {amount} → {target.characterName}");
        }

        // ------------------------------------------------------------ 工具

        private static bool Allowed(int actor)
        {
            Photon.Realtime.Player? p = PhotonNetwork.CurrentRoom?.GetPlayer(actor);
            return PermissionStore.IsGranted(p);
        }

        private static Character? FindSenderCharacter(int actor)
        {
            Character[] all = Resources.FindObjectsOfTypeAll<Character>();
            for (int i = 0; i < all.Length; i++)
            {
                Character c = all[i];
                if (c == null || c.gameObject == null || !c.gameObject.activeInHierarchy) continue;
                if (!c.IsPlayerControlled || !c.IsRegisteredToPlayer) continue;
                if (c.photonView != null && c.photonView.OwnerActorNr == actor) return c;
            }
            return null;
        }

        private static bool IsUsablePlayerCharacter(Character? c)
        {
            if (c == null || c.gameObject == null || !c.gameObject.activeInHierarchy) return false;
            return c.photonView != null && c.IsPlayerControlled && c.IsRegisteredToPlayer;
        }

        private static bool Finite(Vector3 v)
            => !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z)
               && !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && !float.IsInfinity(v.z);

        // --- PEAK_MENU 的到达点算法（照抄 TeleportService.CalculateArrivalPosition）---

        private static Vector3 CalculateArrivalPosition(Character anchor, Character moving)
        {
            Vector3 center = anchor.Center;
            Vector3 side = SideDirection(anchor);
            int actor = ActorNumber(moving);
            float sign = actor % 2 == 0 ? 1f : -1f;
            Vector3 offset = side * 1.1f * sign;
            Vector3[] candidates = { offset, -offset, Vector3.zero };

            for (int i = 0; i < candidates.Length; i++)
            {
                Vector3 candidate = center + candidates[i] + Vector3.up * 0.15f;
                if (Physics.Linecast(center, candidate, out RaycastHit hit, ~0, QueryTriggerInteraction.Ignore)
                    && hit.collider.GetComponentInParent<Character>() == null)
                {
                    continue;
                }

                bool blocked = false;
                Collider[] cols = Physics.OverlapSphere(candidate, 0.3f, ~0, QueryTriggerInteraction.Ignore);
                for (int j = 0; j < cols.Length; j++)
                {
                    if (cols[j].GetComponentInParent<Character>() == null)
                    {
                        blocked = true;
                        break;
                    }
                }
                if (!blocked) return candidate;
            }
            return center;
        }

        private static Vector3 SideDirection(Character character)
        {
            Vector3 right = character.transform.right;
            Rigidbody[] bodies = character.GetComponentsInChildren<Rigidbody>(true);
            for (int i = 0; i < bodies.Length; i++)
            {
                Rigidbody rb = bodies[i];
                if (!IsUsableBody(rb)) continue;
                string n = rb.name ?? string.Empty;
                if (n.IndexOf("hip", StringComparison.OrdinalIgnoreCase) >= 0
                    || n.IndexOf("pelvis", StringComparison.OrdinalIgnoreCase) >= 0
                    || n.IndexOf("torso", StringComparison.OrdinalIgnoreCase) >= 0
                    || n.IndexOf("chest", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    right = rb.transform.right;
                    break;
                }
            }
            right.y = 0f;
            if (right.sqrMagnitude < 0.001f) return Vector3.right;
            return right.normalized;
        }

        private static bool IsUsableBody(Rigidbody? rb)
        {
            if (rb == null) return false;
            GameObject go = rb.gameObject;
            if (go == null || !go.activeInHierarchy) return false;
            Vector3 w = rb.worldCenterOfMass;
            return !float.IsNaN(w.x) && !float.IsNaN(w.y) && !float.IsNaN(w.z)
                   && !float.IsInfinity(w.x) && !float.IsInfinity(w.y) && !float.IsInfinity(w.z);
        }

        private static int ActorNumber(Character character)
        {
            PhotonView? pv = character.photonView;
            if (pv != null && pv.Owner != null) return pv.Owner.ActorNumber;
            if (pv != null && pv.ViewID != 0) return pv.ViewID;
            return character.GetInstanceID();
        }
    }
}
