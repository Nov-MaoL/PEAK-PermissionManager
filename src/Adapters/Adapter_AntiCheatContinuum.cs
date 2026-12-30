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
    /// AntiCheatContinuum（com.dummy.anticheatcontinuum，1.0.0）房主端握手适配器。
    /// 规格书：D:\DSH-Go\peak-market-scan\handshake_specs\AntiCheatContinuum.md
    ///
    /// 协议要点：
    ///   - 69（ANTICHEAT_PING_EVENT）：object[3] { NickName, UserId, "1.0.0" }，存在性握手。
    ///     客户端判定「房主有模组」= 收到房主发来的 69；本适配器进房时对已有玩家、以及每个新玩家入房时
    ///     定向发送一次（69 没有重试机制，协议本身也只发一次）。
    ///   - 104（SyncRequest）：载荷 null，客户端入房/切主时发给房主要求同步。
    ///   - 105（SyncResponse）：object[3] { int[] blockedActors, object[115] settings, long[] whitelistSteamIds }。
    ///     收到 104 后定向回 105（仅对授权名单里的发送者）。
    ///
    /// 70/71/100-103/106/107 属于检测、封禁、踢人执行消息：冒充「房主装了模组」不需要真正执行检测/封禁，
    /// 本适配器不代做这些动作。
    /// </summary>
    internal static class Adapter_AntiCheatContinuum
    {
        internal const string Guid = "com.dummy.anticheatcontinuum";

        // ---------------- 事件码 ----------------
        private const byte PingCode = 69;
        private const byte DetectionReportCode = 100;
        private const byte SyncRequestCode = 104;
        private const byte SyncResponseCode = 105;

        // ---------------- 协议常量 ----------------
        private const string ModVersion = "1.0.0";
        private const int DetectionTypeCount = 23;
        private const int SettingsLength = DetectionTypeCount * 5;

        // 105 的 settings 5 元组顺序：[IsEnabled, AutoBlock, Action, ShowVisualWarning, LogToConsole] × 23。
        // 规格书 §3.1 推荐值里选「全关」（不向客户端注入检测/封禁动作）：
        // Action: 0=Off, 1=Warn, 2=Block, 3=Kick, 4=Ban。
        // 想更逼真地模拟「默认 Block」房主，把下面改成 true/true/2/true/true。
        private const bool SettingIsEnabled = false;
        private const bool SettingAutoBlock = false;
        private const int SettingAction = 0;
        private const bool SettingShowVisual = false;
        private const bool SettingLogConsole = false;

        // ---------------- 节流/校验 ----------------
        private const float MaintenanceIntervalSeconds = 1f;
        private const int MaxNickLength = 64;
        private const int MaxUserIdLength = 128;
        private const int MaxVersionLength = 32;
        private const int MaxReasonLength = 512;

        // 收到 69 的发送者 → 其声明的模组版本（对齐原模组 _anticheatUsers 的用途）。
        private static readonly Dictionary<int, string> AnticheatUsers = new Dictionary<int, string>();
        private static readonly HashSet<int> PingedActors = new HashSet<int>();

        private static Room? _room;
        private static float _nextMaintenanceAt;
        private static Harmony? _harmony;
        private static bool _blocksInstalled;

        // ------------------------------------------------------------ 统一入口

        internal static void OnEvent(EventData e)
        {
            try
            {
                if (e == null || !Plugin.Enabled.Value) return;
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return;

                if (e.Code == PingCode)
                {
                    OnPing(e);
                }
                else if (e.Code == SyncRequestCode)
                {
                    OnSyncRequest(e);
                }
                else if (e.Code == SyncResponseCode)
                {
                    // 105 是房主→客户端/请求者的同步应答，房主端不处理。
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] AntiCheatContinuum.OnEvent: " + ex);
            }
        }

        internal static void Tick()
        {
            try
            {
                // 轮到本模组先加载时，原模组可能晚一步才出现：每次 Tick 顺带重试一次安装拦截。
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
                    PingedActors.Clear();
                    AnticheatUsers.Clear();
                    _nextMaintenanceAt = 0f;
                }

                // 1s 一次的维护：清理离开者，并给新出现的玩家定向发一次 69。
                // （首次进房时 _nextMaintenanceAt = 0，所以会立刻对现有其他玩家各发一次。）
                if (now >= _nextMaintenanceAt)
                {
                    _nextMaintenanceAt = now + MaintenanceIntervalSeconds;
                    MaintainPeers(room);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] AntiCheatContinuum.Tick: " + ex);
            }
        }

        // ------------------------------------------------------------ 69 存在性握手

        private static void OnPing(EventData e)
        {
            // 载荷必须严格是 object[3] { string, string, string }。
            if (e.CustomData is not object[] a || a.Length < 3) return;
            if (a[0] is not string nick || a[1] is not string userId || a[2] is not string version) return;
            if (nick.Length > MaxNickLength || userId.Length > MaxUserIdLength) return;
            if (version.Length == 0 || version.Length > MaxVersionLength) return;

            Room? room = PhotonNetwork.CurrentRoom;
            Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
            if (room == null || local == null) return;
            if (e.Sender <= 0 || e.Sender == local.ActorNumber) return;
            if (room.GetPlayer(e.Sender) == null) return;

            AnticheatUsers[e.Sender] = version;

            // 纯握手广播：不受授权名单限制。对方 69 一到就定向回一个，让它尽快识别房主有模组。
            if (PingedActors.Add(e.Sender))
                SendPing(e.Sender);
        }

        private static void SendPing(int targetActor)
        {
            Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
            if (local == null) return;

            var payload = new object[]
            {
                local.NickName ?? string.Empty,
                local.UserId ?? string.Empty,
                ModVersion
            };

            RaiseEventOptions options = targetActor > 0
                ? new RaiseEventOptions { TargetActors = new[] { targetActor } }
                : new RaiseEventOptions { Receivers = ReceiverGroup.Others };

            PhotonNetwork.RaiseEvent(PingCode, payload, options, SendOptions.SendReliable);
        }

        private static void MaintainPeers(Room room)
        {
            Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
            if (local == null) return;

            // 清理已离开的 actor（以及其模组版本记录）。
            if (PingedActors.Count > 0)
                PingedActors.RemoveWhere(actor => room.GetPlayer(actor) == null);

            if (AnticheatUsers.Count > 0)
            {
                List<int>? gone = null;
                foreach (KeyValuePair<int, string> kv in AnticheatUsers)
                {
                    if (room.GetPlayer(kv.Key) == null)
                        (gone ??= new List<int>()).Add(kv.Key);
                }
                if (gone != null)
                {
                    for (int i = 0; i < gone.Count; i++)
                        AnticheatUsers.Remove(gone[i]);
                }
            }

            // 新出现的玩家立刻定向 ping 一次（原模组入房 1s 后也做同样的事）。
            Photon.Realtime.Player[] players = PhotonNetwork.PlayerList;
            for (int i = 0; i < players.Length; i++)
            {
                Photon.Realtime.Player p = players[i];
                if (p == null || p.IsLocal || p.ActorNumber == local.ActorNumber) continue;
                if (PingedActors.Add(p.ActorNumber))
                    SendPing(p.ActorNumber);
            }
        }

        // ------------------------------------------------------------ 104 同步请求 → 105 同步应答

        private static void OnSyncRequest(EventData e)
        {
            // 104 没有任何 payload：只接受 null 或空 object[]。
            object? data = e.CustomData;
            if (data != null && !(data is object[] empty && empty.Length == 0)) return;

            Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
            if (local == null) return;
            if (e.Sender <= 0 || e.Sender == local.ActorNumber) return;

            // 104 是「请房主同步数据」的请求：必须先过授权名单，未授权者不回 105。
            // 104 同步请求不做权限拦截

            PhotonNetwork.RaiseEvent(
                SyncResponseCode,
                BuildSyncPayload(),
                new RaiseEventOptions { TargetActors = new[] { e.Sender } },
                SendOptions.SendReliable);
        }

        /// <summary>
        /// 105 精确结构：object[3] { int[] blockedActors, object[115] settings, long[] whitelistSteamIds }。
        /// 冒充房主时选空封禁表、空白名单、全关检测设置，避免客户端误报/误封。
        /// </summary>
        private static object[] BuildSyncPayload()
        {
            var settings = new object[SettingsLength];
            int i = 0;
            for (int n = 0; n < DetectionTypeCount; n++)
            {
                settings[i++] = SettingIsEnabled;   // bool IsEnabled
                settings[i++] = SettingAutoBlock;   // bool AutoBlock
                settings[i++] = SettingAction;      // int DetectionAction
                settings[i++] = SettingShowVisual;  // bool ShowVisualWarning
                settings[i++] = SettingLogConsole;  // bool LogToConsole
            }

            return new object[]
            {
                Array.Empty<int>(),
                settings,
                Array.Empty<long>()
            };
        }

        // ------------------------------------------------------------ 本机已装原模组时的拦截

        /// <summary>房主本地也装了 AntiCheatContinuum 时，拦掉它自己的握手/广播/检测入口（规格书 §5）。</summary>
        internal static void InstallBlocks(Harmony harmony)
        {
            _harmony = harmony;
            try
            {
                TryInstallBlocks();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] AntiCheatContinuum.InstallBlocks: " + ex);
            }
        }

        private static void TryInstallBlocks()
        {
            if (_blocksInstalled || _harmony == null) return;
            if (!AdapterUtil.Installed(Guid)) return;

            // 原模组 Awake 里会启动常驻协程；若在它 Awake 之前打 prefix，被跳过的迭代器返回 null，
            // StartCoroutine(null) 会抛 NullReferenceException。先用它的静态 Instance（Awake 里赋值）
            // 确认 Awake 已跑完再装拦截；未就绪就留到后续 Tick 重试（插件实际没加载时也就不会拦）。
            Type? pluginType = AccessTools.TypeByName("AntiCheatMod.AntiCheatPlugin");
            if (pluginType == null) return;
            var instanceGetter = AccessTools.PropertyGetter(pluginType, "Instance");
            if (instanceGetter != null)
            {
                object? instance;
                try { instance = instanceGetter.Invoke(null, null); }
                catch { return; }
                if (instance == null) return;
            }

            _blocksInstalled = true;
            Harmony harmony = _harmony;

            // 入站总入口（拦截它后 70/71/100-107 原模组都不再处理）
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "OnEvent", new[] { typeof(EventData) });

            // 同步请求/应答、广播、入房、切主
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "HandleSyncRequest", new[] { typeof(EventData) });
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "HandleSyncResponse", new[] { typeof(EventData) });
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "OnJoinedRoom", Type.EmptyTypes);
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "OnMasterClientSwitched", new[] { typeof(Photon.Realtime.Player) });
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "SendSyncToAllClients", Type.EmptyTypes);

            // ping 收发、次级检查、mod 列表
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "SendAntiCheatPing", Type.EmptyTypes);
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "HandleAntiCheatPing", new[] { typeof(EventData) });
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "SecondaryCheatModCheck", new[] { typeof(Photon.Realtime.Player) });
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "HandleSecondaryCheatModCheckResponse", new[] { typeof(EventData) });
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "SendAntiCheatPingToNewPlayer", new[] { typeof(Photon.Realtime.Player) });
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "SendAntiCheatPingToAllExistingPlayers", Type.EmptyTypes);
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "SendModListToMaster", Type.EmptyTypes);
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "HandleModListFromClient", new[] { typeof(EventData) });

            // 新玩家入房回调：不在规格书表里，但它会 StartCoroutine 上面被拦掉的迭代器方法；
            // 迭代器被 prefix 跳过后返回 null，StartCoroutine(null) 会抛 NullReferenceException。
            // 一并拦掉入房回调，既避免异常，也停掉它的 SteamID 检查/新玩家检测流程。
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "OnPlayerEnteredRoom", new[] { typeof(Photon.Realtime.Player) });

            // 同步数据覆盖入口
            AdapterUtil.Block(harmony, "AntiCheatMod.BlockingManager", "SetBlockList", new[] { typeof(int[]) });
            AdapterUtil.Block(harmony, "AntiCheatMod.BlockingManager", "SetWhitelist", new[] { typeof(ulong[]) });
            AdapterUtil.Block(harmony, "AntiCheatMod.DetectionManager", "DeserializeSettings", new[] { typeof(object[]) });

            // 未 ping 自动封禁（协程入口）
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "CheckPlayersWithoutAnticheat", Type.EmptyTypes);

            // 规格书表外的防护：原模组 Awake 启动的长驻检测协程不受方法入口 prefix 影响，
            // 把最终执行入口 BlockPlayer 也拦掉，确保本机 AntiCheat 不会自行 block/kick/ban 玩家。
            AdapterUtil.Block(harmony, "AntiCheatMod.AntiCheatPlugin", "BlockPlayer", null);

            // RPC 事件闸门：见 BlockRaiseEventGate 的说明。
            BlockRaiseEventGate(harmony);

            // TODO: 100/106/107 等检测报告、作弊上报、踢人的房主代执行未实现；
            // 当前只负责存在性（69）与同步（104/105）握手。需要时按规格书 §4.6/§4.10/§4.11 追加。

            Plugin.Log.LogInfo("[hostpermission] AntiCheatContinuum 已安装 → 拦截它的握手/广播/同步入口，由 HostPermission 接管。");
        }

        /// <summary>
        /// AntiCheatMod.RPCDetection.PreRaiseEventInternal 本身是 PhotonNetwork.RaiseEventInternal 的 Harmony Prefix。
        /// 不能对它用 AdapterUtil.Block（prefix 返回 false 会让它返回默认值 false，从而把本机所有 RaiseEvent 跳过）；
        /// 这里改为「置 __result = true 并跳过原方法」，等于强制放行反作弊的事件闸门。
        /// </summary>
        private static void BlockRaiseEventGate(Harmony harmony)
        {
            try
            {
                Type? rpc = AccessTools.TypeByName("AntiCheatMod.RPCDetection");
                if (rpc == null) return;
                var gate = AccessTools.Method(rpc, "PreRaiseEventInternal", new[]
                {
                    typeof(byte), typeof(object), typeof(RaiseEventOptions), typeof(SendOptions)
                });
                if (gate == null) return;

                harmony.Patch(gate, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(Adapter_AntiCheatContinuum), nameof(ForceAllowRaiseEvent)),
                    Priority.First));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] AntiCheatContinuum.BlockRaiseEventGate: " + ex);
            }
        }

        private static bool ForceAllowRaiseEvent(ref bool __result)
        {
            __result = true;
            return false;
        }

        // ------------------------------------------------------------ 房主权限闸门（房主本地已装原模组时）

        /// <summary>
        /// 挂在原模组 AntiCheatMod.AntiCheatPlugin.OnEvent(EventData photonEvent) 前的 Harmony 前缀。
        /// 原模组已安装时，69 握手、70/71/101-103/105-107 等消息都交还原模组；只拦截两类
        /// 「请房主执行」的请求（输入校验与 OnEvent/规格书一致，只判断不执行）：
        ///   - 104 SyncRequest：同 OnSyncRequest（null/空 object[]、sender 有效非本地），
        ///     合法时按 AdapterUtil.Allowed(sender) 放行/拦截；载荷/发送者不合法 → false。
        ///   - 100 DetectionReport：原模组会据此 BlockPlayer（Block/Kick/Ban，规格书 §4.6），需要房主权限。
        ///     本适配器的 OnEvent 不代执行这条，故闸门按 object[3] { int targetActor, int detectionType,
        ///     string reason } 校验后，再按 AdapterUtil.Allowed(sender) 放行/拦截；不合法 → false。
        /// 合法且已授权 → true（交还原模组执行，不重复执行）；未授权 → false。
        /// </summary>
        private static bool GatePrefix(EventData photonEvent)
        {
            try
            {
                if (!Plugin.Enabled.Value || photonEvent == null) return true;
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return true;

                if (photonEvent.Code == SyncRequestCode)
                    return GateSyncRequest(photonEvent);

                if (photonEvent.Code == DetectionReportCode)
                    return GateDetectionReport(photonEvent);

                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] AntiCheatContinuum.GatePrefix: " + ex);
                return true;
            }
        }

        private static bool GateSyncRequest(EventData photonEvent)
        {
            // 与 OnSyncRequest 一致：104 只接受 null 或空 object[]，sender 须有效且非本地。
            object? data = photonEvent.CustomData;
            if (data != null && !(data is object[] empty && empty.Length == 0)) return false;

            Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
            if (local == null) return false;
            if (photonEvent.Sender <= 0 || photonEvent.Sender == local.ActorNumber) return false;

            return true;
        }

        private static bool GateDetectionReport(EventData photonEvent)
        {
            Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
            if (photonEvent.Sender <= 0 || (local != null && photonEvent.Sender == local.ActorNumber)) return false;

            // 100：object[3] { int targetActor, int detectionType, string reason }（规格书 §4.6）。
            if (photonEvent.CustomData is not object[] report || report.Length < 3) return false;
            if (report[0] is not int targetActor || targetActor <= 0) return false;
            if (report[1] is not int detectionType || detectionType < 0 || detectionType >= DetectionTypeCount) return false;
            if (report[2] is not string reason || reason.Length > MaxReasonLength) return false;
            if (PhotonNetwork.CurrentRoom?.GetPlayer(targetActor) == null) return false;

            return AdapterUtil.Allowed(photonEvent.Sender, Perm.Kick);
        }

        internal static void InstallGates(Harmony harmony)
        {
            try
            {
                if (harmony == null) return;
                if (!AdapterUtil.Installed(Guid)) return;

                // 原方法签名：public void OnEvent(EventData photonEvent)（参数名按名注入）。
                AdapterUtil.PatchPrefix(
                    harmony,
                    "AntiCheatMod.AntiCheatPlugin",
                    "OnEvent",
                    new[] { typeof(EventData) },
                    typeof(Adapter_AntiCheatContinuum).GetMethod(
                        nameof(GatePrefix),
                        BindingFlags.Static | BindingFlags.NonPublic));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] AntiCheatContinuum.InstallGates: " + ex);
            }
        }
    }
}
