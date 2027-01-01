using System;
using System.Collections.Generic;
using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Realtime;

namespace HostPermission
{
    /// <summary>
    /// HostPermission 房主↔客户端授权通道（明文，协议 v2）：
    ///   - 客户端每 1.5s 向 MasterClient 发 Hello(112)：{ "hp2", proto, modVersion }
    ///   - 房主针对该客户端单播 State(113)：{ "hp2", proto, granted, hostAllows, hostVersion, permMask }
    ///   - 客户端只接受 Sender == 当前 MasterClient 的 State
    ///   - 管理员指令 114（客户端→房主）、权限表快照 115（房主→管理员）
    ///
    /// 不做加密（RSA 只挡得住 Photon 服务器偷看，挡不住客户端作弊；已移除）。
    /// 授权状态用 TargetActors 单播，其他客户端收不到。
    /// </summary>
    internal static class SecureChannel
    {
        internal const byte HelloCode = 112;
        internal const byte StateCode = 113;
        internal const byte AdminCode = 114;      // 客户端(管理员) -> 房主：改某玩家权限 { "hp2", proto, actor, flags(int) }
        internal const byte SnapshotCode = 115;   // 房主 -> 管理员客户端：全房权限表 { "hp2", proto, int[] actors, int[] masks, bool[] handshaked }
        internal const string ProtoTag = "hp2";
        internal const int ProtocolVersion = 2;

        private sealed class ClientInfo
        {
            internal string ModVersion = "";
        }

        private static readonly Dictionary<int, ClientInfo> ClientKeys = new Dictionary<int, ClientInfo>();
        private static float _nextHelloAt;
        private static bool _versionWarned;

        internal static bool HasState { get; private set; }
        internal static bool Granted { get; private set; }
        internal static bool HostAllows { get; private set; } = true;

        /// <summary>本机被授予的完整权限位（State 的 permMask）。</summary>
        internal static Perm LocalPerms { get; private set; } = Perm.None;
        internal static bool IsLocalAdmin => LocalPerms != Perm.None && (LocalPerms & Perm.All) == Perm.All;

        private static readonly Dictionary<int, Perm> SnapMasks = new Dictionary<int, Perm>();
        private static readonly HashSet<int> SnapHandshaked = new HashSet<int>();

        internal static Perm GetSnapMask(int actor) => SnapMasks.TryGetValue(actor, out Perm m) ? m : PermissionStore.DefaultPerm;
        internal static bool IsSnapHandshaked(int actor) => SnapHandshaked.Contains(actor);

        internal static void RequestHello()
        {
            _nextHelloAt = 0f;
        }

        /// <summary>每帧调用：客户端周期性向房主报告自己并请求状态。</summary>
        internal static void Tick()
        {
            if (!Plugin.Enabled.Value) return;
            if (!PhotonNetwork.InRoom || HostState.IsRealMaster) return;
            if (PhotonNetwork.MasterClient == null) return;
            if (UnityEngine.Time.unscaledTime < _nextHelloAt) return;
            _nextHelloAt = UnityEngine.Time.unscaledTime + 1.5f;

            try
            {
                PhotonNetwork.RaiseEvent(
                    HelloCode,
                    new object[] { ProtoTag, ProtocolVersion, Plugin.Version },
                    new RaiseEventOptions { TargetActors = new[] { PhotonNetwork.MasterClient.ActorNumber } },
                    SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] Hello 发送失败: " + ex.Message);
            }
        }

        internal static void OnEvent(EventData e)
        {
            if (e == null || !Plugin.Enabled.Value) return;
            if (e.Code == HelloCode) OnHello(e);
            else if (e.Code == StateCode) OnState(e);
            else if (e.Code == AdminCode) OnAdminCmd(e);
            else if (e.Code == SnapshotCode) OnSnapshot(e);
        }

        private static void OnHello(EventData e)
        {
            if (!HostState.IsRealMaster || !PhotonNetwork.InRoom) return;
            if (e.CustomData is not object[] a || a.Length < 3) return;
            if (a[0] is not string tag || tag != ProtoTag) return;
            if (a[1] is not int proto) return;
            string modVersion = a[2] as string ?? "";

            try
            {
                var info = new ClientInfo { ModVersion = modVersion };
                bool isNew = !ClientKeys.ContainsKey(e.Sender);
                ClientKeys[e.Sender] = info;
                SendState(e.Sender, info);
                if (isNew)
                {
                    Plugin.Log.LogInfo($"[hostpermission] SecureChannel: 新客户端 actor={e.Sender} proto={proto} mod={modVersion} 已握手，回 State(113)。");
                    if (modVersion.Length > 0 && modVersion != Plugin.Version)
                        Plugin.Log.LogInfo($"[hostpermission] 提示：客户端版本 {modVersion} 与本机 {Plugin.Version} 不同（建议统一版本）。");
                    BroadcastAdminSnapshots();
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] Hello 处理失败: " + ex);
            }
        }

        private static void OnState(EventData e)
        {
            if (HostState.IsRealMaster) return;
            int master = PhotonNetwork.MasterClient?.ActorNumber ?? -1;
            if (master <= 0 || e.Sender != master) return;
            if (e.CustomData is not object[] a || a.Length < 6) return;

            if (a[0] is not string tag || tag != ProtoTag) return;
            if (a[1] is not int proto) return;
            if (a[2] is not bool granted) return;
            if (a[3] is not bool hostAllows) return;
            string hostVersion = a[4] as string ?? "";
            int maskInt = a[5] is int mi ? mi : (a[5] is byte mb ? mb : 0);

            try
            {
                Perm perms = (Perm)maskInt;
                if (hostVersion.Length > 0 && hostVersion != Plugin.Version && !_versionWarned)
                {
                    _versionWarned = true;
                    Plugin.Log.LogInfo($"[hostpermission] 房主版本 {hostVersion} 与本机 {Plugin.Version} 不同（建议统一版本）。");
                }

                bool changed = !HasState || granted != Granted || hostAllows != HostAllows || perms != LocalPerms;
                HasState = true;
                Granted = granted;
                HostAllows = hostAllows;
                LocalPerms = perms;
                if (changed) PseudoHost.ApplySecureState(granted, hostAllows);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] State 处理失败: " + ex.Message);
            }
        }

        private static void SendState(int actor, ClientInfo info)
        {
            try
            {
                Photon.Realtime.Player? p = PhotonNetwork.CurrentRoom?.GetPlayer(actor);
                if (p == null) return;

                bool granted = PermissionStore.HasElevated(p);
                bool hostAllows = PermissionStore.Has(p, Perm.PseudoHost);
                int mask = (int)PermissionStore.Get(p);

                PhotonNetwork.RaiseEvent(
                    StateCode,
                    new object[] { ProtoTag, ProtocolVersion, granted, hostAllows, Plugin.Version, mask },
                    new RaiseEventOptions { TargetActors = new[] { actor } },
                    SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] State 发送失败: " + ex);
            }
        }

        internal static void BroadcastStates()
        {
            if (!HostState.IsRealMaster) return;
            if (ClientKeys.Count == 0) return;
            var keys = new List<KeyValuePair<int, ClientInfo>>(ClientKeys);
            for (int i = 0; i < keys.Count; i++)
            {
                if (PhotonNetwork.CurrentRoom?.GetPlayer(keys[i].Key) == null)
                {
                    ClientKeys.Remove(keys[i].Key);
                    continue;
                }
                SendState(keys[i].Key, keys[i].Value);
            }
            BroadcastAdminSnapshots();
        }

        internal static void OnPlayerLeft(int actor)
        {
            ClientKeys.Remove(actor);
            SnapMasks.Remove(actor);
            SnapHandshaked.Remove(actor);
            BroadcastAdminSnapshots();
        }

        // ------------------------------------------------------------ 管理员委托管理（客户端管理员→房主改权限）

        /// <summary>管理员客户端调用：请房主把 targetActor 的权限设为 flags。</summary>
        internal static void SendAdminSet(int targetActor, Perm flags)
        {
            try
            {
                if (!Plugin.Enabled.Value || HostState.IsRealMaster || !PhotonNetwork.InRoom) return;
                PhotonNetwork.RaiseEvent(
                    AdminCode,
                    new object[] { ProtoTag, ProtocolVersion, targetActor, (int)flags },
                    new RaiseEventOptions { Receivers = ReceiverGroup.MasterClient },
                    SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] SendAdminSet: " + ex.Message);
            }
        }

        private static void OnAdminCmd(EventData e)
        {
            if (!HostState.IsRealMaster || !PhotonNetwork.InRoom) return;
            Photon.Realtime.Player? sender = PhotonNetwork.CurrentRoom?.GetPlayer(e.Sender);
            if (sender == null) return;
            if (!PermissionStore.Has(sender, Perm.All))
            {
                Plugin.Log.LogInfo($"[hostpermission] 拒绝非管理员的权限管理请求，来自 {sender.NickName} ({sender.UserId})");
                return;
            }
            if (e.CustomData is not object[] a || a.Length < 4) return;
            if (a[0] is not string tag || tag != ProtoTag) return;
            if (a[1] is not int proto) return;
            if (a[2] is not int targetActor || a[3] is not int flagsInt) return;

            Photon.Realtime.Player? target = PhotonNetwork.CurrentRoom?.GetPlayer(targetActor);
            if (target == null || target.IsMasterClient) return;

            Perm flags = (Perm)flagsInt & Perm.All;
            PermissionStore.Set(target, flags);
            Plugin.Log.LogInfo($"[hostpermission] 管理员 {sender.NickName} ({sender.UserId}) 设置 {target.NickName} ({target.UserId}) 权限 = {PermissionStore.FormatFlags(flags)}");
        }

        /// <summary>房主调用：把全房权限表发给所有「管理员」客户端（供它们的权限管理界面显示）。</summary>
        private static void BroadcastAdminSnapshots()
        {
            try
            {
                if (!HostState.IsRealMaster || !PhotonNetwork.InRoom) return;
                var room = PhotonNetwork.CurrentRoom;
                if (room == null || ClientKeys.Count == 0) return;

                var actors = new List<int>();
                var masks = new List<int>();
                var hs = new List<bool>();
                foreach (var kv in room.Players)
                {
                    var p = kv.Value;
                    actors.Add(p.ActorNumber);
                    masks.Add((int)PermissionStore.Get(p));
                    hs.Add(ClientKeys.ContainsKey(p.ActorNumber));
                }

                object[] payload = new object[]
                {
                    ProtoTag, ProtocolVersion,
                    actors.ToArray(), masks.ToArray(), hs.ToArray(),
                };
                var keys = new List<int>(ClientKeys.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    var p = room.GetPlayer(keys[i]);
                    if (p == null || !PermissionStore.Has(p, Perm.All)) continue;
                    PhotonNetwork.RaiseEvent(SnapshotCode, payload,
                        new RaiseEventOptions { TargetActors = new[] { keys[i] } }, SendOptions.SendReliable);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] BroadcastAdminSnapshots: " + ex.Message);
            }
        }

        private static void OnSnapshot(EventData e)
        {
            if (HostState.IsRealMaster) return;
            int master = PhotonNetwork.MasterClient?.ActorNumber ?? -1;
            if (master <= 0 || e.Sender != master) return;
            if (e.CustomData is not object[] a || a.Length < 5) return;
            if (a[0] is not string tag || tag != ProtoTag) return;
            if (a[1] is not int proto) return;
            if (a[2] is not int[] actors || a[3] is not int[] masks || a[4] is not bool[] hs) return;

            SnapMasks.Clear();
            SnapHandshaked.Clear();
            int n = Math.Min(actors.Length, Math.Min(masks.Length, hs.Length));
            for (int i = 0; i < n; i++)
            {
                SnapMasks[actors[i]] = (Perm)masks[i];
                if (hs[i]) SnapHandshaked.Add(actors[i]);
            }
        }

        /// <summary>该 actor 是否已经完成 SecureChannel 握手（收到过合法 Hello）。</summary>
        internal static bool HasHandshaked(int actor) => ClientKeys.ContainsKey(actor);

        internal static void Clear()
        {
            ClientKeys.Clear();
            SnapMasks.Clear();
            SnapHandshaked.Clear();
            HasState = false;
            Granted = false;
            HostAllows = true;
            LocalPerms = Perm.None;
            _nextHelloAt = 0f;
            _versionWarned = false;
        }
    }
}
