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
    /// PEAK_Points_Challenge（PeakCoinMod 3.6.0）握手协议适配器（房主端）。
    /// 规格书：D:\DSH-Go\peak-market-scan\handshake_specs\PEAK_Points_Challenge.md
    ///
    /// 已实现：
    ///   130 CfgRequest(int 3)        → 131 CfgSync { json, FNV1a64Hex(json) }（单播）
    ///   167 Hello { "3.6.0" }        → 168 HelloAck { true, true, true }（单播）
    ///                                → 169 ModState { true, true }（全员广播，节流）
    ///   142 Report（9 项）            → 首次上报建档，回 133 WalletSync + 160 Profile
    ///   162 SegmentReset（标量 int）  → 回锁 flags / staminaTier，回 133 + 160
    ///
    /// 授权策略：规格书的 167 不校验来源、130 面向所有客户端；本适配器按
    /// HostPermission 的「授权才给服务」统一先做 AdapterUtil.Allowed(e.Sender) 过滤。
    /// 169 按规格书是房主状态的全员广播（客户端只检查来自 MasterClient）。
    /// </summary>
    internal static class Adapter_PointsChallenge
    {
        internal const string Guid = "com.github.wwshare.modname";

        // 客户端 → 房主
        private const byte CodeCfgRequest = 130;
        private const byte CodeReport = 142;
        private const byte CodeSegmentReset = 162;
        private const byte CodeHello = 167;

        // 房主 → 客户端
        private const byte CodeCfgSync = 131;
        private const byte CodeWalletSync = 133;
        private const byte CodeProfile = 160;
        private const byte CodeHelloAck = 168;
        private const byte CodeModState = 169;

        private const int ProtocolVersion = 3;
        private const string ClientVersion = "3.6.0";

        // 最小可用 HostConfig（规格书 §6.3）：HostConfig.FromJson 会用默认构造器补齐其余字段。
        private const string ConfigJson = "{\"version\":3,\"enabled\":true}";
        private static readonly string ConfigHash = Fnv1a64Hex(ConfigJson);

        // 169 节流：Hello 触发的广播至少间隔 2s；Tick 每 10s 兜底广播一次（< 客户端 15s ack 超时）。
        private const float ModStateMinInterval = 2f;
        private const float ModStatePeriodicInterval = 10f;

        // 账本默认值，与 HostConfig 默认值一致（规格书 §6.3）。
        private const int MaxDebt = 50;
        private const int MaxCoins = 1_000_000;
        private const int CreditStart = 100;
        private const int CreditMin = 60;
        private const int LoanAmount = 20;
        private const int LoanInterestPercent = 20;
        private const int LoanTermSeconds = 600;

        private static readonly Dictionary<int, PeerLedger> Peers = new Dictionary<int, PeerLedger>();
        private static Room? _lastRoom;
        private static float _lastModStateAt = -999f;
        private static float _nextPeriodicAt = -999f;

        private sealed class PeerLedger
        {
            public int Coins;
            public int StaminaTier;
            public int Flags;
            public int Quota = -1;
            public bool Reported;
        }

        // ------------------------------------------------------------ 入口

        internal static void OnEvent(EventData e)
        {
            try
            {
                if (!Plugin.Enabled.Value || e == null) return;
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return;
                if (!EnsureRoom()) return;

                switch (e.Code)
                {
                    case CodeHello:
                        OnHello(e);
                        break;
                    case CodeCfgRequest:
                        OnCfgRequest(e);
                        break;
                    case CodeReport:
                        OnReport(e);
                        break;
                    case CodeSegmentReset:
                        OnSegmentReset(e);
                        break;
                    default:
                        // TODO: 其余客户端请求未实现（规格书 §4 有完整处理逻辑）：
                        //   132 Spend、134 ClipClaim、136 Unlock、138 Redeem、145 Lottery、
                        //   147 Loan、150 Transfer、153 QuestClaim、155 PoolClipRequest、
                        //   157 Rating、158 QuotaClaim、161 LoanRepay、163 ShopBuy、
                        //   165 Special、170 ClipInvalid、171 ClipAudio。
                        break;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] PointsChallenge.OnEvent: " + ex);
            }
        }

        internal static void Tick()
        {
            try
            {
                if (!Plugin.Enabled.Value || !HostState.IsRealMaster || !PhotonNetwork.InRoom) return;
                if (!EnsureRoom()) return;

                float now = Time.unscaledTime;
                if (now < _nextPeriodicAt) return;
                _nextPeriodicAt = now + ModStatePeriodicInterval;

                PrunePeers();
                if (!HasGrantedRemotePeer()) return;

                // 兜底广播 169：客户端 168/169 任一都会刷新 _lastAck（15s 窗口），10s 周期足够。
                BroadcastModState(now);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] PointsChallenge.Tick: " + ex);
            }
        }

        // ------------------------------------------------------------ 握手

        // 167 Hello { "3.6.0" } → 168 HelloAck { true, true, true }（单播给 sender）
        private static void OnHello(EventData e)
        {
            // Hello 握手不做权限拦截
            if (e.CustomData is not object[] hello || hello.Length < 1) return;
            if (hello[0] is not string version) return;
            if (version != ClientVersion) return;

            float now = Time.unscaledTime;

            PhotonNetwork.RaiseEvent(
                CodeHelloAck,
                new object[] { true, true, true },
                new RaiseEventOptions { TargetActors = new[] { e.Sender } },
                SendOptions.SendReliable);

            if (now - _lastModStateAt >= ModStateMinInterval)
                BroadcastModState(now);

            Plugin.Log.LogDebug($"[hostpermission] PointsChallenge Hello actor={e.Sender} ver={version}");
        }

        // 130 CfgRequest（标量 int 3）→ 131 CfgSync { json, fnv1a64hex(json) }（单播给 sender）
        private static void OnCfgRequest(EventData e)
        {
            // CfgRequest 配置同步不做权限拦截
            if (e.CustomData is not int version) return;
            if (version != ProtocolVersion) return;

            PhotonNetwork.RaiseEvent(
                CodeCfgSync,
                new object[] { ConfigJson, ConfigHash },
                new RaiseEventOptions { TargetActors = new[] { e.Sender } },
                SendOptions.SendReliable);
        }

        // 169 ModState { true, true }（规格书 §2.4/§3.5：全员广播）
        private static void BroadcastModState(float now)
        {
            _lastModStateAt = now;

            PhotonNetwork.RaiseEvent(
                CodeModState,
                new object[] { true, true },
                new RaiseEventOptions { Receivers = ReceiverGroup.All },
                SendOptions.SendReliable);
        }

        // 142 Report：只有授权玩家才处理；首次上报建档（之后不再允许客户端覆盖）。
        private static void OnReport(EventData e)
        {
            if (!AdapterUtil.Allowed(e.Sender, Perm.Status)) return;
            if (e.CustomData is not object[] r || r.Length < 9) return;
            if (r[0] is not string) return;
            if (r[1] is not int coinsRaw) return;
            if (r[2] is not int tierRaw) return;
            if (r[3] is not int flags) return;
            if (r[4] is not float x) return;
            if (r[5] is not float y) return;
            if (r[6] is not float z) return;
            if (!AdapterUtil.Finite(x) || !AdapterUtil.Finite(y) || !AdapterUtil.Finite(z)) return;
            if (r[7] is not string) return;
            if (r[8] is not string) return;

            PeerLedger p = GetOrCreate(e.Sender);
            if (!p.Reported)
            {
                p.Reported = true;
                p.Coins = Mathf.Clamp(coinsRaw, -MaxDebt, MaxCoins);
                p.StaminaTier = Mathf.Max(0, tierRaw);
                p.Flags = flags;
                p.Quota = -1;
            }

            PushWallet(e.Sender, p);
            Plugin.Log.LogDebug($"[hostpermission] PointsChallenge Report actor={e.Sender} coins={p.Coins}");
        }

        // 162 SegmentReset（标量 int segment）：回锁 flags / staminaTier（默认 resetEverySegment=true）。
        private static void OnSegmentReset(EventData e)
        {
            if (!AdapterUtil.Allowed(e.Sender, Perm.Status)) return;
            if (e.CustomData is not int) return;

            PeerLedger p = GetOrCreate(e.Sender);
            p.Flags = 0;
            p.StaminaTier = 0;
            PushWallet(e.Sender, p);
        }

        // ------------------------------------------------------------ 出站 133 + 160

        private static void PushWallet(int actor, PeerLedger p)
        {
            if (PhotonNetwork.LocalPlayer?.ActorNumber == actor) return;

            PhotonNetwork.RaiseEvent(
                CodeWalletSync,
                new object[] { p.Coins, p.StaminaTier, p.Flags, p.Quota },
                new RaiseEventOptions { TargetActors = new[] { actor } },
                SendOptions.SendReliable);

            PhotonNetwork.RaiseEvent(
                CodeProfile,
                new object[]
                {
                    CreditStart, 0, 0L, 0,
                    true, CreditMin, LoanAmount, LoanInterestPercent, LoanTermSeconds
                },
                new RaiseEventOptions { TargetActors = new[] { actor } },
                SendOptions.SendReliable);
        }

        // ------------------------------------------------------------ 状态/工具

        private static bool EnsureRoom()
        {
            Room? room = PhotonNetwork.CurrentRoom;
            if (room == null) return false;

            if (!object.ReferenceEquals(room, _lastRoom))
            {
                _lastRoom = room;
                Peers.Clear();
                _lastModStateAt = -999f;
                _nextPeriodicAt = -999f;
            }
            return true;
        }

        private static PeerLedger GetOrCreate(int actor)
        {
            if (Peers.TryGetValue(actor, out PeerLedger ledger))
                return ledger;

            ledger = new PeerLedger();
            Peers[actor] = ledger;
            return ledger;
        }

        private static void PrunePeers()
        {
            if (Peers.Count == 0) return;
            Room? room = PhotonNetwork.CurrentRoom;
            if (room == null) return;

            List<int>? stale = null;
            foreach (KeyValuePair<int, PeerLedger> kv in Peers)
            {
                if (room.GetPlayer(kv.Key) == null)
                {
                    if (stale == null) stale = new List<int>();
                    stale.Add(kv.Key);
                }
            }
            if (stale == null) return;

            for (int i = 0; i < stale.Count; i++)
                Peers.Remove(stale[i]);
        }

        private static bool HasGrantedRemotePeer()
        {
            Photon.Realtime.Player[] players = PhotonNetwork.PlayerList;
            if (players == null) return false;

            for (int i = 0; i < players.Length; i++)
            {
                Photon.Realtime.Player p = players[i];
                if (p != null && !p.IsLocal && PermissionStore.HasElevated(p))
                    return true;
            }
            return false;
        }

        // FNV-1a 64：逐 UTF-16 char 异或/乘，大写 16 位十六进制（规格书 §3.2 / Protocol.Hash）。
        private static string Fnv1a64Hex(string text)
        {
            unchecked
            {
                ulong hash = 14695981039346656037UL;
                for (int i = 0; i < text.Length; i++)
                {
                    hash ^= (ulong)text[i];
                    hash *= 1099511628211UL;
                }
                return hash.ToString("X16");
            }
        }

        // ------------------------------------------------------------ 房主本地已装原模组时的拦截

        /// <summary>房主本地也装了 PeakCoinMod 时，用 prefix 跳过它自己的握手/广播/执行入口。</summary>
        internal static void InstallBlocks(Harmony harmony)
        {
            try
            {
                if (harmony == null) return;
                if (!AdapterUtil.Installed(Guid)) return;

                const string host = "PeakCoinMod.Host.HostAuthority";
                const string client = "PeakCoinMod.ClientNet";

                // 握手入口、订阅与客户端出站（规格书 §5.1）
                Type[] eventArg = new[] { typeof(EventData) };
                Type[] sendArgs = new[] { typeof(byte), typeof(object), typeof(int) };
                AdapterUtil.Block(harmony, host, "OnEvent", eventArg);
                AdapterUtil.Block(harmony, client, "OnEvent", eventArg);
                AdapterUtil.Block(harmony, host, "EnsureSubscribed", Type.EmptyTypes);
                AdapterUtil.Block(harmony, client, "EnsureSubscribed", Type.EmptyTypes);
                AdapterUtil.Block(harmony, client, "HandshakeTick", Type.EmptyTypes);
                AdapterUtil.Block(harmony, client, "RequestConfig", Type.EmptyTypes);
                AdapterUtil.Block(harmony, client, "Send", sendArgs);
                AdapterUtil.Block(harmony, "PeakCoinMod.ClientConfig", "Tick", Type.EmptyTypes);
                AdapterUtil.Block(harmony, "PeakCoinMod.ModRuntime", "Tick", Type.EmptyTypes);

                // 广播 / 下发 / 开关（规格书 §5.2）
                AdapterUtil.Block(harmony, host, "BroadcastModState", Type.EmptyTypes);
                AdapterUtil.Block(harmony, host, "BroadcastConfig", new[] { typeof(bool) });
                AdapterUtil.Block(harmony, host, "BroadcastRoster", Type.EmptyTypes);
                AdapterUtil.Block(harmony, host, "Notice", new[] { typeof(int), typeof(string) });
                AdapterUtil.Block(harmony, host, "Send", sendArgs);
                AdapterUtil.Block(harmony, host, "PushWallet", new[] { typeof(int) });
                AdapterUtil.Block(harmony, host, "PushProfile", new[] { typeof(int) });
                AdapterUtil.Block(harmony, host, "SetModEnabled", new[] { typeof(bool) });
                AdapterUtil.Block(harmony, host, "Tick", Type.EmptyTypes);
                AdapterUtil.Block(harmony, "PeakCoinMod.ModRuntime", "HostSetEnabled", new[] { typeof(bool) });

                // 执行入口（规格书 §5.3）
                Type[] intObjArray = new[] { typeof(int), typeof(object[]) };
                AdapterUtil.Block(harmony, host, "HandleUnlock", intObjArray);
                AdapterUtil.Block(harmony, host, "HandleReport", intObjArray);
                AdapterUtil.Block(harmony, host, "HandleLottery", intObjArray);
                AdapterUtil.Block(harmony, host, "HandleShopBuy", intObjArray);
                AdapterUtil.Block(harmony, host, "HandleSpecial", intObjArray);
                AdapterUtil.Block(harmony, host, "HandleTransfer", intObjArray);
                AdapterUtil.Block(harmony, host, "HandleLoan", intObjArray);
                AdapterUtil.Block(harmony, host, "HandleLoanRepay", intObjArray);
                AdapterUtil.Block(harmony, host, "HandlePoolClipRequest", intObjArray);
                AdapterUtil.Block(harmony, host, "HandleQuestClaim", intObjArray);
                AdapterUtil.Block(harmony, host, "HandleQuotaClaim", intObjArray);
                AdapterUtil.Block(harmony, host, "HandleSegmentReset", new[] { typeof(int), typeof(int) });
                AdapterUtil.Block(harmony, host, "MarkClipInvalid", new[] { typeof(int), typeof(string), typeof(string), typeof(string) });
                AdapterUtil.Block(harmony, host, "RecordRating", new[] { typeof(int), typeof(string), typeof(string), typeof(int) });

                Type byRefString = typeof(string).MakeByRefType();
                AdapterUtil.Block(harmony, host, "TryClip", new[] { typeof(int), typeof(int), byRefString });
                AdapterUtil.Block(harmony, host, "TryBuyItem", new[] { typeof(int), typeof(string), byRefString });
                AdapterUtil.Block(harmony, host, "TrySpecial", new[] { typeof(int), typeof(string), typeof(int), typeof(string), byRefString });
                AdapterUtil.Block(harmony, host, "TryBorrow", new[] { typeof(int), byRefString });
                AdapterUtil.Block(harmony, host, "TryRepay", new[] { typeof(int), typeof(int), byRefString });
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] PointsChallenge.InstallBlocks: " + ex);
            }
        }

        // ------------------------------------------------------------ 房主权限闸门（原模组 OnEvent 的前缀）

        /// <summary>
        /// 挂到 PeakCoinMod.Host.HostAuthority.OnEvent(EventData e) 的 Harmony 前缀：
        ///   - 不是客户端 → 房主的请求 → true（原样执行原模组逻辑）
        ///   - 是请求但 payload 不合法（130/142/162/167 做与 OnEvent 一致的严格校验）→ false
        ///   - 合法请求：AdapterUtil.Allowed(e.Sender) 为真 → true（交还原模组执行），否则 false
        /// 只判断，不执行任何业务逻辑。
        /// </summary>
        private static bool GatePrefix(EventData e)
        {
            try
            {
                if (e == null) return true;
                if (!IsHostRequestCode(e.Code)) return true;
                if (!IsValidGatedRequest(e)) return false;
            return e.Code == 130 || e.Code == 167 || PermissionStore.HasActor(e.Sender, Perm.Status);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] PointsChallenge.GatePrefix: " + ex);
                return true;
            }
        }

        /// <summary>房主本地也装了原模组时，只给原模组事件入口挂权限闸门。</summary>
        internal static void InstallGates(Harmony harmony)
        {
            try
            {
                if (!AdapterUtil.Installed(Guid)) return;

                MethodInfo? prefix = typeof(Adapter_PointsChallenge).GetMethod(
                    nameof(GatePrefix), BindingFlags.Static | BindingFlags.NonPublic);
                if (prefix == null) return;

                AdapterUtil.PatchPrefix(
                    harmony,
                    "PeakCoinMod.Host.HostAuthority",
                    "OnEvent",
                    new[] { typeof(EventData) },
                    prefix);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] PointsChallenge.InstallGates: " + ex);
            }
        }

        // 规格书 §2.2：客户端 → 房主的全部请求事件码。
        private static bool IsHostRequestCode(byte code)
        {
            switch (code)
            {
                case 130: // CfgRequest
                case 132: // Spend
                case 134: // ClipClaim
                case 136: // Unlock
                case 138: // Redeem
                case 142: // Report
                case 145: // Lottery
                case 147: // Loan
                case 150: // Transfer
                case 153: // QuestClaim
                case 155: // PoolClipRequest
                case 157: // Rating
                case 158: // QuotaClaim
                case 161: // LoanRepay
                case 162: // SegmentReset
                case 163: // ShopBuy
                case 165: // Special
                case 167: // Hello
                case 170: // ClipInvalid
                    return true;
                default:
                    return false;
            }
        }

        // 已实现校验的 4 种请求与 OnEvent 保持同一套输入校验；其余请求由原模组自行校验 payload。
        private static bool IsValidGatedRequest(EventData e)
        {
            switch (e.Code)
            {
                case CodeCfgRequest:
                    return e.CustomData is int cfgVersion && cfgVersion == ProtocolVersion;

                case CodeHello:
                    if (e.CustomData is not object[] hello || hello.Length < 1) return false;
                    if (hello[0] is not string version) return false;
                    return version == ClientVersion;

                case CodeSegmentReset:
                    return e.CustomData is int;

                case CodeReport:
                    if (e.CustomData is not object[] r || r.Length < 9) return false;
                    if (r[0] is not string) return false;
                    if (r[1] is not int) return false;
                    if (r[2] is not int) return false;
                    if (r[3] is not int) return false;
                    if (r[4] is not float x) return false;
                    if (r[5] is not float y) return false;
                    if (r[6] is not float z) return false;
                    if (!AdapterUtil.Finite(x) || !AdapterUtil.Finite(y) || !AdapterUtil.Finite(z)) return false;
                    if (r[7] is not string) return false;
                    if (r[8] is not string) return false;
                    return true;

                default:
                    return true;
            }
        }
    }
}
