using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;
using RPlayer = Photon.Realtime.Player;

namespace HostPermission
{
    /// <summary>
    /// 房主权限管理（房主端） + 被授权客户端侧的「伪房主」兜底。
    ///
    /// 三层：
    ///   1. 直接发 RPC 的模组 → 房主端 ExecuteRpcRelayPatch 拦截并代播（白名单 5 个）。
    ///   2. 自制握手协议的模组 → HandshakeSpoof 伪造握手 + 接管请求（PEAK_MENU 193/194、
    ///      SimpleTeleportFix 198/197/199）。
    ///   3. 兜底 → 客户端也装本模组且被授权时，PseudoHost 让本机 IsMasterClient 变 true，
    ///      点亮其它模组里本地门控的房主分支。
    /// </summary>
    [BepInPlugin(Guid, Name, Version)]
    public sealed class Plugin : BaseUnityPlugin, IOnEventCallback, IInRoomCallbacks, IMatchmakingCallbacks
    {
        public const string Guid = "com.meow.hostpermission";
        public const string Name = "PermissionManager";
        public const string Version = "1.0.5";

        internal static Plugin Instance = null!;
        internal static ManualLogSource Log = null!;

        internal static ConfigEntry<bool> Enabled = null!;
        internal static ConfigEntry<KeyCode> MenuKey = null!;
        internal static ConfigEntry<string> Language = null!;
        internal static ConfigEntry<string> DefaultPermissions = null!;
        internal static ConfigEntry<bool> ClientUsePseudoHost = null!;

        private Harmony? _harmony;
        private bool _gatesInstalled;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            Enabled = Config.Bind("General", "Enabled", true, "启用房主权限代执行（仅房主生效）。");
            MenuKey = Config.Bind("General", "MenuKey", KeyCode.P, "打开/关闭权限管理窗口的按键（任意 KeyCode 名，如 P、F10、Mouse4；也可在窗口里改）。");
            Language = Config.Bind("General", "Language", "auto", "界面语言：auto / zh-CN / zh-TW / en");
            DefaultPermissions = Config.Bind("General", "DefaultPermissions", "ItemSpawn",
                "没有单独配置过的玩家默认拥有的权限（逗号分隔：Teleport,Status,ItemSpawn,Kick,PseudoHost；None = 全关）。");
            ClientUsePseudoHost = Config.Bind("PseudoHost", "ClientUse", true,
                "客户端开关：本机是否启用伪房主（还需要房主给该玩家授予「伪房主」权限）。");

            Loc.Init(Language.Value);
            PermissionStore.ApplyDefaultFromConfig(DefaultPermissions.Value);
            PermissionStore.Load();
            DefaultPermissions.SettingChanged += (_, __) =>
            {
                PermissionStore.ApplyDefaultFromConfig(DefaultPermissions.Value);
                PseudoHost.PublishGrant();
            };

            _harmony = new Harmony(Guid);
            _harmony.PatchAll(typeof(Plugin).Assembly);

            try
            {
                PhotonNetwork.AddCallbackTarget(this);
            }
            catch (Exception ex)
            {
                Log.LogWarning("AddCallbackTarget 失败: " + ex);
            }

            Log.LogInfo($"{Name} {Version} loaded (menuKey={MenuKey.Value}).");
        }

        private void Update()
        {

            if (!_gatesInstalled && _harmony != null)
            {
                _gatesInstalled = true;
                try { HostAuthorityGates.Install(_harmony); }
                catch (Exception ex) { Log.LogDebug("HostAuthorityGates.Install: " + ex); }
                try { PseudoHostReplyGuard.Install(_harmony); }
                catch (Exception ex) { Log.LogDebug("PseudoHostReplyGuard.Install: " + ex); }
            }

            try
            {
                if (!PermissionWindow.WaitingForKey && Input.GetKeyDown(MenuKey.Value))
                    PermissionWindow.Toggle();
            }
            catch (Exception ex)
            {
                Log.LogDebug("Update: " + ex);
            }

            try { HandshakeSpoof.Tick(); }
            catch (Exception ex) { Log.LogDebug("Tick: " + ex); }

            try { ModHandshakeSpoofs.Tick(); }
            catch (Exception ex) { Log.LogDebug("ModTick: " + ex); }

            try { SecureChannel.Tick(); }
            catch (Exception ex) { Log.LogDebug("SecureTick: " + ex); }
        }

        private void OnGUI()
        {
            try { PermissionWindow.Draw(); }
            catch (Exception ex) { Log.LogError("OnGUI: " + ex); }
        }

        private void OnDestroy()
        {
            PermissionWindow.Close();
            try { PhotonNetwork.RemoveCallbackTarget(this); } catch { }
            try { _harmony?.UnpatchSelf(); } catch { }
        }

        // ------------------------------------------------------------ Photon callbacks

        public void OnEvent(EventData photonEvent)
        {
            try { SecureChannel.OnEvent(photonEvent); }
            catch (Exception ex) { Log.LogDebug("SecureOnEvent: " + ex); }
            try { HandshakeSpoof.OnEvent(photonEvent); }
            catch (Exception ex) { Log.LogWarning("OnEvent: " + ex); }
        }

        public void OnPlayerEnteredRoom(RPlayer newPlayer)
        {
            // 有人新进房：很快重播一遍握手状态，兜住「只握手一次」的模组
            ModHandshakeSpoofs.RequestProactiveBroadcast();
        }

        public void OnPlayerLeftRoom(RPlayer otherPlayer)
        {
            if (otherPlayer != null) SecureChannel.OnPlayerLeft(otherPlayer.ActorNumber);
        }

        public void OnRoomPropertiesUpdate(Hashtable propertiesThatChanged)
        {
            PseudoHost.Refresh();
        }

        public void OnPlayerPropertiesUpdate(RPlayer targetPlayer, Hashtable changedProps) { }

        public void OnMasterClientSwitched(RPlayer newMasterClient)
        {
            PseudoHost.Refresh();
            if (HostState.IsRealMaster)
            {
                PseudoHost.PublishGrant();
                ModHandshakeSpoofs.RequestProactiveBroadcast();
            }
            else
            {
                SecureChannel.RequestHello();
            }
        }

        public void OnFriendListUpdate(List<FriendInfo> friendList) { }

        public void OnCreatedRoom()
        {
            PseudoHost.Refresh();
            if (HostState.IsRealMaster)
            {
                PseudoHost.PublishGrant();
                ModHandshakeSpoofs.RequestProactiveBroadcast();
            }
        }

        public void OnCreateRoomFailed(short returnCode, string message) { }

        public void OnJoinedRoom()
        {
            PseudoHost.Refresh();
            if (HostState.IsRealMaster)
            {
                PseudoHost.PublishGrant();
                ModHandshakeSpoofs.RequestProactiveBroadcast();
            }
            else
            {
                SecureChannel.RequestHello();
            }
        }

        public void OnJoinRoomFailed(short returnCode, string message) { }

        public void OnJoinRandomFailed(short returnCode, string message) { }

        public void OnLeftRoom()
        {
            PseudoHost.Clear();
            SecureChannel.Clear();
            ModHandshakeSpoofs.Reset();
        }
    }
}
