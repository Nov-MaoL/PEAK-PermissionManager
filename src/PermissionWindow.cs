using System;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using RPlayer = Photon.Realtime.Player;
using UnityEngine;

namespace HostPermission
{
    /// <summary>权限管理窗口（IMGUI，F10 开关）：房主直接管理；被设为管理员的玩家在客户端也能管理其他玩家的权限。</summary>
    internal static class PermissionWindow
    {
        internal static bool IsOpen { get; private set; }

        private static Rect _window = new Rect(140f, 120f, 900f, 500f);
        private static Vector2 _scroll;
        private static string _cleanResult = "";

        private static GUIStyle? _windowStyle, _labelStyle, _toggleStyle, _buttonStyle;
        private static Texture2D? _bgTexture;

        private static bool _waitingForKey;
        internal static bool WaitingForKey => _waitingForKey;

        internal static void Toggle() => IsOpen = !IsOpen;

        internal static void Close() { IsOpen = false; _waitingForKey = false; }

        private static void CaptureKey()
        {
            if (!_waitingForKey) return;
            Event e = Event.current;
            if (e == null) return;
            if (e.type == EventType.KeyDown && e.keyCode != KeyCode.None)
            {
                if (e.keyCode == KeyCode.Escape) { _waitingForKey = false; e.Use(); return; }
                SetMenuKey(e.keyCode);
                e.Use();
            }
            else if (e.type == EventType.MouseDown && e.button >= 0 && e.button <= 6)
            {
                SetMenuKey(KeyCode.Mouse0 + e.button);
                e.Use();
            }
        }

        private static void SetMenuKey(KeyCode k)
        {
            _waitingForKey = false;
            Plugin.MenuKey.Value = k;
            Plugin.Instance.Config.Save();
            Plugin.Log.LogInfo($"[hostpermission] 触发键已改为 {k}。");
        }

        private static Texture2D MakeTexture(Color c)
        {
            var t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        private static void EnsureStyles()
        {
            if (_labelStyle != null) return;

            _bgTexture = MakeTexture(new Color(0.06f, 0.07f, 0.10f, 0.96f));

            _windowStyle = new GUIStyle(GUI.skin.window);
            _windowStyle.normal.background = _bgTexture;
            _windowStyle.onNormal.background = _bgTexture;
            _windowStyle.normal.textColor = Color.white;
            _windowStyle.onNormal.textColor = Color.white;
            _windowStyle.fontStyle = FontStyle.Bold;

            _labelStyle = new GUIStyle(GUI.skin.label);
            _labelStyle.normal.textColor = new Color(0.95f, 0.97f, 1f);
            _labelStyle.hover.textColor = _labelStyle.normal.textColor;

            _toggleStyle = new GUIStyle(GUI.skin.toggle);
            _toggleStyle.normal.textColor = Color.white;
            _toggleStyle.onNormal.textColor = Color.white;
            _toggleStyle.hover.textColor = Color.white;
            _toggleStyle.onHover.textColor = Color.white;

            _buttonStyle = new GUIStyle(GUI.skin.button);
            _buttonStyle.normal.textColor = Color.white;
            _buttonStyle.hover.textColor = Color.white;
            _buttonStyle.active.textColor = Color.white;
            _buttonStyle.fontStyle = FontStyle.Bold;
        }

        internal static void Draw()
        {
            if (!IsOpen) return;
            EnsureStyles();
            CaptureKey();
            _window = GUILayout.Window(0x484F5354, _window, DrawWindow, Loc.T("win.title"), _windowStyle);
        }

        private static void DrawWindow(int id)
        {
            try
            {
                if (!PhotonNetwork.InRoom)
                {
                    GUILayout.Label(Loc.T("win.not_in_room"), _labelStyle);
                }
                else if (!HostState.IsRealMaster)
                {
                    if (SecureChannel.IsLocalAdmin)
                    {
                        GUILayout.Label(Loc.T("win.admin_hint"), _labelStyle);
                        GUILayout.Space(6);
                        DrawPlayerList(false);
                    }
                    else
                    {
                        GUILayout.Label(Loc.T("win.host_only"), _labelStyle);
                        GUILayout.Space(6);

                        // 客户端伪房主：默认等待房主授权；房主授予「伪房主」权限后默认开启
                        if (!PseudoHost.ClientGranted)
                            GUILayout.Label(Loc.T("pseudo.waiting"), _labelStyle);
                        else if (!PseudoHost.HostAllows)
                            GUILayout.Label(Loc.T("pseudo.host_disabled"), _labelStyle);
                        else
                        {
                            bool want = Plugin.ClientUsePseudoHost.Value;
                            bool next = GUILayout.Toggle(want, " " + Loc.T("pseudo.client_use"), _toggleStyle);
                            if (next != want)
                            {
                                Plugin.ClientUsePseudoHost.Value = next;
                                PseudoHost.Refresh();
                            }
                        }
                    }
                }
                else
                {
                    GUILayout.Label(Loc.T("win.hint"), _labelStyle);
                    GUILayout.Space(6);

                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(Loc.T("btn.clean_creatures"), _buttonStyle, GUILayout.Width(180)))
                    {
                        int removed = CreatureCleanup.CleanAll();
                        _cleanResult = Loc.F("clean.result", removed);
                    }
                    if (_cleanResult.Length > 0)
                        GUILayout.Label(_cleanResult, _labelStyle);
                    GUILayout.EndHorizontal();
                    GUILayout.Space(6);

                    DrawPlayerList(true);
                }

                GUILayout.Space(4);
                GUILayout.BeginHorizontal();
                GUILayout.Label(Loc.F("win.close", Plugin.MenuKey.Value), _labelStyle);
                if (_waitingForKey)
                    GUILayout.Label(Loc.T("win.waiting_key"), _labelStyle);
                else if (GUILayout.Button(Loc.T("btn.rebind_key"), _buttonStyle, GUILayout.Width(170)))
                    _waitingForKey = true;
                GUILayout.EndHorizontal();
            }
            catch (Exception ex)
            {
                GUILayout.Label("ERROR: " + ex.Message, _labelStyle);
            }

            GUI.DragWindow(new Rect(0f, 0f, 10000f, 24f));
        }

        /// <summary>hostMode：房主本机直接改 PermissionStore；false：管理员客户端经 SecureChannel 请房主改。</summary>
        private static void DrawPlayerList(bool hostMode)
        {
            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.Height(340));
            RPlayer[] players = PhotonNetwork.PlayerList;
            for (int i = 0; i < players.Length; i++)
            {
                RPlayer p = players[i];
                if (p.IsLocal) continue;
                if (!hostMode && p.IsMasterClient) continue;   // 管理员客户端不显示房主那一行

                Perm cur = hostMode ? PermissionStore.Get(p) : SecureChannel.GetSnapMask(p.ActorNumber);
                bool handshaked = hostMode ? SecureChannel.HasHandshaked(p.ActorNumber) : SecureChannel.IsSnapHandshaked(p.ActorNumber);

                GUILayout.BeginHorizontal();
                GUILayout.Label($"{p.NickName}  ({p.UserId})", _labelStyle, GUILayout.ExpandWidth(true));
                bool all = cur == Perm.All;
                if (GUILayout.Button((all ? "✓ " : "") + Loc.T("btn.admin"), _buttonStyle, GUILayout.Width(84)))
                    ApplySet(p, hostMode, all ? PermissionStore.DefaultPerm : Perm.All);
                if (GUILayout.Button(Loc.T("btn.clear"), _buttonStyle, GUILayout.Width(64)))
                    ApplySet(p, hostMode, PermissionStore.DefaultPerm);
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                for (int k = 0; k < PermissionStore.AllFlags.Length; k++)
                {
                    Perm flag = PermissionStore.AllFlags[k];
                    // 伪房主权限只发给「握手成功」的玩家：还没握手的行不显示该项
                    if (flag == Perm.PseudoHost && !handshaked) continue;
                    bool on = (cur & flag) == flag;
                    bool now = GUILayout.Toggle(on, Loc.T("perm." + PermissionStore.NameOf(flag)), _toggleStyle, GUILayout.Width(96));
                    if (now != on) ApplyToggle(p, hostMode, flag, cur);
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(2);
            }
            GUILayout.EndScrollView();
        }

        private static void ApplySet(RPlayer p, bool hostMode, Perm flags)
        {
            if (hostMode) PermissionStore.Set(p, flags);
            else SecureChannel.SendAdminSet(p.ActorNumber, flags);
        }

        private static void ApplyToggle(RPlayer p, bool hostMode, Perm flag, Perm cur)
        {
            Perm next = (cur & flag) == flag ? cur & ~flag : cur | flag;
            ApplySet(p, hostMode, next);
        }
    }

    /// <summary>PEAK 的 CursorHandler 每帧强制锁鼠标，窗口打开时要在它之后覆盖。</summary>
    [HarmonyPatch(typeof(CursorHandler), "Update")]
    internal static class CursorUnlockPatch
    {
        private static void Postfix()
        {
            if (!PermissionWindow.IsOpen) return;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
    }

    /// <summary>窗口打开时清空角色输入，避免光标解锁后相机乱转。</summary>
    [HarmonyPatch(typeof(CharacterInput), "Sample")]
    internal static class CharacterInputBlockPatch
    {
        [HarmonyPriority(Priority.Low)]
        private static void Postfix(CharacterInput __instance)
        {
            if (!PermissionWindow.IsOpen) return;

            __instance.lookInput = Vector2.zero;
            __instance.movementInput = Vector2.zero;

            __instance.jumpIsPressed = false;
            __instance.jumpWasPressed = false;
            __instance.crouchIsPressed = false;
            __instance.crouchToggleWasPressed = false;
            __instance.sprintIsPressed = false;
            __instance.sprintWasPressed = false;
            __instance.sprintToggleWasPressed = false;

            __instance.interactIsPressed = false;
            __instance.interactWasPressed = false;
            __instance.usePrimaryIsPressed = false;
            __instance.usePrimaryWasPressed = false;
            __instance.useSecondaryIsPressed = false;
            __instance.useSecondaryWasPressed = false;

            __instance.dropIsPressed = false;
            __instance.dropWasPressed = false;
            __instance.pingWasPressed = false;
            __instance.emoteIsPressed = false;

            __instance.scrollInput = 0f;
            __instance.scrollForwardIsPressed = false;
            __instance.scrollBackwardIsPressed = false;
        }
    }
}
