using System;
using System.Collections.Generic;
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
    /// Trapped Luggage（tony4twentys.Trapped_Luggage）房主端握手适配器。
    ///
    /// 没有请求-响应握手，也没有超时/重试：
    ///   - 客户端只广播 Presence(5)：{ magic, 2, (byte)5 }；
    ///   - 房主在新玩家进房时定向发 HostSettings(2)（TargetActors=[actor]）并广播 Presence；
    ///   - 房主进房 / 换主时向全体广播 HostSettings(2) + Presence；
    ///   - HostSettings 形如 { magic, 2, (byte)2, key1, val1, key2, val2, ... }，
    ///     键 = Section + "." + Key，共 141 对（规格书附录 A，默认值）。
    ///
    /// 真正的房主动作（开箱 -> RunTraps -> 199/3 CloneTrap 等）不在 199 协议里，
    /// 由原模组的 Luggage.OpenLuggageRPC Harmony Postfix 触发；本文件只负责握手。
    /// </summary>
    internal static class Adapter_TrappedLuggage
    {
        internal const string Guid = "tony4twentys.Trapped_Luggage";

        private const byte EventCode = 199;
        private const string Magic = "tony4twentys.Trapped_Luggage";
        private const int Protocol = 2;

        private const byte SubEruptionTiming = 1;
        private const byte SubHostSettings = 2;
        private const byte SubCloneTrap = 3;
        private const byte SubDynamiteNoCook = 4;
        private const byte SubPresence = 5;

        /// <summary>
        /// 规格书附录 A：原模组 _syncedConfig 的完整键值对（141 个键），
        /// 顺序 = Track 注册顺序；键 = Section + "." + Key，值类型（bool/int/float）与原 Bind 一致。
        /// </summary>
        private static readonly object[] SyncedConfig = new object[]
        {
            // ---- 全局开关
            "HostOnly.EnableHostOnlyTraps", true,
            "AllClients.EnableAllClientsTraps", true,
            "General.TrapRespawnStatue", false,
            "General.MaxTrapsPerLuggage", 1,
            "General.TrapChancePercent", 10,

            // ---- AntiGravSphere (HostOnly)
            "HostOnly.AntiGravSphereEnable", true,
            "HostOnly.AntiGravSphere_ChancePercent", 10,
            "HostOnly.AntiGravSphere_CountMin", 1,
            "HostOnly.AntiGravSphere_CountMax", 2,

            // ---- BeeSwarm (HostOnly)
            "HostOnly.BeeSwarmEnable", true,
            "HostOnly.BeeSwarm_ChancePercent", 10,
            "HostOnly.BeeSwarm_CountMin", 1,
            "HostOnly.BeeSwarm_CountMax", 2,
            "HostOnly.BeeSwarm_AngerDuration", 20f,

            // ---- Beetles (HostOnly)
            "HostOnly.BeetlesEnable", true,
            "HostOnly.Beetles_ChancePercent", 10,
            "HostOnly.Beetles_CountMin", 1,
            "HostOnly.Beetles_CountMax", 2,
            "HostOnly.Beetles_Lifetime", 30f,

            // ---- Dynamite (HostOnly)
            "HostOnly.DynamiteEnable", true,
            "HostOnly.Dynamite_ChancePercent", 10,
            "HostOnly.Dynamite_CountMin", 1,
            "HostOnly.Dynamite_CountMax", 2,
            "HostOnly.Dynamite_FuseSeconds", 0f,
            "HostOnly.Dynamite_CookItemsOnExplode", false,

            // ---- Frogs (HostOnly)
            "HostOnly.FrogsEnable", true,
            "HostOnly.Frogs_ChancePercent", 10,
            "HostOnly.Frogs_CountMin", 1,
            "HostOnly.Frogs_CountMax", 2,
            "HostOnly.Frogs_Lifetime", 30f,

            // ---- GhostBall (AllClients)
            "AllClients.GhostBallEnable", true,
            "AllClients.GhostBall_ChancePercent", 10,
            "AllClients.GhostBall_Lifetime", 45f,
            "AllClients.GhostBall_SpawnDelay", 1f,
            "AllClients.GhostBall_SpawnDistanceAhead", 1f,
            "AllClients.GhostBall_SpawnHeightOffset", 1.5f,
            "AllClients.GhostBall_FaceTargetSeconds", 0.55f,
            "AllClients.GhostBall_ChargeSpeedMultiplier", 3.5f,
            "AllClients.GhostBall_AlsoBurstFogGhosts", true,

            // ---- Mandrakes (HostOnly)
            "HostOnly.MandrakesEnable", true,
            "HostOnly.Mandrakes_ChancePercent", 10,
            "HostOnly.Mandrakes_CountMin", 1,
            "HostOnly.Mandrakes_CountMax", 2,

            // ---- MushroomZombies (HostOnly)
            "HostOnly.MushroomZombiesEnable", true,
            "HostOnly.MushroomZombies_ChancePercent", 10,
            "HostOnly.MushroomZombies_CountMin", 1,
            "HostOnly.MushroomZombies_CountMax", 2,
            "HostOnly.MushroomZombies_Lifetime", 60f,
            "HostOnly.MushroomZombies_ForcedChaseTime", 60f,

            // ---- Ravens (AllClients)
            "AllClients.RavensEnable", true,
            "AllClients.Ravens_ChancePercent", 10,
            "AllClients.Ravens_CountMin", 2,
            "AllClients.Ravens_CountMax", 4,
            "AllClients.Ravens_AlsoBurstRavenParticles", true,
            "AllClients.Ravens_FlyAwayLifetime", 6f,

            // ---- Scorpions (HostOnly)
            "HostOnly.ScorpionsEnable", true,
            "HostOnly.Scorpions_ChancePercent", 10,
            "HostOnly.Scorpions_CountMin", 1,
            "HostOnly.Scorpions_CountMax", 2,
            "HostOnly.Scorpions_Lifetime", 30f,

            // ---- Scoutmaster (HostOnly)
            "HostOnly.ScoutmasterEnable", true,
            "HostOnly.Scoutmaster_ChancePercent", 10,
            "HostOnly.Scoutmaster_CountMin", 1,
            "HostOnly.Scoutmaster_CountMax", 2,
            "HostOnly.Scoutmaster_ForcedChaseTime", 60f,

            // ---- Condors (AllClients)
            "AllClients.CondorsEnable", true,
            "AllClients.Condors_ChancePercent", 10,
            "AllClients.Condors_HeightAbovePlayer", 1f,
            "AllClients.Condors_LoopRadius", 10f,
            "AllClients.Condors_NestHeight", 100f,
            "AllClients.Condors_Lifetime", 25f,

            // ---- TickTrap (HostOnly)
            "HostOnly.TickTrapEnable", true,
            "HostOnly.TickTrap_ChancePercent", 10,
            "HostOnly.TickTrap_CountMin", 1,
            "HostOnly.TickTrap_CountMax", 2,

            // ---- Tornado (HostOnly)
            "HostOnly.TornadoEnable", true,
            "HostOnly.Tornado_ChancePercent", 10,
            "HostOnly.Tornado_CountMin", 1,
            "HostOnly.Tornado_CountMax", 1,
            "HostOnly.Tornado_Lifetime", 5f,

            // ---- Tumbleweeds (AllClients)
            "AllClients.TumbleweedsEnable", true,
            "AllClients.Tumbleweeds_ChancePercent", 10,
            "AllClients.Tumbleweeds_CountMin", 1,
            "AllClients.Tumbleweeds_CountMax", 2,

            // ---- ArrowTraps (AllClients)
            "AllClients.ArrowTrapsEnable", true,
            "AllClients.ArrowTraps_ChancePercent", 10,
            "AllClients.ArrowTraps_CountMin", 1,
            "AllClients.ArrowTraps_CountMax", 2,

            // ---- Eruptions (AllClients)
            "AllClients.EruptionsEnable", true,
            "AllClients.Eruptions_ChancePercent", 10,
            "AllClients.Eruptions_WindupSpeed", 1f,
            "AllClients.Eruptions_SkipAheadSeconds", 1f,

            // ---- ExplodingMushrooms (AllClients)
            "AllClients.ExplodingMushroomsEnable", true,
            "AllClients.ExplodingMushrooms_ChancePercent", 10,
            "AllClients.ExplodingMushrooms_CountMin", 1,
            "AllClients.ExplodingMushrooms_CountMax", 2,

            // ---- FlashPlant (AllClients)
            "AllClients.FlashPlantEnable", true,
            "AllClients.FlashPlant_ChancePercent", 10,
            "AllClients.FlashPlant_CountMin", 1,
            "AllClients.FlashPlant_CountMax", 2,

            // ---- Flytraps (AllClients)
            "AllClients.FlytrapsEnable", true,
            "AllClients.Flytraps_ChancePercent", 10,
            "AllClients.Flytraps_CountMin", 1,
            "AllClients.Flytraps_CountMax", 2,

            // ---- Geysers (AllClients)
            "AllClients.GeysersEnable", true,
            "AllClients.Geysers_ChancePercent", 10,
            "AllClients.Geysers_CountMin", 1,
            "AllClients.Geysers_CountMax", 2,
            "AllClients.Geysers_KnockbackMultiplier", 1f,
            "AllClients.Geysers_VerticalKnockbackMultiplier", 1f,
            "AllClients.Geysers_ParticleSpeedMultiplier", 1f,
            "AllClients.Geysers_RangeMultiplier", 1f,

            // ---- Jellyfish (AllClients)
            "AllClients.JellyfishEnable", true,
            "AllClients.Jellyfish_ChancePercent", 10,
            "AllClients.Jellyfish_CountMin", 1,
            "AllClients.Jellyfish_CountMax", 2,

            // ---- PoisonMushrooms (AllClients)
            "AllClients.PoisonMushroomsEnable", true,
            "AllClients.PoisonMushrooms_ChancePercent", 10,
            "AllClients.PoisonMushrooms_CountMin", 1,
            "AllClients.PoisonMushrooms_CountMax", 2,

            // ---- Spiders (AllClients)
            "AllClients.SpidersEnable", true,
            "AllClients.Spiders_ChancePercent", 10,
            "AllClients.Spiders_HeightAbovePlayer", 5f,
            "AllClients.Spiders_DropDelay", 0.15f,
            "AllClients.Spiders_Lifetime", 8f,

            // ---- SpikeTraps (AllClients)
            "AllClients.SpikeTrapsEnable", true,
            "AllClients.SpikeTraps_ChancePercent", 10,
            "AllClients.SpikeTraps_CountMin", 1,
            "AllClients.SpikeTraps_CountMax", 2,

            // ---- Thorns (AllClients)
            "AllClients.ThornsEnable", true,
            "AllClients.Thorns_ChancePercent", 10,
            "AllClients.Thorns_ThornStatusCount", 4,
            "AllClients.Thorns_AlsoSpawnCactusBalls", true,
            "AllClients.Thorns_CactusBallCountMin", 1,
            "AllClients.Thorns_CactusBallCountMax", 2,

            // ---- TrickLuggage (AllClients)
            "AllClients.TrickLuggageEnable", true,
            "AllClients.TrickLuggage_ChancePercent", 10,

            // ---- Urchins (AllClients)
            "AllClients.UrchinsEnable", true,
            "AllClients.Urchins_ChancePercent", 10,
            "AllClients.Urchins_CountMin", 1,
            "AllClients.Urchins_CountMax", 2,
        };

        private static readonly object[] HostSettingsPayload = BuildHostSettingsPayload();
        private static readonly object[] PresencePayload = new object[] { Magic, Protocol, SubPresence };

        private static readonly HashSet<int> SentSettings = new HashSet<int>();
        private static Room? _room;
        private static int _masterId = 0;

        // ------------------------------------------------------------------ OnEvent

        /// <summary>
        /// 199 事件入口（仅真实房主生效）。首部严格校验 magic / 协议 2 / 子命令 byte。
        /// 原协议没有“客户端请求房主执行”的子命令：
        ///   - 5 Presence：纯握手广播，不校验授权；若还没给该玩家发过配置则补发一次 HostSettings(2)；
        ///   - 1 EruptionTiming：任意端广播的本地时序调整，要影响房主本地前必须 Allowed；
        ///   - 2/3/4 原方向是房主 -> 客户端，房主端收到了不应用、不转发。
        /// </summary>
        internal static void OnEvent(EventData e)
        {
            try
            {
                if (!Plugin.Enabled.Value || e == null || e.Code != EventCode) return;
                if (!PhotonNetwork.InRoom || PhotonNetwork.OfflineMode) return;
                if (!HostState.IsRealMaster) return;

                Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
                if (local == null || e.Sender <= 0 || e.Sender == local.ActorNumber) return;

                if (!(e.CustomData is object[] a) || a.Length < 3) return;
                if (!(a[0] is string magic) || !string.Equals(magic, Magic, StringComparison.Ordinal)) return;
                if (!TryInt(a[1], out int protocol) || protocol != Protocol) return;
                if (!TryByte(a[2], out byte sub)) return;

                switch (sub)
                {
                    case SubEruptionTiming:
                        OnEruptionTiming(e, a);
                        break;

                    case SubHostSettings:
                    case SubCloneTrap:
                    case SubDynamiteNoCook:
                        // 房主 -> 客户端的子命令；房主端收到直接忽略。
                        break;

                    case SubPresence:
                        if (a.Length == 3) OnPeerPresence(e.Sender);
                        break;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("Adapter_TrappedLuggage.OnEvent: " + ex);
            }
        }

        private static void OnEruptionTiming(EventData e, object[] a)
        {
            // 会改变房主本地喷发时序：只放行授权名单里的发送者。
            if (!AdapterUtil.Allowed(e.Sender, Perm.MobSpawn)) return;
            if (a.Length != 8) return;

            if (!TryFloat(a[3], out float x) || !TryFloat(a[4], out float y) || !TryFloat(a[5], out float z)) return;
            if (!TryFloat(a[6], out float speed) || !TryFloat(a[7], out float skip)) return;

            Vector3 pos = new Vector3(x, y, z);
            QueueInstalledEruptionTiming(pos, Mathf.Max(1f, speed), Mathf.Max(1f, skip));

            // TODO: 房主未装 Trapped Luggage 时没有 QueueEruptionTiming/ApplyEruptionTiming 可调，
            //       此处无法在房主本地复刻喷发时序（客户端收到后仍会自行应用）。
        }

        private static void OnPeerPresence(int actor)
        {
            Room? room = PhotonNetwork.CurrentRoom;
            if (room == null || actor <= 0 || room.GetPlayer(actor) == null) return;
            if (SentSettings.Contains(actor)) return;

            // 纯握手：只补发一次缺失的 HostSettings，不回复 Presence（原模组收到 Presence 也不回），避免回声。
            if (SendHostSettings(actor)) SentSettings.Add(actor);
        }

        // ------------------------------------------------------------------ Tick

        /// <summary>
        /// 每帧调用（仅真实房主生效）。等价于原模组的房间回调：
        ///   - 首次进房 / 换主：向全体广播 HostSettings(2) + Presence(5)；
        ///   - 之后每个新玩家进房：定向 HostSettings(2)（TargetActors=[actor]）+ 广播 Presence(5)。
        /// </summary>
        internal static void Tick()
        {
            try
            {
                if (!Plugin.Enabled.Value)
                {
                    ResetState();
                    return;
                }
                if (!PhotonNetwork.InRoom || PhotonNetwork.OfflineMode)
                {
                    ResetState();
                    return;
                }
                if (!HostState.IsRealMaster)
                {
                    ResetState();
                    return;
                }

                Room? room = PhotonNetwork.CurrentRoom;
                Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
                if (room == null || local == null) return;

                if (!ReferenceEquals(_room, room) || _masterId != room.MasterClientId)
                {
                    _room = room;
                    _masterId = room.MasterClientId;
                    SentSettings.Clear();

                    // 房主进房 / 换主：向全体广播一份 HostSettings 快照 + Presence。
                    bool broadcastOk = SendHostSettings(0);
                    BroadcastPresence();
                    if (broadcastOk) MarkCurrentPlayersSent();
                    return;
                }

                Photon.Realtime.Player[] players = PhotonNetwork.PlayerList;
                if (players == null) return;

                bool sentToAnyone = false;
                for (int i = 0; i < players.Length; i++)
                {
                    Photon.Realtime.Player? p = players[i];
                    if (p == null || p.IsLocal) continue;
                    if (SentSettings.Contains(p.ActorNumber)) continue;

                    // 新玩家进房：定向发 HostSettings(2)，随后广播 Presence(5)。
                    if (SendHostSettings(p.ActorNumber))
                    {
                        SentSettings.Add(p.ActorNumber);
                        sentToAnyone = true;
                    }
                }

                PruneSentSettings(room);

                if (sentToAnyone) BroadcastPresence();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("Adapter_TrappedLuggage.Tick: " + ex);
            }
        }

        private static void MarkCurrentPlayersSent()
        {
            Photon.Realtime.Player[] players = PhotonNetwork.PlayerList;
            if (players == null) return;
            for (int i = 0; i < players.Length; i++)
            {
                Photon.Realtime.Player? p = players[i];
                if (p != null && !p.IsLocal) SentSettings.Add(p.ActorNumber);
            }
        }

        private static void PruneSentSettings(Room room)
        {
            if (SentSettings.Count == 0) return;

            List<int>? absent = null;
            foreach (int actor in SentSettings)
            {
                if (room.GetPlayer(actor) == null)
                {
                    if (absent == null) absent = new List<int>();
                    absent.Add(actor);
                }
            }
            if (absent == null) return;
            for (int i = 0; i < absent.Count; i++) SentSettings.Remove(absent[i]);
        }

        // ------------------------------------------------------------------ 发送

        private static object[] BuildHostSettingsPayload()
        {
            object[] payload = new object[3 + SyncedConfig.Length];
            payload[0] = Magic;
            payload[1] = Protocol;
            payload[2] = SubHostSettings;
            Array.Copy(SyncedConfig, 0, payload, 3, SyncedConfig.Length);
            return payload;
        }

        /// <summary>targetActor &lt;= 0 时向全体广播（ReceiverGroup.All），否则定向 TargetActors=[targetActor]。</summary>
        private static bool SendHostSettings(int targetActor)
        {
            try
            {
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return false;

                RaiseEventOptions options = targetActor > 0
                    ? new RaiseEventOptions { TargetActors = new[] { targetActor } }
                    : new RaiseEventOptions { Receivers = ReceiverGroup.All };

                return PhotonNetwork.RaiseEvent(EventCode, HostSettingsPayload, options, SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("Adapter_TrappedLuggage.SendHostSettings: " + ex);
                return false;
            }
        }

        private static void BroadcastPresence()
        {
            try
            {
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return;
                PhotonNetwork.RaiseEvent(
                    EventCode,
                    PresencePayload,
                    new RaiseEventOptions { Receivers = ReceiverGroup.All },
                    SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("Adapter_TrappedLuggage.BroadcastPresence: " + ex);
            }
        }

        // ------------------------------------------------------------------ 本地喷发时序（反射原模组）

        private static void QueueInstalledEruptionTiming(Vector3 pos, float speed, float skip)
        {
            if (!AdapterUtil.Installed(Guid)) return;
            try
            {
                Type? type = AccessTools.TypeByName("TrappedLuggage.TrappedLuggagePlugin");
                if (type == null) return;

                System.Reflection.PropertyInfo? instanceProp = type.GetProperty("Instance",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                object? instance = instanceProp?.GetValue(null);
                if (instance == null) return;

                System.Reflection.MethodInfo? method = AccessTools.Method(type, "QueueEruptionTiming",
                    new[] { typeof(Vector3), typeof(float), typeof(float) });
                method?.Invoke(instance, new object[] { pos, speed, skip });
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("Adapter_TrappedLuggage.QueueEruptionTiming: " + ex);
            }
        }

        // ------------------------------------------------------------------ 工具

        private static bool TryInt(object? value, out int result)
        {
            switch (value)
            {
                case int v: result = v; return true;
                case byte v: result = v; return true;
                case short v: result = v; return true;
                case long v when v >= int.MinValue && v <= int.MaxValue: result = (int)v; return true;
                default: result = 0; return false;
            }
        }

        private static bool TryByte(object? value, out byte result)
        {
            switch (value)
            {
                case byte v: result = v; return true;
                case int v when v >= 0 && v <= 255: result = (byte)v; return true;
                default: result = 0; return false;
            }
        }

        private static bool TryFloat(object? value, out float result)
        {
            switch (value)
            {
                case float v: result = v; break;
                case double v: result = (float)v; break;
                case int v: result = v; break;
                case long v: result = v; break;
                default: result = 0f; return false;
            }
            return AdapterUtil.Finite(result);
        }

        private static void ResetState()
        {
            if (_room != null || _masterId != 0 || SentSettings.Count > 0)
            {
                _room = null;
                _masterId = 0;
                SentSettings.Clear();
            }
        }

        // ------------------------------------------------------------------ 房主权限闸门

        /// <summary>
        /// 原方法 TrappedLuggage.TrappedLuggagePlugin.OnEvent(EventData photonEvent) 的 Harmony 前缀：
        /// 只做判断，不执行任何原模组逻辑。
        ///   - 不是 199 / magic 或协议 2 不匹配 / sender 无效 → true（交回原模组自行忽略）；
        ///   - 199/1 EruptionTiming：与 OnEvent 的 OnEruptionTiming 一样先看 AdapterUtil.Allowed，
        ///     授权 → true（放行原模组执行），未授权 → false（拦掉）；
        ///   - 199/2 HostSettings、199/3 CloneTrap、199/4 DynamiteNoCook 是房主 → 客户端方向，
        ///     199/5 Presence 是纯握手 → 都不属于「需要房主权限的请求」，返回 true。
        /// 参数名 photonEvent 与原方法一致（按名注入）。
        /// </summary>
        private static bool GatePrefix(EventData photonEvent)
        {
            try
            {
                if (!Plugin.Enabled.Value) return true;
                if (photonEvent == null || photonEvent.Code != EventCode) return true;
                if (!PhotonNetwork.InRoom || PhotonNetwork.OfflineMode) return true;
                if (!HostState.IsRealMaster) return true;

                Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
                if (local == null || photonEvent.Sender <= 0 || photonEvent.Sender == local.ActorNumber) return true;

                // 与 OnEvent 相同的首部校验；不合法的事件不算「需要房主权限的请求」。
                if (!(photonEvent.CustomData is object[] a) || a.Length < 3) return true;
                if (!(a[0] is string magic) || !string.Equals(magic, Magic, StringComparison.Ordinal)) return true;
                if (!TryInt(a[1], out int protocol) || protocol != Protocol) return true;
                if (!TryByte(a[2], out byte sub)) return true;

                // 只有 EruptionTiming 会改变房主本地状态，OnEvent 里也只对这一条做了 Allowed 过滤。
                if (sub != SubEruptionTiming) return true;
            return AdapterUtil.Allowed(photonEvent.Sender, Perm.MobSpawn);
            }
            catch
            {
                // 闸门自身出错时放行，交给原模组按自己的逻辑处理（OnEvent 里还有它自己的 try/catch）。
                return true;
            }
        }

        internal static void InstallGates(Harmony harmony)
        {
            if (!AdapterUtil.Installed(Guid)) return;

            AdapterUtil.PatchPrefix(
                harmony,
                "TrappedLuggage.TrappedLuggagePlugin",
                "OnEvent",
                new[] { typeof(EventData) },
                typeof(Adapter_TrappedLuggage).GetMethod(
                    nameof(GatePrefix),
                    BindingFlags.Static | BindingFlags.NonPublic));
        }

        // ------------------------------------------------------------------ 已安装原模组的拦截

        /// <summary>
        /// 房主本地也装了 Trapped Luggage 时，拦掉它自己的 199 入口、握手/广播入口与开箱执行入口：
        ///   - OnEvent(EventData)：全部 199 子命令的接收入口
        ///   - BroadcastPresence / BroadcastHostSettings / BroadcastHostSettingsTo / ApplyHostSettingsSnapshot
        ///   - BroadcastCloneTrap / BroadcastCloneIfLocal / ReceiveCloneTrap / ApplyRemoteClone
        ///   - BroadcastEruptionTiming / BroadcastDynamiteNoCook / ReceiveDynamiteNoCook
        ///   - Luggage_OpenLuggageRPC_Patch.Postfix / HandleLuggageOpened / RunTraps
        /// 不拦生命周期回调（Awake/OnJoinedRoom/...）以及 QueueEruptionTiming / ApplyEruptionTiming
        /// （本适配器收到 199/1 后要反射调 QueueEruptionTiming）。
        ///
        /// TODO: 原模组的房主开箱抽陷阱（RunTraps）与 199/3、199/4、199/1 代播尚未在 HostPermission
        ///       里实现；当前拦截后，房主本地装了原模组时这些执行/同步入口不会工作。
        ///       后续要么补齐等价实现（按规格书 §4.6 六步抽陷阱 + 199/3 广播），要么只保留握手拦截。
        /// </summary>
        internal static void InstallBlocks(Harmony harmony)
        {
            try
            {
                if (!AdapterUtil.Installed(Guid)) return;

                const string PluginType = "TrappedLuggage.TrappedLuggagePlugin";

                // ---- 握手 / 事件 / 广播入口（规格书 §5.1）
                AdapterUtil.Block(harmony, PluginType, "OnEvent", new[] { typeof(EventData) });
                AdapterUtil.Block(harmony, PluginType, "BroadcastPresence", Type.EmptyTypes);
                AdapterUtil.Block(harmony, PluginType, "BroadcastHostSettings", Type.EmptyTypes);
                AdapterUtil.Block(harmony, PluginType, "BroadcastHostSettingsTo", new[] { typeof(int) });
                AdapterUtil.Block(harmony, PluginType, "ApplyHostSettingsSnapshot", new[] { typeof(object[]) });

                // 执行广播 / 接收：参数里含 Character 的签名拿不准，传 null 按名找。
                AdapterUtil.Block(harmony, PluginType, "BroadcastCloneIfLocal", null);
                AdapterUtil.Block(harmony, PluginType, "BroadcastCloneTrap", null);
                AdapterUtil.Block(harmony, PluginType, "ReceiveCloneTrap", new[] { typeof(object[]) });
                AdapterUtil.Block(harmony, PluginType, "ApplyRemoteClone", null);
                AdapterUtil.Block(harmony, PluginType, "BroadcastEruptionTiming",
                    new[] { typeof(Vector3), typeof(float), typeof(float) });
                AdapterUtil.Block(harmony, PluginType, "BroadcastDynamiteNoCook", new[] { typeof(int) });
                AdapterUtil.Block(harmony, PluginType, "ReceiveDynamiteNoCook", new[] { typeof(object[]) });

                // ---- 房主动作入口（规格书 §5.2）
                AdapterUtil.Block(harmony, "TrappedLuggage.Luggage_OpenLuggageRPC_Patch", "Postfix", null);
                AdapterUtil.Block(harmony, PluginType, "HandleLuggageOpened", null);
                AdapterUtil.Block(harmony, PluginType, "RunTraps", null);

                Plugin.Log.LogInfo("[hostpermission] Trapped Luggage 已安装 → 拦截它的 199 入口/握手广播/开箱执行入口。");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] Trapped Luggage InstallBlocks 失败: " + ex);
            }
        }
    }
}
