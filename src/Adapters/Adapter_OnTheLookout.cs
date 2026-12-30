using System;
using System.Collections.Generic;
using System.Reflection;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace HostPermission
{
    /// <summary>
    /// OnTheLookout（codesycamore.OnTheLookout 2.0.3）房主端协议适配器。
    /// 规格书：D:\DSH-Go\peak-market-scan\handshake_specs\OnTheLookout.md
    ///
    /// 握手不是 167 事件，而是 Photon CustomProperties：
    ///   玩家属性 otl.ver = "2.0.3"；
    ///   房间属性 otl.hver = "2.0.3"、otl.cfg = Hashtable、otl.roles = Hashtable。
    /// 167 事件（Msg）只处理客户端 → 房主的 TagClaim(1) 与 ChaserPreference(6)。
    /// </summary>
    internal static class Adapter_OnTheLookout
    {
        internal const string Guid = "codesycamore.OnTheLookout";

        private const string ModVersion = "2.0.3";
        private const byte EventCode = 167;

        private const byte MsgTagClaim = 1;
        private const byte MsgNotice = 2;
        private const byte MsgChaserPreference = 6;
        private const byte NoticeCaptured = 1;

        private const string PlayerVersionKey = "otl.ver";
        private const string HostVersionKey = "otl.hver";
        private const string ConfigKey = "otl.cfg";
        private const string RolesKey = "otl.roles";
        private const string RoundKey = "otl.round";
        private const string FreezeKey = "otl.frz";

        private const float CaptureCooldownSeconds = 2f;
        private const float DefaultTagMaxDistance = 5f;
        private const float DefaultCampfireSafeRadius = 15f;

        private static readonly Dictionary<int, float> LastCapture = new Dictionary<int, float>();
        private static readonly HashSet<int> ChaserVolunteers = new HashSet<int>();
        private static Room? _lastRoom;
        private static float _nextPropertyAttempt;

        // ------------------------------------------------------------ 统一入口

        internal static void OnEvent(EventData e)
        {
            try
            {
                if (!Plugin.Enabled.Value || e == null) return;
                if (e.Code != EventCode) return;
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return;

                if (e.CustomData is not object[] a || a.Length == 0 || a[0] is not byte msg) return;
                if (!EnsureRoom()) return;

                if (msg == MsgTagClaim)
                {
                    // 客户端请房主代做：先按授权名单过滤。
            if (!AdapterUtil.Allowed(e.Sender, Perm.Status)) return;
                    HandleTagClaim(e.Sender, a);
                }
                else if (msg == MsgChaserPreference)
                {
            // ChaserPreference 只是偏好设置，不做权限拦截
                    HandleChaserPreference(e.Sender, a);
                }
                // 其它 Msg（2/4/5/7/8/9/10/11）是房主 → 客户端的下行消息，房主端不处理。
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] OnTheLookout.OnEvent: " + ex);
            }
        }

        internal static void Tick()
        {
            try
            {
                if (!Plugin.Enabled.Value || !PhotonNetwork.InRoom || !HostState.IsRealMaster) return;
                if (!EnsureRoom()) return;

                float now = Time.unscaledTime;
                if (now < _nextPropertyAttempt) return;
                _nextPropertyAttempt = now + 1f;

                EnsureHandshakeProperties();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] OnTheLookout.Tick: " + ex);
            }
        }

        private static bool EnsureRoom()
        {
            Room? room = PhotonNetwork.CurrentRoom;
            if (room == null) return false;
            if (!object.ReferenceEquals(room, _lastRoom))
            {
                _lastRoom = room;
                LastCapture.Clear();
                ChaserVolunteers.Clear();
                _nextPropertyAttempt = 0f;
            }
            return true;
        }

        // ------------------------------------------------------------ 属性握手

        private static void EnsureHandshakeProperties()
        {
            // 房主自己的玩家属性：客户端 / 房主据此判断版本是否匹配（规格书 §2.2 / §3.1）。
            Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
            if (local != null)
            {
                object? ver = GetValue(local.CustomProperties, PlayerVersionKey);
                if (ver is not string text || text != ModVersion)
                    local.SetCustomProperties(new Hashtable { { PlayerVersionKey, ModVersion } });
            }

            Room? room = PhotonNetwork.CurrentRoom;
            if (room == null) return;

            Hashtable? props = room.CustomProperties;
            var set = new Hashtable();

            object? hver = GetValue(props, HostVersionKey);
            if (hver is not string hostText || hostText != ModVersion)
                set[HostVersionKey] = ModVersion;

            // otl.cfg 非 null 是客户端 ChaserPreference.Available 的直接条件。
            object? cfg = GetValue(props, ConfigKey);
            if (cfg is not Hashtable)
                set[ConfigKey] = CreateDefaultConfig();

            // otl.roles 缺失时客户端默认所有人 Runner；写空表即可满足“房主在跑本模组”。
            object? roles = GetValue(props, RolesKey);
            if (roles is not Hashtable)
                set[RolesKey] = new Hashtable();

            if (set.Count > 0)
                room.SetCustomProperties(set);
        }

        private static Hashtable CreateDefaultConfig()
        {
            // 与 OnTheLookout 2.0.3 的默认配置一致的最小集合（键为 ConfigSync.KeyOf 的 Section.Key）。
            return new Hashtable
            {
                { "2. Round.ChaserPreferenceEnabled", true },
                { "4. Tag.TagMaxDistance", DefaultTagMaxDistance },
                { "4. Tag.TagPassedOutRunners", true },
                { "4. Tag.MilkProtectsFromCapture", true },
                { "5. SafeZones.CampfireSafeRadius", DefaultCampfireSafeRadius },
                { "5. SafeZones.SafeZoneRequiresLit", false },
                { "5. SafeZones.PeakSafeZone", true },
            };
        }

        // ------------------------------------------------------------ TagClaim(1)

        private static void HandleTagClaim(int sender, object[] a)
        {
            if (a.Length < 3) return;
            if (a[1] is not int chaserActor || a[2] is not int runnerActor) return;
            if (sender <= 0 || sender != chaserActor || runnerActor <= 0 || chaserActor == runnerActor) return;

            // 复刻 TagSystem.HostHandleClaim 的房主端校验（规格书 §4.1）。
            if (!IsChasing()) return;

            if (!PlayerHandler.TryGetCharacter(chaserActor, out Character chaser) || chaser == null) return;
            if (!PlayerHandler.TryGetCharacter(runnerActor, out Character runner) || runner == null) return;
            if (!BelongsTo(chaser, chaserActor) || !BelongsTo(runner, runnerActor)) return;
            if (!IsRole(chaser, chaserActor, 2) || !IsRole(runner, runnerActor, 1)) return;

            if (chaser.data == null || runner.data == null) return;
            if (chaser.data.dead || chaser.data.passedOut || IsFrozen(chaserActor)) return;
            if (runner.data.dead) return;
            if (runner.data.passedOut && !GetBoolConfig("4. Tag.TagPassedOutRunners", true)) return;
            if (LastCapture.TryGetValue(runnerActor, out float last) && Time.time - last < CaptureCooldownSeconds) return;

            if (GetBoolConfig("4. Tag.MilkProtectsFromCapture", true) && HasMilkProtection(runner)) return;

            Vector3 chaserCenter = chaser.Center;
            Vector3 runnerCenter = runner.Center;
            if (!FiniteVector(chaserCenter) || !FiniteVector(runnerCenter)) return;
            if (IsInSafeZone(runnerCenter)) return;

            float maxDistance = GetFloatConfig("4. Tag.TagMaxDistance", DefaultTagMaxDistance);
            if (!AdapterUtil.Finite(maxDistance) || maxDistance <= 0f) maxDistance = DefaultTagMaxDistance;
            float distance = Vector3.Distance(chaserCenter, runnerCenter);
            if (!AdapterUtil.Finite(distance) || distance > maxDistance) return;

            LastCapture[runnerActor] = Time.time;

            PhotonView? view = runner.photonView;
            if (view != null)
            {
                try
                {
                    view.RPC("RPCA_Die", RpcTarget.All, Array.Empty<object>());
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogDebug("[hostpermission] OnTheLookout RPCA_Die RPC: " + ex);
                }
            }

            PhotonNetwork.RaiseEvent(
                EventCode,
                new object[] { MsgNotice, NoticeCaptured, chaserActor, runnerActor },
                new RaiseEventOptions { Receivers = ReceiverGroup.All },
                SendOptions.SendReliable);

            Plugin.Log.LogInfo($"[hostpermission] OnTheLookout TagClaim 代执行：{chaserActor} → {runnerActor}");
        }

        // ------------------------------------------------------------ ChaserPreference(6)

        private static void HandleChaserPreference(int sender, object[] a)
        {
            if (a.Length < 2) return;
            if (a[1] is not byte pref || pref > 1) return;   // ChaserPref: Runner=0, Chaser=1
            if (sender <= 0) return;

            if (pref == 1) ChaserVolunteers.Add(sender);
            else ChaserVolunteers.Remove(sender);

            // TODO: 规格书 §4.2 只要求 HostSet 记录志愿者集合；真正的角色分配
            //       （RoleManager.AssignFromPreferences → otl.roles）与回合管理未复刻。
            Plugin.Log.LogDebug($"[hostpermission] OnTheLookout ChaserPreference actor={sender} pref={pref} volunteers={ChaserVolunteers.Count}");
        }

        // ------------------------------------------------------------ 房主端状态（从房间属性复刻）

        private static bool IsChasing()
        {
            if (!PhotonNetwork.InRoom) return false;
            if (!TryGetRound(out int state, out long chaseStart)) return false;
            return state == 1 && PhotonNetwork.ServerTimestamp >= chaseStart;
        }

        private static bool IsRoundActive()
        {
            if (!PhotonNetwork.InRoom) return false;
            if (!TryGetRound(out int state, out _)) return false;
            if (state != 1 && state != 2) return false;   // Active=1, LegComplete=2
            Character? local = Character.localCharacter;
            return local == null || !local.inAirport;
        }

        private static bool TryGetRound(out int state, out long chaseStart)
        {
            state = 0;
            chaseStart = 0;
            Hashtable? props = PhotonNetwork.CurrentRoom?.CustomProperties;
            if (props == null || !props.TryGetValue(RoundKey, out object value)) return false;
            if (value is not int[] round || round.Length != 6) return false;

            state = round[0];
            chaseStart = (long)round[1] + round[2] + round[3];   // legStart + revealMs + headStartMs
            return true;
        }

        private static int GetRole(int actor)
        {
            // Role: Runner=1, Chaser=2；未记录时 RoleManager.RoleOf 默认 Runner。
            if (!TryGetRoomTable(RolesKey, out Hashtable roles)) return 1;
            if (!roles.TryGetValue(actor, out object value)) return 1;
            if (value is byte b) return b;
            if (value is int i) return i;
            return 1;
        }

        private static bool IsRole(Character c, int actor, int wantRole)
        {
            if (c == null || c.isBot || !IsRoundActive()) return false;
            return GetRole(actor) == wantRole;
        }

        private static bool IsFrozen(int actor)
        {
            if (!TryGetRoomTable(FreezeKey, out Hashtable frz)) return false;
            if (!frz.TryGetValue(actor, out object value)) return false;
            if (value is not int[] entry || entry.Length != 2) return false;
            return (long)entry[0] - PhotonNetwork.ServerTimestamp > 0;   // FrozenUntil
        }

        private static bool BelongsTo(Character c, int actor)
        {
            PhotonView? view = c.photonView;
            if (view == null) return false;
            Photon.Realtime.Player? owner = view.Owner;
            if (owner != null) return owner.ActorNumber == actor;
            return view.OwnerActorNr == actor;
        }

        private static bool HasMilkProtection(Character c)
        {
            if (c == null || c.refs == null || c.refs.afflictions == null) return false;
            List<Peak.Afflictions.Affliction>? list = c.refs.afflictions.afflictionList;
            if (list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Peak.Afflictions.Affliction_Invincibility inv && inv.isFromMilk) return true;
            }
            return false;
        }

        private static bool IsInSafeZone(Vector3 position)
        {
            // 复刻 SafeZoneSystem.IsSafe：安全区判定只在回合进行中生效。
            // TODO: 原模组 SafeZoneSystem.Enabled 来自本地 EnableSafeZones 配置；这里默认按启用处理。
            if (!IsRoundActive()) return false;

            float radius = GetFloatConfig("5. SafeZones.CampfireSafeRadius", DefaultCampfireSafeRadius);
            if (!AdapterUtil.Finite(radius) || radius < 0f) radius = DefaultCampfireSafeRadius;
            bool requiresLit = GetBoolConfig("5. SafeZones.SafeZoneRequiresLit", false);

            Campfire[] campfires = UnityEngine.Object.FindObjectsByType<Campfire>(FindObjectsSortMode.None);
            for (int i = 0; i < campfires.Length; i++)
            {
                Campfire fire = campfires[i];
                if (fire == null || !fire.isActiveAndEnabled) continue;
                if (requiresLit && (int)fire.state != 1) continue;   // FireState.Lit = 1
                Vector3 firePos = fire.transform.position;
                if (!FiniteVector(firePos)) continue;
                if (Vector3.Distance(firePos, position) <= radius) return true;
            }

            if (GetBoolConfig("5. SafeZones.PeakSafeZone", true))
            {
                MountainProgressHandler? progress = Zorro.Core.Singleton<MountainProgressHandler>.Instance;
                if (progress != null && progress.IsAtPeak(position)) return true;
            }
            return false;
        }

        private static bool TryGetRoomTable(string key, out Hashtable table)
        {
            table = null!;
            Hashtable? props = PhotonNetwork.CurrentRoom?.CustomProperties;
            if (props == null || !props.TryGetValue(key, out object value)) return false;
            if (value is not Hashtable result) return false;
            table = result;
            return true;
        }

        private static bool TryGetConfig(string key, out object value)
        {
            value = null!;
            return TryGetRoomTable(ConfigKey, out Hashtable cfg) && cfg.TryGetValue(key, out value);
        }

        private static bool GetBoolConfig(string key, bool fallback)
        {
            return TryGetConfig(key, out object value) && value is bool b ? b : fallback;
        }

        private static float GetFloatConfig(string key, float fallback)
        {
            if (!TryGetConfig(key, out object value)) return fallback;
            float result;
            if (value is float f) result = f;
            else if (value is int i) result = i;
            else if (value is double d) result = (float)d;
            else return fallback;
            return AdapterUtil.Finite(result) ? result : fallback;
        }

        private static object? GetValue(Hashtable? table, string key)
        {
            if (table == null) return null;
            return table.TryGetValue(key, out object value) ? value : null;
        }

        private static bool FiniteVector(Vector3 v)
        {
            return AdapterUtil.Finite(v.x) && AdapterUtil.Finite(v.y) && AdapterUtil.Finite(v.z);
        }

        // ------------------------------------------------------------ 房主本地已装原模组时的拦截

        internal static void InstallBlocks(Harmony harmony)
        {
            try
            {
                if (harmony == null) return;
                if (!AdapterUtil.Installed(Guid)) return;

                Type[] eventArgs = new[] { typeof(EventData) };
                Type[] playerArgs = new[] { typeof(Photon.Realtime.Player) };
                Type[] playerPropsArgs = new[] { typeof(Photon.Realtime.Player), typeof(Hashtable) };

                // 入站 167 分发 / 出站 167 发送与 Notice 广播（规格书 §5）
                AdapterUtil.Block(harmony, "OnTheLookout.Core.ModNetwork", "OnEvent", eventArgs);
                AdapterUtil.Block(harmony, "OnTheLookout.Core.Net", "Send", null);
                AdapterUtil.Block(harmony, "OnTheLookout.Core.ModNetwork", "Broadcast", null);

                // 入房 / 换主 / 玩家事件：阻止写 otl.* 属性、版本检查、踢人和本地 ModInstalled 通知
                AdapterUtil.Block(harmony, "OnTheLookout.Core.ModNetwork", "OnJoinedRoom", Type.EmptyTypes);
                AdapterUtil.Block(harmony, "OnTheLookout.Core.ModNetwork", "OnPlayerEnteredRoom", playerArgs);
                AdapterUtil.Block(harmony, "OnTheLookout.Core.ModNetwork", "OnPlayerPropertiesUpdate", playerPropsArgs);
                AdapterUtil.Block(harmony, "OnTheLookout.Core.ModNetwork", "OnMasterClientSwitched", playerArgs);
                AdapterUtil.Block(harmony, "OnTheLookout.Core.ModNetwork", "CheckVersionLater", playerArgs);

                // 房主 tick 与抓人/偏好执行入口
                AdapterUtil.Block(harmony, "OnTheLookout.Core.ModNetwork", "Update", Type.EmptyTypes);
                AdapterUtil.Block(harmony, "OnTheLookout.Modules.TagSystem", "HostHandleClaim", new[] { typeof(int), typeof(int), typeof(int) });
                AdapterUtil.Block(harmony, "OnTheLookout.Modules.TagSystem", "CastFinishedPrefix", new[] { typeof(CharacterInteractible), typeof(Character) });
                AdapterUtil.Block(harmony, "OnTheLookout.Modules.TagSystem", "InteractPrefix", new[] { typeof(CharacterInteractible), typeof(Character) });
                AdapterUtil.Block(harmony, "OnTheLookout.Modules.TagSystem", "SendProgress", new[] { typeof(Character), typeof(int), typeof(int) });
                AdapterUtil.Block(harmony, "OnTheLookout.Core.ChaserPreference", "HostSet", null);
                AdapterUtil.Block(harmony, "OnTheLookout.Core.ChaserPreference", "LocalTick", Type.EmptyTypes);
                AdapterUtil.Block(harmony, "OnTheLookout.Core.ChaserPreference", "SetLocal", null);

                // 配置与角色发布
                AdapterUtil.Block(harmony, "OnTheLookout.Core.ConfigSync", "Publish", Type.EmptyTypes);
                AdapterUtil.Block(harmony, "OnTheLookout.Core.RoleManager", "AssignFromPreferences", Type.EmptyTypes);
                AdapterUtil.Block(harmony, "OnTheLookout.Core.RoleManager", "SetRole", null);
                AdapterUtil.Block(harmony, "OnTheLookout.Core.RoleManager", "Publish", Type.EmptyTypes);

                // TODO: 原模组房主其余玩法（RoundManager.HostTick、RewardSystem、ZombieHunt、
                //       完整回合/角色分配与本地 TagClaim 代执行）未由 HostPermission 复刻；
                //       TagClaim 目前只在房间属性 otl.round 已由他处发布为 Active/Chasing 时才会通过。
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] OnTheLookout.InstallBlocks: " + ex);
            }
        }

        // ------------------------------------------------------------ 房主权限闸门（房主本地已装原模组时）

        /// <summary>
        /// 原模组总事件入口 OnTheLookout.Core.ModNetwork.OnEvent(EventData photonEvent) 的 Harmony 前缀。
        /// 握手/下行广播/本地玩法沿原有逻辑运行；只有客户端 → 房主的 TagClaim(1) / ChaserPreference(6)
        /// 需要房主权限：未授权拦掉，授权放行原模组执行（只判断，不执行副作用）。
        /// </summary>
        private static bool GatePrefix(EventData photonEvent)
        {
            try
            {
                if (!Plugin.Enabled.Value || photonEvent == null) return true;
                if (photonEvent.Code != EventCode) return true;
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return true;

                if (photonEvent.CustomData is not object[] a || a.Length == 0 || a[0] is not byte msg) return true;

                if (msg == MsgTagClaim)
                {
                    // 与 HandleTagClaim 的输入校验一致（只判 payload/发送者身份，玩法状态仍由原模组校验）。
                    if (a.Length < 3) return false;
                    if (a[1] is not int chaserActor || a[2] is not int runnerActor) return false;
                    if (photonEvent.Sender <= 0 || photonEvent.Sender != chaserActor
                        || runnerActor <= 0 || chaserActor == runnerActor) return false;
            return AdapterUtil.Allowed(photonEvent.Sender, Perm.Status);
                }

                if (msg == MsgChaserPreference)
                {
                    // 与 HandleChaserPreference 的输入校验一致。
                    if (a.Length < 2) return false;
                    if (a[1] is not byte pref || pref > 1) return false;
                    if (photonEvent.Sender <= 0) return false;
            return true;
                }

                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] OnTheLookout.GatePrefix: " + ex);
                return true;
            }
        }

        internal static void InstallGates(Harmony harmony)
        {
            try
            {
                if (harmony == null) return;
                if (!AdapterUtil.Installed(Guid)) return;

                AdapterUtil.PatchPrefix(
                    harmony,
                    "OnTheLookout.Core.ModNetwork",
                    "OnEvent",
                    new[] { typeof(EventData) },
                    typeof(Adapter_OnTheLookout).GetMethod(nameof(GatePrefix), BindingFlags.Static | BindingFlags.NonPublic));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] OnTheLookout.InstallGates: " + ex);
            }
        }
    }
}
