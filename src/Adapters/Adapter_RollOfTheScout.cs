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
    /// RollOfTheScout（com.peakmodding.RollOfTheScout 1.2.0）房主端协议适配器。
    /// 规格书：D:\DSH-Go\peak-market-scan\handshake_specs\RollOfTheScout.md
    ///
    /// 197 事件载荷固定 object[3] { "com.peakmodding.RollOfTheScout", (byte)kind, string data }。
    /// 客户端 → 房主：
    ///   7  ClientHello("1")             → 仅 MilesSoul(26) 回 8 GameplayState（定向）
    ///   10 ClientReady("26")            → 记录 ready 时间戳
    ///   9  UsageReport("<gem>|<usage>")  → 仅授权玩家；校验并刷新活跃时间（计数生成 TODO）
    /// </summary>
    internal static class Adapter_RollOfTheScout
    {
        internal const string Guid = "com.peakmodding.RollOfTheScout";

        private const byte EventCode = 197;
        private const string ModId = "com.peakmodding.RollOfTheScout";

        private const byte KindMilesClientHello = 7;
        private const byte KindMilesGameplayState = 8;
        private const byte KindMilesUsageReport = 9;
        private const byte KindMilesClientReady = 10;

        private const int ClassMilesSoul = 26;
        private const float ActiveWindowSeconds = 12f;
        private const float PruneIntervalSeconds = 5f;
        private const int MaxDataLength = 256;

        // 与 RollOfTheScout 1.2.0 的 ModConfig.MilesSoul 默认值一致（14 段，规格书 §2.4 / 源码 L21035-21075）。
        // TODO: 未读取已安装原模组的运行期 ModConfig.MilesSoul；若其配置被改过，这里的默认值会不一致。
        // 字段顺序：class|HealingPetrify|HealingHunger|SuperJumpPetrify|SuperJumpHunger|SuperJumpExtraStamina|
        //          ClonePetrify|CloneHunger|CloneExtraStamina|AmbitionPetrify|AmbitionHunger|AmbitionExtraStamina|
        //          RuleZeroHealAssist|RuleZeroHealAssistExtraStamina
        private const string DefaultMilesGameplayState =
            "26|0.1|0.1|0.05|0.05|0.05|0.2|0.1|0.2|0.25|0.1|0.25|1|0.3";

        private static readonly Dictionary<int, float> MilesLocalClients = new Dictionary<int, float>();
        private static readonly Dictionary<int, float> MilesLocalReady = new Dictionary<int, float>();
        private static Room? _lastRoom;
        private static float _nextPruneAt;

        // ------------------------------------------------------------ 统一入口

        internal static void OnEvent(EventData e)
        {
            try
            {
                if (!Plugin.Enabled.Value || e == null) return;
                if (e.Code != EventCode) return;
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return;
                if (!EnsureRoom()) return;
                if (e.Sender <= 0) return;

                if (e.CustomData is not object[] a || a.Length < 3) return;
                if (a[0] is not string magic || magic != ModId) return;
                if (!TryReadKind(a[1], out byte kind)) return;
                if (a[2] is not string data || data.Length == 0 || data.Length > MaxDataLength) return;

                switch (kind)
                {
                    case KindMilesClientHello:
                        if (data != "1") return;
                        HandleHello(e.Sender);
                        break;
                    case KindMilesClientReady:
                        if (data != "26") return;
                        HandleReady(e.Sender);
                        break;
                    case KindMilesUsageReport:
                        // 使用上报会触发房主端累计/生成 → 按授权名单过滤。
            if (!AdapterUtil.Allowed(e.Sender, Perm.MobSpawn)) return;
                        HandleUsageReport(e.Sender, data);
                        break;
                    default:
                        // 1/2/3/4/5/6/11/12 都是房主 → Others 的广播，房主端收到一律忽略。
                        break;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] RollOfTheScout.OnEvent: " + ex);
            }
        }

        internal static void Tick()
        {
            try
            {
                if (!Plugin.Enabled.Value || !PhotonNetwork.InRoom || !HostState.IsRealMaster) return;
                if (!EnsureRoom()) return;

                float now = Time.time;
                if (now < _nextPruneAt) return;
                _nextPruneAt = now + PruneIntervalSeconds;

                Prune();

                // TODO: 规格书 §4.3 的职业快照/提示广播（kind 1/3/4/5/6/11/12）未实现：
                //       房主未装原模组时没有 ClassLedger，无法生成真实的 actor→class 等数据。
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] RollOfTheScout.Tick: " + ex);
            }
        }

        private static bool EnsureRoom()
        {
            Room? room = PhotonNetwork.CurrentRoom;
            if (room == null) return false;
            if (!object.ReferenceEquals(room, _lastRoom))
            {
                _lastRoom = room;
                MilesLocalClients.Clear();
                MilesLocalReady.Clear();
                _nextPruneAt = 0f;
            }
            return true;
        }

        // ------------------------------------------------------------ 握手 7 / 10

        private static void HandleHello(int sender)
        {
            bool first = !MilesLocalClients.ContainsKey(sender);
            MilesLocalClients[sender] = Time.time;
            if (first) MilesLocalReady.Remove(sender);

            TryGetCharacter(sender, out Character? character);
            if (IsMilesSoulForHandshake(sender, character))
                SendMilesGameplayState(sender);
            else
                MilesLocalReady.Remove(sender);
        }

        private static void HandleReady(int sender)
        {
            if (!IsMilesLocalActor(sender)) return;

            TryGetCharacter(sender, out Character? character);
            if (character == null || !IsMilesSoulForHandshake(sender, character))
            {
                MilesLocalReady.Remove(sender);
                return;
            }

            MilesLocalReady[sender] = Time.time;
        }

        private static void SendMilesGameplayState(int actor)
        {
            PhotonNetwork.RaiseEvent(
                EventCode,
                new object[] { ModId, KindMilesGameplayState, DefaultMilesGameplayState },
                new RaiseEventOptions { TargetActors = new[] { actor } },
                SendOptions.SendReliable);
        }

        // ------------------------------------------------------------ 使用上报 9

        private static void HandleUsageReport(int sender, string data)
        {
            if (!IsMilesLocalReady(sender)) return;
            if (!TryParseUsageReport(data, out string gemName, out int usage)) return;

            float now = Time.time;
            MilesLocalClients[sender] = now;
            MilesLocalReady[sender] = now;

            TryGetCharacter(sender, out Character? character);
            if (character == null || !IsMilesSoulForHandshake(sender, character)) return;

            // 规格书 §4.2：毅力喂给昏迷队友且 RuleZeroHealAssist 开启时不计入众魂阻挠。
            // 原模组默认 RuleZeroHealAssist=true；这里未读取其运行期配置，按默认值跳过。
            if (gemName == "Amulet_Healing" && usage == 3) return;

            // TODO: CountMilesGemUse / SpawnMilesScoutmaster（规格书 §4.2）未复刻：
            //       需要原模组的 _ledger.IdOf 稳定 ID、MilesSoul 配置（GemUsesPerScoutmaster 等）
            //       以及 SpawnMilesScoutmaster 的生成逻辑。
            Plugin.Log.LogDebug($"[hostpermission] RollOfTheScout usage actor={sender} gem={gemName} usage={usage}");
        }

        private static bool TryParseUsageReport(string data, out string gemName, out int usage)
        {
            gemName = string.Empty;
            usage = 0;
            if (string.IsNullOrEmpty(data) || data.Length > MaxDataLength) return false;

            int sep = data.LastIndexOf('|');
            if (sep <= 0 || sep + 1 >= data.Length) return false;
            if (!int.TryParse(data.Substring(sep + 1), out usage)) return false;
            if (usage < 0 || usage > 3) return false;

            string name = data.Substring(0, sep);
            if (name != "Amulet_Healing"
                && name != "Amulet_SuperJump"
                && name != "Amulet_Clone"
                && name != "Amulet_InfiniteStamina")
                return false;

            gemName = name;
            return true;
        }

        // ------------------------------------------------------------ 职业判定

        private static bool IsMilesSoulForHandshake(int actor, Character? character)
        {
            int? known = TryGetKnownClassCode(character);
            if (known.HasValue)
            {
                if (known.Value == ClassMilesSoul) return true;
                if (known.Value != 0) return false;   // 0 = ClassType.None（账本暂无记录）
            }

            // 房主没有安装原模组（或职业账本暂无记录）时，HostPermission 无法得知客户端职业。
            // 授权玩家按 MilesSoul(26) 处理，否则不回 8（规格书 §3.1 要求仅 class==26 回包）。
            return true;
        }

        private static int? TryGetKnownClassCode(Character? character)
        {
            if (character == null || !AdapterUtil.Installed(Guid)) return null;
            try
            {
                Type? hostType = AccessTools.TypeByName("RollOfTheScout.HostClassManager");
                if (hostType == null) return null;

                System.Reflection.PropertyInfo? instanceProp = hostType.GetProperty(
                    "Instance",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                object? host = instanceProp?.GetValue(null);
                if (host == null) return null;

                System.Reflection.FieldInfo? ledgerField = hostType.GetField(
                    "_ledger",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                object? ledger = ledgerField?.GetValue(host);
                if (ledger == null) return null;

                System.Reflection.MethodInfo? getClass = ledger.GetType().GetMethod(
                    "GetClass",
                    new[] { typeof(Character) });
                if (getClass == null) return null;

                object? result = getClass.Invoke(ledger, new object[] { character });
                return result == null ? null : Convert.ToInt32(result);
            }
            catch
            {
                return null;
            }
        }

        // ------------------------------------------------------------ 活跃窗口 / 清理

        private static bool IsPlayerInRoom(int actor)
        {
            return actor > 0 && PhotonNetwork.CurrentRoom?.GetPlayer(actor) != null;
        }

        private static bool IsMilesLocalActor(int actor)
        {
            if (!IsPlayerInRoom(actor)) return false;
            if (!MilesLocalClients.TryGetValue(actor, out float seenAt)) return false;
            return Time.time - seenAt <= ActiveWindowSeconds;
        }

        private static bool IsMilesLocalReady(int actor)
        {
            if (!IsMilesLocalActor(actor)) return false;
            if (!MilesLocalReady.TryGetValue(actor, out float readyAt)) return false;
            return Time.time - readyAt <= ActiveWindowSeconds;
        }

        private static void Prune()
        {
            if (MilesLocalClients.Count == 0 && MilesLocalReady.Count == 0) return;

            float now = Time.time;
            List<int>? stale = null;

            foreach (KeyValuePair<int, float> kv in MilesLocalClients)
            {
                if (now - kv.Value > ActiveWindowSeconds || !IsPlayerInRoom(kv.Key))
                    (stale ??= new List<int>()).Add(kv.Key);
            }
            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                {
                    MilesLocalClients.Remove(stale[i]);
                    MilesLocalReady.Remove(stale[i]);
                }
            }

            stale = null;
            foreach (KeyValuePair<int, float> kv in MilesLocalReady)
            {
                if (now - kv.Value > ActiveWindowSeconds || !IsPlayerInRoom(kv.Key))
                    (stale ??= new List<int>()).Add(kv.Key);
            }
            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++)
                    MilesLocalReady.Remove(stale[i]);
            }
        }

        private static bool TryGetCharacter(int actor, out Character? character)
        {
            character = null;
            if (actor <= 0) return false;
            if (!PlayerHandler.TryGetCharacter(actor, out Character c) || c == null) return false;
            character = c;
            return true;
        }

        private static bool TryReadKind(object value, out byte kind)
        {
            if (value is byte b)
            {
                kind = b;
                return true;
            }
            if (value is int i && i >= 0 && i <= byte.MaxValue)
            {
                kind = (byte)i;
                return true;
            }
            kind = 0;
            return false;
        }

        // ------------------------------------------------------------ 房主本地已装原模组时的拦截

        internal static void InstallBlocks(Harmony harmony)
        {
            try
            {
                if (harmony == null) return;
                if (!AdapterUtil.Installed(Guid)) return;

                Type[] eventArgs = new[] { typeof(EventData) };

                // 入站 197（房主路由 / MilesSoul 处理）、8 号包回复、房主 tick 与快照发布
                // 注意：HostClassManager.OnEvent 是显式接口实现，元数据方法名带命名空间。
                AdapterUtil.Block(harmony, "RollOfTheScout.HostClassManager", "Photon.Realtime.IOnEventCallback.OnEvent", eventArgs);
                AdapterUtil.Block(harmony, "RollOfTheScout.HostClassManager", "OnMilesClientEvent", eventArgs);
                AdapterUtil.Block(harmony, "RollOfTheScout.HostClassManager", "PublishMilesGameplayState", new[] { typeof(int) });
                AdapterUtil.Block(harmony, "RollOfTheScout.HostClassManager", "Update", Type.EmptyTypes);
                AdapterUtil.Block(harmony, "RollOfTheScout.HostClassManager", "PublishClassSnapshot", Type.EmptyTypes);

                // 底层 197 发送 / 强制发送 / 8 号包
                AdapterUtil.Block(harmony, "RollOfTheScout.ClassDisplayNet", "Send", new[] { typeof(byte), typeof(string) });
                AdapterUtil.Block(harmony, "RollOfTheScout.ClassDisplayNet", "SendForced", new[] { typeof(byte), typeof(string) });
                AdapterUtil.Block(harmony, "RollOfTheScout.ClassDisplayNet", "SendMilesGameplayState", new[] { typeof(int), typeof(string) });

                // 语义广播 API（规格书 §5）
                AdapterUtil.Block(harmony, "RollOfTheScout.ClassDisplayNet", "BroadcastClassSnapshot", new[] { typeof(IList<KeyValuePair<int, int>>) });
                AdapterUtil.Block(harmony, "RollOfTheScout.ClassDisplayNet", "BroadcastClassNames", new[] { typeof(IList<KeyValuePair<int, string>>) });
                AdapterUtil.Block(harmony, "RollOfTheScout.ClassDisplayNet", "BroadcastClassKeywords", new[] { typeof(IList<KeyValuePair<int, string>>) });
                AdapterUtil.Block(harmony, "RollOfTheScout.ClassDisplayNet", "BroadcastClassIntro", new[] { typeof(IList<KeyValuePair<int, string>>) });
                AdapterUtil.Block(harmony, "RollOfTheScout.ClassDisplayNet", "BroadcastTargetedToast", new[] { typeof(int), typeof(string) });
                AdapterUtil.Block(harmony, "RollOfTheScout.ClassDisplayNet", "BroadcastToast", new[] { typeof(string) });
                AdapterUtil.Block(harmony, "RollOfTheScout.ClassDisplayNet", "BroadcastModeSnapshot", new[] { typeof(IList<KeyValuePair<int, int>>) });
                AdapterUtil.Block(harmony, "RollOfTheScout.ClassDisplayNet", "BroadcastModeOff", Type.EmptyTypes);
                AdapterUtil.Block(harmony, "RollOfTheScout.ClassDisplayNet", "BroadcastModeToast", new[] { typeof(string) });

                // 客户端 MilesSoul 本机入口（hello / ready / usage 出站与入站）
                AdapterUtil.Block(harmony, "RollOfTheScout.Shared.MilesSoulLocal", "OnEvent", eventArgs);
                AdapterUtil.Block(harmony, "RollOfTheScout.Shared.MilesSoulLocal", "Update", Type.EmptyTypes);
                AdapterUtil.Block(harmony, "RollOfTheScout.Shared.MilesSoulLocal", "SendToMaster", new[] { typeof(byte), typeof(string) });
                AdapterUtil.Block(harmony, "RollOfTheScout.Shared.MilesSoulLocal", "SendReady", Type.EmptyTypes);

                // TODO: HostClassManager.Update 已按规格书 §5 整体拦截（含职业分配）；HostPermission
                //       没有完整职业系统，7/10 对授权玩家按 MilesSoul(26) 处理，真实职业账本仅作已知值参考。
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] RollOfTheScout.InstallBlocks: " + ex);
            }
        }

        // ------------------------------------------------------------ 房主权限闸门（房主本地已装原模组时）

        /// <summary>
        /// 原模组总事件入口 RollOfTheScout.HostClassManager.OnEvent(EventData photonEvent) 的 Harmony 前缀。
        /// 7/10 是握手，1..6/11/12 是房主下行广播或提示 → 放行原模组；
        /// 只有 kind 9 UsageReport 是「请房主代做」的请求：未授权拦掉，授权放行原模组执行。
        /// </summary>
        private static bool GatePrefix(EventData photonEvent)
        {
            try
            {
                if (!Plugin.Enabled.Value || photonEvent == null) return true;
                if (photonEvent.Code != EventCode) return true;
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return true;

                if (photonEvent.CustomData is not object[] a || a.Length < 3) return true;
                if (a[0] is not string magic || magic != ModId) return true;
                if (!TryReadKind(a[1], out byte kind)) return true;
                if (kind != KindMilesUsageReport) return true;

                // 与 HandleUsageReport 的输入校验一致（只在 kind 9 请求上执行，7/10 握手放行）。
                if (a[2] is not string data || data.Length == 0 || data.Length > MaxDataLength) return false;
                if (!TryParseUsageReport(data, out _, out _)) return false;
            return AdapterUtil.Allowed(photonEvent.Sender, Perm.MobSpawn);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] RollOfTheScout.GatePrefix: " + ex);
                return true;
            }
        }

        internal static void InstallGates(Harmony harmony)
        {
            try
            {
                if (harmony == null) return;
                if (!AdapterUtil.Installed(Guid)) return;

                // HostClassManager.OnEvent 是显式接口实现，元数据方法名带完整接口命名空间。
                AdapterUtil.PatchPrefix(
                    harmony,
                    "RollOfTheScout.HostClassManager",
                    "Photon.Realtime.IOnEventCallback.OnEvent",
                    new[] { typeof(EventData) },
                    typeof(Adapter_RollOfTheScout).GetMethod(nameof(GatePrefix), BindingFlags.Static | BindingFlags.NonPublic));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] RollOfTheScout.InstallGates: " + ex);
            }
        }
    }
}
