using System;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace HostPermission
{
    /// <summary>
    /// PEAK-MX（com.maxkir041.peakmx，1.1.2）房主端握手适配器。
    /// 规格书：D:\DSH-Go\peak-market-scan\handshake_specs\PEAK-MX.md
    ///
    /// PEAK-MX 1.1.2 没有「客户端→房主」的握手请求协议，房主「装了模组」完全靠属性体现：
    ///   - 房间属性 Room.CustomProperties：pmx_ac(bool) / pmx_ac_lock(bool) / pmx_ac_host(int) / pmx_ac_ver("1.1.2")
    ///   - 玩家属性 Player.CustomProperties：pmx_ver = "1.1.2"
    /// 本适配器每 2s 检查一次房间属性、每 10s 检查一次玩家属性，只在缺失/不一致时才写。
    ///
    /// 172（MX_AHG）是房主发起的 Challenge，171（PMX_VOICE）是语音广播，两者都不是客户端请求，
    /// 本适配器不做应答。
    /// </summary>
    internal static class Adapter_PeakMx
    {
        internal const string Guid = "com.maxkir041.peakmx";

        private const string PmxVersion = "1.1.2";

        // 房间/玩家属性键（规格书 §2.3 / §2.4）
        private const string RoomAcKey = "pmx_ac";
        private const string RoomLockKey = "pmx_ac_lock";
        private const string RoomHostKey = "pmx_ac_host";
        private const string RoomVerKey = "pmx_ac_ver";
        private const string PlayerVerKey = "pmx_ver";

        // 冒充房主装了 PEAK-MX 的精确值（规格书 §3.1 / 附录 A.2）：
        //   pmx_ac      = false：客户端 ClientToolsLocked 要求 pmx_ac=true && pmx_ac_lock=true，
        //                        所以不锁任何人的工具；UI 仍因 pmx_ac_ver 非空显示 "PEAK-MX: 1.1.2"。
        //   pmx_ac_lock = true ：与 PEAK-MX 默认配置一致；在 pmx_ac=false 下不会触发工具锁。
        //                        若要更保守可改 false（同样不锁）。
        //   pmx_ac_host = 当前真实房主的 actor 号。
        //   pmx_ac_ver  = "1.1.2"。
        //   pmx_ver     = "1.1.2"（只在玩家列表里显示，不参与工具锁判定）。
        private const bool PublishAntiCheatEnabled = false;
        private const bool PublishLockClients = true;

        private const float RoomCheckIntervalSeconds = 2f;
        private const float PlayerCheckIntervalSeconds = 10f;

        // 事件码（仅用于说明，不做应答）
        private const byte PmxVoiceCode = 171;
        private const byte MxAhgCode = 172;

        private static Room? _room;
        private static float _nextRoomCheckAt;
        private static float _nextPlayerCheckAt;
        private static Harmony? _harmony;
        private static bool _blocksInstalled;

        // ------------------------------------------------------------ 统一入口

        internal static void OnEvent(EventData e)
        {
            try
            {
                if (e == null) return;
                // PEAK-MX 1.1.2 没有客户端→房主的握手请求：
                //   - 172 MX_AHG：房主主动发起的 Challenge（Cmd1），客户端只回 14 字段 Report（Cmd2）；
                //   - 171 PMX_VOICE：任意客户端发往 All 的语音广播，与握手无关。
                // 二者都不是「请房主代做」的请求，本适配器不消费、不应答。
                if (e.Code == MxAhgCode || e.Code == PmxVoiceCode) return;

                // TODO: 若要接管 MX-AHG 代理（读取 mxahg_* 玩家属性 → 发 172 Cmd1 → 校验 Cmd2 报告），
                // 需按规格书 §2.1 / §2.2 / §4.2 实现 Snapshot 规范化、SHA-256 签名与 Proof 校验；
                // 当前只做能力标记（属性）冒充。
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] PEAK-MX.OnEvent: " + ex);
            }
        }

        internal static void Tick()
        {
            try
            {
                // 轮到本模组先加载时，PEAK-MX 可能晚一步才出现：每次 Tick 顺带重试一次安装拦截。
                TryInstallBlocks();

                if (!Plugin.Enabled.Value) return;
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return;

                Room? room = PhotonNetwork.CurrentRoom;
                if (room == null) return;

                float now = Time.unscaledTime;
                if (!AdapterUtil.Finite(now)) return;

                if (!object.ReferenceEquals(_room, room))
                {
                    _room = room;
                    _nextRoomCheckAt = 0f;
                    _nextPlayerCheckAt = 0f;
                }

                // 每 2s 检查一次房间属性；值对得上就不写。
                if (now >= _nextRoomCheckAt)
                {
                    _nextRoomCheckAt = now + RoomCheckIntervalSeconds;
                    EnsureRoomMarkers(room);
                }

                // 每 10s 检查一次自己的 pmx_ver；值对得上就不写。
                if (now >= _nextPlayerCheckAt)
                {
                    _nextPlayerCheckAt = now + PlayerCheckIntervalSeconds;
                    EnsurePlayerMarker();
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] PEAK-MX.Tick: " + ex);
            }
        }

        // ------------------------------------------------------------ 属性握手

        private static void EnsureRoomMarkers(Room room)
        {
            Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
            if (local == null) return;
            int hostActor = local.ActorNumber;

            Hashtable? props = room.CustomProperties;
            if (props != null
                && props.TryGetValue(RoomAcKey, out object? ac) && ac is bool acValue && acValue == PublishAntiCheatEnabled
                && props.TryGetValue(RoomLockKey, out object? lk) && lk is bool lkValue && lkValue == PublishLockClients
                && props.TryGetValue(RoomHostKey, out object? host) && host is int hostValue && hostValue == hostActor
                && props.TryGetValue(RoomVerKey, out object? ver) && ver is string verValue
                && string.Equals(verValue, PmxVersion, StringComparison.Ordinal))
            {
                return;
            }

            room.SetCustomProperties(new Hashtable
            {
                [RoomAcKey] = PublishAntiCheatEnabled,
                [RoomLockKey] = PublishLockClients,
                [RoomHostKey] = hostActor,
                [RoomVerKey] = PmxVersion
            });
        }

        private static void EnsurePlayerMarker()
        {
            Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
            if (local == null) return;

            Hashtable? props = local.CustomProperties;
            if (props != null
                && props.TryGetValue(PlayerVerKey, out object? ver)
                && ver is string verValue
                && string.Equals(verValue, PmxVersion, StringComparison.Ordinal))
            {
                return;
            }

            local.SetCustomProperties(new Hashtable { [PlayerVerKey] = PmxVersion });
        }

        // ------------------------------------------------------------ 本机已装原模组时的拦截

        /// <summary>房主本地也装了 PEAK-MX 时，拦掉它的握手/广播/属性发布入口（规格书 §5.1 最小必拦集合 + AntiCheat.Tick）。</summary>
        internal static void InstallBlocks(Harmony harmony)
        {
            _harmony = harmony;
            try
            {
                TryInstallBlocks();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] PEAK-MX.InstallBlocks: " + ex);
            }
        }

        private static void TryInstallBlocks()
        {
            if (_blocksInstalled || _harmony == null) return;
            if (!AdapterUtil.Installed(Guid)) return;

            _blocksInstalled = true;
            Harmony harmony = _harmony;

            // 172 MX_AHG：入站报告 + 每帧驱动（挑战/比较/策略踢人）+ 订阅与手动挑战入口
            AdapterUtil.Block(harmony, "PeakMX.MxAhgHost", "OnEvent", new[] { typeof(EventData) });
            AdapterUtil.Block(harmony, "PeakMX.MxAhgHost", "Tick", Type.EmptyTypes);
            AdapterUtil.Block(harmony, "PeakMX.MxAhgHost", "Init", Type.EmptyTypes);
            AdapterUtil.Block(harmony, "PeakMX.MxAhgHost", "EnsureSubscribed", Type.EmptyTypes);
            AdapterUtil.Block(harmony, "PeakMX.MxAhgHost", "RequestReportInternal", null); // 参数含 private AgentState，传 null
            AdapterUtil.Block(harmony, "PeakMX.MxAhgHost", "RequestReport", new[] { typeof(int), typeof(bool) });
            AdapterUtil.Block(harmony, "PeakMX.MxAhgHost", "RequestAll", Type.EmptyTypes);

            // 171 PMX_VOICE：接收执行、广播发送、订阅
            AdapterUtil.Block(harmony, "PeakMX.VoiceControl", "OnEvent", new[] { typeof(EventData) });
            AdapterUtil.Block(harmony, "PeakMX.VoiceControl", "Raise", new[] { typeof(int), typeof(int), typeof(bool) });
            AdapterUtil.Block(harmony, "PeakMX.VoiceControl", "Init", Type.EmptyTypes);

            // 属性发布入口
            AdapterUtil.Block(harmony, "PeakMX.AntiCheat", "PublishHostState", Type.EmptyTypes);
            AdapterUtil.Block(harmony, "PeakMX.PlayerMeta", "Tick", Type.EmptyTypes);

            // 规格书 §5.2 的按需项：停掉 AntiCheat 每帧的 ReadRoomState/ApplyHostMasterSwitch/工具锁逻辑，
            // 防止它在 PublishHostState 被拦后仍按旧房间属性改本地配置。
            AdapterUtil.Block(harmony, "PeakMX.AntiCheat", "Tick", Type.EmptyTypes);

            // 若 PEAK-MX 已先加载并订阅过事件，补丁装好后反射 Dispose 取消订阅并清状态（规格书 §5.3）。
            TryDispose("PeakMX.MxAhgHost");
            TryDispose("PeakMX.VoiceControl");

            Plugin.Log.LogInfo("[hostpermission] PEAK-MX 已安装 → 拦截它的 MX-AHG/语音/属性发布入口，由 HostPermission 接管。");
        }

        private static void TryDispose(string typeName)
        {
            try
            {
                Type? t = AccessTools.TypeByName(typeName);
                if (t == null) return;
                AccessTools.Method(t, "Dispose")?.Invoke(null, null);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] PEAK-MX.Dispose(" + typeName + "): " + ex);
            }
        }

        // ------------------------------------------------------------ 房主权限闸门

        /// <summary>
        /// PEAK-MX 1.1.2 没有「客户端→房主」的请求，因此没有需要权限拦截的前缀：
        ///   - 171 PMX_VOICE 是任意客户端发往 All 的语音广播（各客户端本地效果，无需房主权限）；
        ///   - 172 MX_AHG 是房主主动发起的 Challenge，客户端只回 14 字段 Report（不是请求）；
        ///   - 其余均为 Player/Room 属性标记，不是请求。
        /// 按约定保留 Installed 检查，不挂任何 gate（空操作）。
        /// </summary>
        internal static void InstallGates(Harmony harmony)
        {
            if (!AdapterUtil.Installed(Guid)) return;
        }
    }
}
