using System;
using System.Collections.Generic;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;
using BepInEx.Bootstrap;

namespace HostPermission
{
    /// <summary>
    /// Q_HunterMode_CN（PeakMode 0.13.108，GUID local.peak.mode）的房主端握手适配器。
    ///
    /// 该模组不用 RaiseEvent，全部通过角色 PhotonView 的 [PunRPC] PeakModeRpc(byte[], PhotonMessageInfo)。
    /// 帧格式（小端）：[0x50][0x0F][kind][int32 seq][uint16 payloadLen][payload][uint32 FNV1a32(payload)]
    /// 握手方向是反的：房主向 All 广播 HelloReq（payload=[0x08]），非房主回 HelloAck（payload=[0x09]+版本串）。
    /// 客户端没有「房主有模组」标志位，只接受来自 MasterClient 的 HostOnly 帧；收到 Msg.Mode(4) 才置 ModeEnabled。
    ///
    /// 本适配器做：
    ///   1. 完整的帧编码/解码 helper（Frame/TryUnframe/FNV1a32/BinaryWriter 字符串读取）。
    ///   2. 房主本地没有 Character 时不发包；进入 run 3 秒、≥2 人后向 All 发 HelloReq，再发 Mode(true,false) + Phase(Lobby)。
    ///   3. 房主本机装了原版 PeakMode 时：Harmony prefix 接管 ModeNet.PeakModeRpc（拿到 HelloAck/上行请求后跳过原 OnPacket）。
    ///   4. 原版没装时：给本地 Character 运行时挂 HunterModeRpcReceiver（[PunRPC] 同签名方法）负责接收。
    ///   5. 授权过滤：Vote/SurvivorSummit/ItemChosen/ItemRequest/Growth/GrowthRequest 一律先 AdapterUtil.Allowed。
    ///      Growth/GrowthRequest 做了快照缓存与 GrowthSync(26) 单播；其余按帧结构校验后 TODO（完整房主状态机未实现）。
    /// </summary>
    internal static class Adapter_HunterMode
    {
        internal const string Guid = "local.peak.mode";

        private const string ModeNetTypeName = "PeakMode.Runtime.ModeNet";
        private const string ModeControllerTypeName = "PeakMode.Runtime.ModeController";

        private const string BuildVersion = "0.13.108";

        // ---- 协议常量（PeakMode.Core.Protocol / Msg）----
        private const byte ProtocolMagic = 0x50;
        private const byte ProtocolVersion = 15;
        private const byte PacketKindCommand = 3;
        private const int HeaderBytes = 13;
        private const int MaxPayloadBytes = 4096;

        private const byte MsgVote = 1;
        private const byte MsgPhase = 2;
        private const byte MsgMode = 4;
        private const byte MsgSurvivorSummit = 7;
        private const byte MsgHelloReq = 8;
        private const byte MsgHelloAck = 9;
        private const byte MsgItemChosen = 12;
        private const byte MsgItemRequest = 15;
        private const byte MsgGrowth = 24;
        private const byte MsgGrowthRequest = 25;
        private const byte MsgGrowthSync = 26;

        private const byte PhaseLobby = 1;

        private static byte _seq;
        private static float _runEnteredAt = -1f;
        private static bool _wasInRun;
        private static bool _helloSent;
        private static string _lastRosterSig = "";

        private static readonly Dictionary<int, string> _acks = new Dictionary<int, string>();
        private static readonly Dictionary<int, byte[]> _growthByActor = new Dictionary<int, byte[]>();

        private static Character? _hookedCharacter;
        private static Type? _modeNetType;
        private static bool _lookedUpModeNetType;

        private static Photon.Realtime.Room? _room;
        private static int _localActor;

        // ------------------------------------------------------------ 统一接口

        internal static void OnEvent(EventData e)
        {
            // Q_HunterMode 0.13.108 不使用 Photon RaiseEvent；所有协议帧走角色 PhotonView 的
            // [PunRPC] PeakModeRpc，由 PeakModeRpcPrefix（原版已安装）或 HunterModeRpcReceiver（原版未安装）
            // 转给 HandleIncoming。此方法保留供统一接口调用。
        }

        internal static void Tick()
        {
            try
            {
                if (!Plugin.Enabled.Value) return;
                if (PhotonNetwork.OfflineMode) return;
                if (!HostState.IsRealMaster || !PhotonNetwork.InRoom)
                {
                    ResetRun();
                    return;
                }

                Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
                Photon.Realtime.Room? room = PhotonNetwork.CurrentRoom;
                if (local == null || room == null) return;

                if (!ReferenceEquals(_room, room) || _localActor != local.ActorNumber)
                {
                    _room = room;
                    _localActor = local.ActorNumber;
                    _acks.Clear();
                    _growthByActor.Clear();
                    _hookedCharacter = null;
                    ResetRun();
                }

                EnsureReceiver();

                if (!InRun())
                {
                    ResetRun();
                    return;
                }

                if (!_wasInRun)
                {
                    _wasInRun = true;
                    _runEnteredAt = Time.time;
                    _helloSent = false;
                    _lastRosterSig = "";
                    _acks.Clear();
                }

                // 原版 RoomTick 的 Lobby 分支：进入 run 3 秒后才开始投票/握手。
                if (Time.time - _runEnteredAt < 3f) return;

                Photon.Realtime.Player[]? players = PhotonNetwork.PlayerList;
                if (players == null || players.Length < 2) return;

                string sig = RosterSignature(players);
                if (_helloSent && sig == _lastRosterSig) return;

                if (SendHandshake())
                {
                    _helloSent = true;
                    _lastRosterSig = sig;
                    Plugin.Log.LogInfo("[hostpermission] HunterMode 握手已发送：HelloReq + Mode(true) + Phase(Lobby)。");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] Adapter_HunterMode.Tick: " + ex);
            }
        }

        internal static void InstallBlocks(Harmony harmony)
        {
            try
            {
                if (!AdapterUtil.Installed(Guid)) return;

                InstallRpcBridge(harmony);

                string mc = ModeControllerTypeName;

                // 5.1 握手入口（必拦）
                AdapterUtil.Block(harmony, mc, "OnPacket", new[] { typeof(Photon.Realtime.Player), typeof(byte[]) });
                AdapterUtil.Block(harmony, mc, "Send", new[] { typeof(System.IO.BinaryWriter), typeof(RpcTarget) });
                Block0(harmony, mc, "BroadcastHelloReq");
                Block0(harmony, mc, "SendHelloAck");
                Block0(harmony, mc, "RoomTick");
                Block0(harmony, mc, "SyncStateToClients");
                Block0(harmony, mc, "AttachNet");
                Block0(harmony, mc, "Update");

                // 5.2 广播（HostOnly）入口（必拦）
                Block0(harmony, mc, "AirportSync");
                Block0(harmony, mc, "BroadcastPhase");
                Block0(harmony, mc, "BroadcastHunter");
                Block0(harmony, mc, "BroadcastMode");
                Block0(harmony, mc, "BroadcastOutcome");
                AdapterUtil.Block(harmony, mc, "SendFreezeStart", new[] { typeof(float) });
                Block0(harmony, mc, "SendItemState");
                AdapterUtil.Block(harmony, mc, "SendDaggerHit", new[] { typeof(int), typeof(int), typeof(int), typeof(bool) });
                AdapterUtil.Block(harmony, mc, "SendGrowthSync", new[] { typeof(int), typeof(byte[]) });
                AdapterUtil.Block(harmony, mc, "SendCampfirePunish", new[] { typeof(Vector3), typeof(float) });
                AdapterUtil.Block(harmony, mc, "SendTeleportWarn", new[] { typeof(int) });
                AdapterUtil.Block(harmony, mc, "SendInvisState", new[] { typeof(int), typeof(float) });
                AdapterUtil.Block(harmony, mc, "SendPassiveRemoved", new[] { typeof(int), typeof(bool), typeof(byte) });
                AdapterUtil.Block(harmony, mc, "SendRegenCleanse", new[] { typeof(int) });
                Block0(harmony, mc, "SendScapegoatChosen");
                AdapterUtil.Block(harmony, mc, "SendScapegoatTrigger", new[] { typeof(int), typeof(int), typeof(Vector3), typeof(Vector3) });
                AdapterUtil.Block(harmony, mc, "SendScoutXp", new[] { typeof(int), typeof(bool) });
                BlockAny(harmony, mc, "SendPassive");
                BlockAny(harmony, mc, "SendHunterPassive");
                BlockAny(harmony, mc, "SendDevCommand");
                BlockAny(harmony, mc, "SendItemChoiceLock");

                // 5.3 执行入口
                BlockAny(harmony, mc, "HostRegisterChoice");
                BlockAny(harmony, mc, "GrantRoleItem");
                AdapterUtil.Block(harmony, mc, "IsAtPeak", new[] { typeof(int) });
                AdapterUtil.Block(harmony, mc, "CastVote", new[] { typeof(int) });
                BlockAny(harmony, mc, "AcceptAuthor");
                BlockAny(harmony, mc, "RejectNet");
                BlockAny(harmony, mc, "RequestRoleItem");
                BlockAny(harmony, mc, "HandleDevCommand");
                Block0(harmony, mc, "HandleInput");
                Block0(harmony, mc, "SummitCheck");
                Block0(harmony, mc, "UpdateGrowthReport");
                Block0(harmony, mc, "RequestGrowthSnapshot");
                Block0(harmony, mc, "ReportItemChosen");
                Block0(harmony, mc, "StartFreezeIfAllChosen");
                Block0(harmony, mc, "StartFreeze");
                Block0(harmony, mc, "UpdateForcedReturn");
                Block0(harmony, mc, "UpdateItemStateSync");
                Block0(harmony, mc, "UpdateChoiceState");

                // ModeNet 静态发包器（PeakModeRpc 已在 InstallRpcBridge 里用自定义 prefix 接收）
                string mn = ModeNetTypeName;
                AdapterUtil.Block(harmony, mn, "Send", new[] { typeof(byte[]), typeof(RpcTarget) });
                AdapterUtil.Block(harmony, mn, "SendToPlayer", new[] { typeof(byte[]), typeof(Photon.Realtime.Player) });

                Plugin.Log.LogInfo("[hostpermission] Q_HunterMode 已安装 → 拦截它的握手/广播/执行入口。");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] 安装 HunterMode 拦截失败: " + ex);
            }
        }

        private static void Block0(Harmony harmony, string type, string method)
        {
            AdapterUtil.Block(harmony, type, method, Type.EmptyTypes);
        }

        private static void BlockAny(Harmony harmony, string type, string method)
        {
            // 参数里含模组内部枚举（Msg/ SurvivorItemKind/DevAction 等）时无法 typeof，按唯一方法名定位；
            // 若重载歧义 AccessTools 会抛异常并被 AdapterUtil.Block 捕获记日志，不影响其它拦截。
            AdapterUtil.Block(harmony, type, method, null);
        }

        // ------------------------------------------------------------ 房主权限闸门（原模组已安装时）

        /// <summary>需要房主处理的客户端上行请求：Vote/SurvivorSummit/ItemChosen/ItemRequest/Growth/GrowthRequest。</summary>
        private static bool IsHostRequest(byte msg)
        {
            switch (msg)
            {
                case MsgVote:
                case MsgSurvivorSummit:
                case MsgItemChosen:
                case MsgItemRequest:
                case MsgGrowth:
                case MsgGrowthRequest:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Harmony 前缀（PeakMode.Runtime.ModeNet.PeakModeRpc(byte[] payload, PhotonMessageInfo info)）：
        /// 只对「客户端→房主请求」做授权闸门 —— 已授权放行给原模组执行，未授权跳过原处理；
        /// HelloAck/HelloReq/Mode/Phase/HostOnly 广播等其它帧一律放行。
        /// 参数名 payload / info 与原方法一致；sender 从 PhotonMessageInfo.Sender 取。
        /// </summary>
        private static bool GatePrefix(byte[] payload, PhotonMessageInfo info)
        {
            try
            {
                if (payload == null) return true;
                if (!TryUnframe(payload, out _, out _, out byte[]? body)) return true;
                if (body == null || body.Length == 0) return true;
                if (!IsHostRequest(body[0])) return true;

                int sender = 0;
                Photon.Realtime.Player? p = info.Sender;
                if (p != null) sender = p.ActorNumber;
            return AdapterUtil.Allowed(sender, Perm.Status);
            }
            catch
            {
                return true; // 闸门判定异常时不拦，交给原模组按原逻辑处理/丢弃
            }
        }

        internal static void InstallGates(Harmony harmony)
        {
            try
            {
                if (!AdapterUtil.Installed(Guid)) return;

                var prefix = typeof(Adapter_HunterMode).GetMethod(
                    nameof(GatePrefix),
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                if (prefix == null) return;

                AdapterUtil.PatchPrefix(harmony, ModeNetTypeName, "PeakModeRpc",
                    new[] { typeof(byte[]), typeof(PhotonMessageInfo) }, prefix);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] 安装 HunterMode gate 失败: " + ex);
            }
        }

        // ------------------------------------------------------------ 入站 RPC 桥接

        /// <summary>
        /// Harmony prefix：拦截原版 ModeNet.PeakModeRpc，把 payload 交给本适配器，再跳过原版 OnPacket。
        /// 参数名必须与目标方法一致（payload / info），Harmony 才能按名注入。
        /// </summary>
        private static bool PeakModeRpcPrefix(byte[]? payload, PhotonMessageInfo info)
        {
            try
            {
                int sender = 0;
                Photon.Realtime.Player? p = info.Sender;
                if (p != null) sender = p.ActorNumber;
                HandleIncoming(payload, sender);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] HunterMode PeakModeRpcPrefix: " + ex.Message);
            }
            return false;
        }

        private static void InstallRpcBridge(Harmony harmony)
        {
            try
            {
                Type? t = AccessTools.TypeByName(ModeNetTypeName);
                if (t == null) return;

                var m = AccessTools.Method(t, "PeakModeRpc", new[] { typeof(byte[]), typeof(PhotonMessageInfo) });
                if (m == null)
                {
                    Plugin.Log.LogWarning("[hostpermission] HunterMode 找不到 ModeNet.PeakModeRpc，HelloAck 无法接管。");
                    return;
                }

                harmony.Patch(m, prefix: new HarmonyMethod(AccessTools.Method(typeof(Adapter_HunterMode), nameof(PeakModeRpcPrefix))));
                _modeNetType = t;
                _lookedUpModeNetType = true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] 拦截 HunterMode ModeNet.PeakModeRpc 失败: " + ex);
            }
        }

        private static void EnsureReceiver()
        {
            Character? local = Character.localCharacter;
            if (local == null)
            {
                _hookedCharacter = null;
                return;
            }
            if (ReferenceEquals(local, _hookedCharacter)) return;
            _hookedCharacter = local;

            PhotonView? pv = local.photonView;
            if (pv == null)
            {
                _hookedCharacter = null; // PhotonView 尚未就绪：下帧重试
                return;
            }

            if (!_lookedUpModeNetType)
            {
                _lookedUpModeNetType = true;
                _modeNetType = AccessTools.TypeByName(ModeNetTypeName);
            }

            Type? modeNetType = _modeNetType;
            if (modeNetType != null)
            {
                Component? native = local.GetComponent(modeNetType);
                if (native != null)
                {
                    // 原版 ModeNet 已在本地 Character 上；它的 PeakModeRpc 已由 prefix 接管，避免同名 RPC 重复注册。
                    return;
                }
            }

            if (local.GetComponent<HunterModeRpcReceiver>() == null)
            {
                local.gameObject.AddComponent<HunterModeRpcReceiver>();
                TryRefreshRpcCache(pv);
            }
        }

        private static void TryRefreshRpcCache(PhotonView pv)
        {
            try
            {
                var m = AccessTools.Method(typeof(PhotonView), "RefreshRpcMonoBehaviourCache", Type.EmptyTypes);
                if (m != null) m.Invoke(pv, null);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] HunterMode RefreshRpcMonoBehaviourCache: " + ex.Message);
            }
        }

        private static bool InRun()
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (!scene.isLoaded || scene.name == "Airport") return false;
            return RunManager.Instance != null;
        }

        private static void ResetRun()
        {
            _wasInRun = false;
            _runEnteredAt = -1f;
            _helloSent = false;
            _lastRosterSig = "";
            _acks.Clear();
        }

        private static string RosterSignature(Photon.Realtime.Player[] players)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < players.Length; i++)
            {
                Photon.Realtime.Player p = players[i];
                if (p != null) sb.Append(p.ActorNumber).Append(',');
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------ 发送（HelloReq / Mode / Phase / GrowthSync）

        private static bool SendHandshake()
        {
            if (!SendPayload(BuildPayload(MsgHelloReq), RpcTarget.All)) return false;

            // 原版顺序（RoomTick Lobby 分支）：HelloReq, Mode, Phase。
            // 这里只发 Phase=Lobby：ModeEnabled=true 但客户端不会进入 HeadStart/Active 玩法。
            // TODO: 完整状态机（Voting/HeadStart/Active/Hunter/Outcome）未实现；步入玩法还要继续发 Msg.Phase/Hunter。
            SendPayload(BuildModePayload(true, false), RpcTarget.All);
            SendPayload(BuildPhasePayload(PhaseLobby, 0.0), RpcTarget.All);
            return true;
        }

        private static bool SendPayload(byte[] payload, RpcTarget target)
        {
            if (payload == null || payload.Length == 0) return false;

            byte seq = _seq;
            _seq = unchecked((byte)(_seq + 1));
            byte[] frame = Frame(PacketKindCommand, seq, payload);
            if (frame.Length == 0) return false;

            Character? c = Character.localCharacter;
            if (c == null) return false;
            PhotonView? pv = c.photonView;
            if (pv == null) return false;

            try
            {
                pv.RPC("PeakModeRpc", target, new object[] { frame });
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] HunterMode RPC 发送失败: " + ex.Message);
                return false;
            }
        }

        private static bool SendPayloadToPlayer(byte[] payload, Photon.Realtime.Player targetPlayer)
        {
            if (payload == null || payload.Length == 0 || targetPlayer == null) return false;

            byte seq = _seq;
            _seq = unchecked((byte)(_seq + 1));
            byte[] frame = Frame(PacketKindCommand, seq, payload);
            if (frame.Length == 0) return false;

            Character? c = Character.localCharacter;
            if (c == null) return false;
            PhotonView? pv = c.photonView;
            if (pv == null) return false;

            try
            {
                pv.RPC("PeakModeRpc", targetPlayer, new object[] { frame });
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] HunterMode 单播 RPC 发送失败: " + ex.Message);
                return false;
            }
        }

        private static byte[] BuildPayload(byte msg, Action<System.IO.BinaryWriter>? writeBody = null)
        {
            using (var ms = new System.IO.MemoryStream())
            using (var w = new System.IO.BinaryWriter(ms))
            {
                w.Write(msg);
                if (writeBody != null) writeBody(w);
                w.Flush();
                return ms.ToArray();
            }
        }

        private static byte[] BuildModePayload(bool enabled, bool endgameMode)
        {
            return BuildPayload(MsgMode, w =>
            {
                w.Write(enabled);
                w.Write(endgameMode);
            });
        }

        private static byte[] BuildPhasePayload(byte phase, double endsAt)
        {
            return BuildPayload(MsgPhase, w =>
            {
                w.Write(phase);
                w.Write(endsAt);
            });
        }

        private static byte[] BuildGrowthSyncPayload(int actor, byte[] snapshot)
        {
            return BuildPayload(MsgGrowthSync, w =>
            {
                w.Write(actor);
                w.Write(snapshot.Length);
                w.Write(snapshot);
            });
        }

        // ------------------------------------------------------------ 帧编解码（小端）

        private static byte[] Frame(byte kind, int seq, byte[]? payload)
        {
            if (payload == null) payload = Array.Empty<byte>();
            if (payload.Length > MaxPayloadBytes) return Array.Empty<byte>();

            using (var ms = new System.IO.MemoryStream(payload.Length + HeaderBytes))
            using (var w = new System.IO.BinaryWriter(ms))
            {
                w.Write(ProtocolMagic);       // 0x50, 1B
                w.Write(ProtocolVersion);     // 15, 1B
                w.Write(kind);                // 1B（原版只发 Command=3）
                w.Write(seq);                 // int32, 4B（注意不是 1 字节）
                w.Write((ushort)payload.Length); // uint16, 2B
                w.Write(payload);             // N
                w.Write(Fnv1a32(payload));    // uint32, 4B
                w.Flush();
                return ms.ToArray();
            }
        }

        private static bool TryUnframe(byte[]? data, out byte kind, out int seq, out byte[]? payload)
        {
            kind = 0;
            seq = 0;
            payload = null;

            if (data == null || data.Length < HeaderBytes) return false;
            if (data[0] != ProtocolMagic || data[1] != ProtocolVersion) return false;

            kind = data[2];
            seq = data[3] | (data[4] << 8) | (data[5] << 16) | (data[6] << 24);
            int len = data[7] | (data[8] << 8);
            if (len > MaxPayloadBytes) return false;
            if (data.Length != HeaderBytes + len) return false;

            byte[] body = new byte[len];
            Array.Copy(data, 9, body, 0, len);

            int cso = 9 + len;
            uint checksum = (uint)(data[cso] | (data[cso + 1] << 8) | (data[cso + 2] << 16) | (data[cso + 3] << 24));
            if (Fnv1a32(body) != checksum) return false;

            payload = body;
            return true;
        }

        private static uint Fnv1a32(byte[] bytes)
        {
            uint h = 2166136261u;
            for (int i = 0; i < bytes.Length; i++)
            {
                h ^= bytes[i];
                h = unchecked(h * 16777619u);
            }
            return h;
        }

        private static int ReadInt32LE(byte[] p, int offset)
        {
            return p[offset] | (p[offset + 1] << 8) | (p[offset + 2] << 16) | (p[offset + 3] << 24);
        }

        /// <summary>读取 BinaryWriter.Write(string) 的格式：7-bit 长度前缀 + UTF-8。</summary>
        private static bool TryReadBinaryString(byte[] payload, int offset, int maxLen, out string value)
        {
            value = "";
            if (offset < 0 || offset >= payload.Length) return false;

            int pos = offset;
            int len = 0;
            int shift = 0;
            bool done = false;
            for (int i = 0; i < 5; i++)
            {
                if (pos >= payload.Length) return false;
                byte b = payload[pos++];
                len |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    done = true;
                    break;
                }
                shift += 7;
            }
            if (!done) return false;
            if (len < 0 || len > maxLen) return false;
            if (payload.Length - pos < len) return false;

            try
            {
                value = System.Text.Encoding.UTF8.GetString(payload, pos, len);
            }
            catch
            {
                return false;
            }
            return true;
        }

        // ------------------------------------------------------------ 入站帧处理

        internal static void HandleIncoming(byte[]? data, int senderActor)
        {
            try
            {
                if (!Plugin.Enabled.Value) return;
                if (PhotonNetwork.OfflineMode) return;
                if (!HostState.IsRealMaster || !PhotonNetwork.InRoom) return;

                if (!TryUnframe(data, out _, out _, out byte[]? payload)) return;
                if (payload == null || payload.Length == 0) return;

                Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
                Photon.Realtime.Room? room = PhotonNetwork.CurrentRoom;
                if (local == null || room == null) return;
                if (senderActor <= 0 || senderActor == local.ActorNumber) return;

                Photon.Realtime.Player? sender = room.GetPlayer(senderActor);
                if (sender == null) return;

                byte msg = payload[0];

                // HelloAck 是纯握手回包：不执行请求，只记 _acks[actor]=版本（原版也不做版本门控）。
                if (msg == MsgHelloAck)
                {
                    if (senderActor == room.MasterClientId) return;
                    if (TryReadBinaryString(payload, 1, 64, out string version))
                    {
                        _acks[senderActor] = version;
                        if (version != BuildVersion)
                            Plugin.Log.LogDebug($"[hostpermission] HunterMode HelloAck sender={senderActor} version={version} (本地 {BuildVersion})");
                    }
                    return;
                }

                // 其余均为「请房主代做」的客户端上行请求：必须先过授权名单。
                if (!AdapterUtil.Allowed(senderActor, Perm.Status)) return;
                if (senderActor == room.MasterClientId) return;

                switch (msg)
                {
                    case MsgVote:
                    {
                        if (payload.Length != 9) return;
                        int voter = ReadInt32LE(payload, 1);
                        int target = ReadInt32LE(payload, 5);
                        if (voter != senderActor) return;
                        if (room.GetPlayer(target) == null) return;
                        // TODO: 房主端 State.CastVote(voter, target) + Phase=Voting/HeadStart 状态机（投票结束时抽猎人）。
                        Plugin.Log.LogDebug($"[hostpermission] HunterMode Vote 校验通过 voter={voter} target={target}");
                        return;
                    }

                    case MsgSurvivorSummit:
                    {
                        if (payload.Length != 5) return;
                        int actor = ReadInt32LE(payload, 1);
                        if (actor != senderActor) return;
                        // TODO: IsAtPeak(actor) 校验 → State.SurvivorSummited → 广播 Outcome(SurvivorWin) + 5s 后回机场。
                        Plugin.Log.LogDebug($"[hostpermission] HunterMode SurvivorSummit 校验通过 actor={actor}");
                        return;
                    }

                    case MsgItemChosen:
                    {
                        if (payload.Length != 6) return;
                        int actor = ReadInt32LE(payload, 1);
                        byte kind = payload[5];
                        if (actor != senderActor || kind > 2) return;
                        // TODO: HostRegisterChoice(actor, kind)：_actorChoices、广播 ItemChoiceLock(23)、GrantRoleItem、StartFreezeIfAllChosen。
                        Plugin.Log.LogDebug($"[hostpermission] HunterMode ItemChosen 校验通过 actor={actor} kind={kind}");
                        return;
                    }

                    case MsgItemRequest:
                    {
                        if (payload.Length != 7) return;
                        int actor = ReadInt32LE(payload, 1);
                        byte kind = payload[5];
                        // payload[6] 是 bool hunter；原版读出但丢弃，这里同样忽略。
                        if (actor != senderActor || kind > 2) return;
                        // TODO: GrantRoleItem(actor, actor==HunterActor, kind)（RoleItems.EnsureFor 发游戏内身份物品）。
                        Plugin.Log.LogDebug($"[hostpermission] HunterMode ItemRequest 校验通过 actor={actor} kind={kind}");
                        return;
                    }

                    case MsgGrowth:
                    {
                        // [24][int len][byte[len]]，len 1..512；快照对房主是 opaque 字节。
                        if (payload.Length < 5) return;
                        int len = ReadInt32LE(payload, 1);
                        if (len < 1 || len > 512 || payload.Length != 5 + len) return;
                        var snapshot = new byte[len];
                        Array.Copy(payload, 5, snapshot, 0, len);
                        _growthByActor[senderActor] = snapshot;
                        Plugin.Log.LogDebug($"[hostpermission] HunterMode Growth 快照缓存 sender={senderActor} len={len}");
                        return;
                    }

                    case MsgGrowthRequest:
                    {
                        // [25][int actor]；原版要求 claimed author == sender。
                        if (payload.Length != 5) return;
                        int actor = ReadInt32LE(payload, 1);
                        if (actor != senderActor) return;

                        if (_growthByActor.TryGetValue(actor, out byte[]? snapshot)
                            && snapshot != null && snapshot.Length >= 1 && snapshot.Length <= 512)
                        {
                            Photon.Realtime.Player? target = room.GetPlayer(actor);
                            if (target != null)
                                SendPayloadToPlayer(BuildGrowthSyncPayload(actor, snapshot), target);
                        }
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] HunterMode HandleIncoming: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// 房主本地 Character 上的 [PunRPC] 接收器。原版 Q_HunterMode 未安装（或本地 Character 上没有原版 ModeNet）时，
    /// 由 Adapter_HunterMode.EnsureReceiver 运行时挂到本地角色上，让客户端的 PeakModeRpc 能被 Photon 派发到这里。
    /// 若原版已安装并挂在同一 Character 上，则复用原版 ModeNet + Harmony prefix，不再重复挂本组件。
    /// </summary>
    public sealed class HunterModeRpcReceiver : MonoBehaviour
    {
        [PunRPC]
        public void PeakModeRpc(byte[] payload, PhotonMessageInfo info)
        {
            int sender = 0;
            try
            {
                Photon.Realtime.Player? p = info.Sender;
                if (p != null) sender = p.ActorNumber;
            }
            catch
            {
            }
            Adapter_HunterMode.HandleIncoming(payload, sender);
        }
    }
}
