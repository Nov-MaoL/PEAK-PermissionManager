using System;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;

namespace HostPermission
{
    /// <summary>
    /// The All You Need Save Manager Continued
    /// （GUID "com.lucasandersen.peakallyouneedsavemanager"）房主端协议适配器。
    /// 规格书：D:\DSH-Go\peak-market-scan\handshake_specs\Save_Manager_Continued.md
    ///
    /// 该模组的 173 协议不是客户端主动握手：probe / restore / world-probe / luggage /
    /// scene-check|prepare|arm|ready|finish|cancel 都由房主发起，客户端只回 reply / scene-reply。
    /// HostPermission 没有真实的存档/读档上下文：
    ///   - 主动发 probe 没有等待方，reply 无法匹配，还会让客户端误以为房主在做存档恢复；
    ///   - 主动发 restore / luggage / scene-* 会直接改写玩家位置、物品或场景状态。
    /// 因此这里不主动发起任何 173 请求（Tick 有意留空）：
    ///   - OnEvent：只严格解析 object[7] 固定信封，校验并识别 reply / scene-reply 后丢弃；
    ///   - InstallBlocks：房主本地装了该模组时拦掉它的 173 收发与恢复入口（规格书 §5）。
    /// </summary>
    internal static class Adapter_SaveManager
    {
        internal const string Guid = "com.lucasandersen.peakallyouneedsavemanager";

        private const byte EventCode = 173;
        private const int ProtocolVersion = 6;
        private const string Magic = "com.lucasandersen.peakallyouneedsavemanager";

        private const int EnvelopeLength = 7;
        private const int MaxKindLength = 32;
        private const int MaxRequestIdLength = 64;
        private const int MaxReplyPayloadLength = 4096; // reply/scene-reply 只带错误字符串

        // ------------------------------------------------------------ 入口

        internal static void OnEvent(EventData e)
        {
            try
            {
                if (!Plugin.Enabled.Value || e == null) return;
                if (e.Code != EventCode) return;
                if (!PhotonNetwork.InRoom || !HostState.IsRealMaster) return;

                if (!TryReadEnvelope(e.CustomData, out string kind, out string requestId,
                        out int viewId, out int expiresAt, out string payload))
                    return;

                // 客户端只会发 reply / scene-reply；其他 kind 属于房主→客户端方向，直接忽略。
                if (kind == "reply")
                {
            // reply 是房主请求的应答，不做权限拦截
                    if (payload.Length > MaxReplyPayloadLength) return;

                    // 规格书 §4.3：房主只有在 ownerLoadReplies[requestId] 匹配 actor + viewId 时才消费 reply。
                    // HostPermission 从不发起 probe/restore，没有可匹配的请求记录，因此这里只做严格校验 + 调试记录。
                    Plugin.Log.LogDebug(
                        $"[hostpermission] SaveManager reply actor={e.Sender} view={viewId} requestIdLen={requestId.Length} " +
                        $"ok={payload.Length == 0} errLen={payload.Length}");
                    return;
                }

                if (kind == "scene-reply")
                {
            // scene-reply 是房主请求的应答，不做权限拦截
                    if (payload.Length > MaxReplyPayloadLength) return;
                    if (viewId != 0) return; // 规格书 §3.2：scene-reply 要求 viewId == 0
                    if (expiresAt <= PhotonNetwork.ServerTimestamp) return; // 且未过期才进 Acknowledge

                    // 规格书 §4.6：房主只有在 sceneLoadBarrier 匹配 requestId + sender 时才消费 scene-reply。
                    // HostPermission 没有发起 scene-*，这里只做校验 + 调试记录。
                    Plugin.Log.LogDebug(
                        $"[hostpermission] SaveManager scene-reply actor={e.Sender} requestIdLen={requestId.Length} " +
                        $"ok={payload.Length == 0} errLen={payload.Length}");
                    return;
                }

                // TODO: 若后续要接管完整存档恢复流程，在这里按 kind 处理房主发起后的状态机，
                //       并维护 ownerLoadReplies / SceneLoadBarrier；在此之前不发起、不消费其他 kind。
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] SaveManager.OnEvent: " + ex);
            }
        }

        internal static void Tick()
        {
            // 有意不主动发起 probe / restore / world-probe / luggage / scene-*：
            // 客户端不会主动握手；restore / luggage / scene-* 属于存档恢复动作，误发会改写玩家状态。
            // TODO: 若要做完整存档恢复接管，只能在明确的房主读档操作里发起，并维护 requestId / expiresAt /
            //       ownerLoadReplies / SceneLoadBarrier（probe 5s、restore 30s、world-probe 5s、luggage 15s、
            //       scene 各阶段 8/135/10/80s）。
        }

        // ------------------------------------------------------------ 173 固定信封

        /// <summary>
        /// object[7] { magic, protocol, kind, requestId, viewId, expiresAt, payload }
        /// 严格校验长度与每一项类型；任何不符都返回 false，不抛异常。
        /// </summary>
        private static bool TryReadEnvelope(object? customData,
            out string kind, out string requestId, out int viewId, out int expiresAt, out string payload)
        {
            kind = string.Empty;
            requestId = string.Empty;
            viewId = 0;
            expiresAt = 0;
            payload = string.Empty;

            if (customData is not object[] a || a.Length != EnvelopeLength) return false;
            if (a[0] is not string magic || magic != Magic) return false;
            if (a[1] is not int protocol || protocol != ProtocolVersion) return false;
            if (a[2] is not string k || k.Length == 0 || k.Length > MaxKindLength) return false;
            if (a[3] is not string id || id.Length == 0 || id.Length > MaxRequestIdLength) return false;
            if (a[4] is not int vid || vid < 0) return false;
            if (a[5] is not int exp || exp <= 0) return false;
            if (a[6] is not string p) return false;

            kind = k;
            requestId = id;
            viewId = vid;
            expiresAt = exp;
            payload = p;
            return true;
        }

        // ------------------------------------------------------------ 房主本地已装原模组时的拦截

        /// <summary>房主本地也装了 Save Manager 时，拦掉它的 173 收发与存档恢复入口（规格书 §5 清单）。</summary>
        internal static void InstallBlocks(Harmony harmony)
        {
            try
            {
                if (harmony == null) return;
                if (!AdapterUtil.Installed(Guid)) return;

                const string P = "PEAKSaveManager.SaveManagerPlugin";

                // 173 入口 / 收发
                AdapterUtil.Block(harmony, P, "OnEvent", new[] { typeof(EventData) });
                AdapterUtil.Block(harmony, P, "SendPlayerLoadEvent",
                    new[] { typeof(int), typeof(string), typeof(string), typeof(int), typeof(int), typeof(string) });

                // 恢复 / 行李同步（部分参数为 internal/private 类型，按方法名定位）
                AdapterUtil.Block(harmony, P, "RestoreOnPlayerOwnerRoutine", null); // (Character, PlayerSnapshot)
                AdapterUtil.Block(harmony, P, "SyncLuggageClientsRoutine", new[] { typeof(string), typeof(string) });
                AdapterUtil.Block(harmony, P, "HandleLuggageRequest",
                    new[] { typeof(string), typeof(string), typeof(int), typeof(string), typeof(int) });
                AdapterUtil.Block(harmony, P, "ReceiveLuggageRoutine", null); // (LuggageBatch, int, string, int)
                AdapterUtil.Block(harmony, P, "RestoreRequestedPlayerRoutine", null); // (Character, PlayerSnapshot, int, string, int, int)

                // 共享读档 scene-*
                AdapterUtil.Block(harmony, P, "HandleSharedSceneRequest",
                    new[] { typeof(string), typeof(string), typeof(int), typeof(string), typeof(int) });
                AdapterUtil.Block(harmony, P, "SharedScenePhaseRoutine", null); // (string, string, float, IEnumerator)
                AdapterUtil.Block(harmony, P, "PrepareSharedMapRoutine", null); // (string, SaveMetadata)

                // scene-reply 确认 / owner 侧恢复核心
                AdapterUtil.Block(harmony, "PEAKSaveManager.SceneLoadBarrier", "Acknowledge",
                    new[] { typeof(int), typeof(string), typeof(string) });
                AdapterUtil.Block(harmony, "PEAKSaveManager.PlayerLoadRestoration", "Restore", null); // (IPlayerLoadTarget)
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] SaveManager.InstallBlocks: " + ex);
            }
        }

        // ------------------------------------------------------------ 房主权限闸门（房主本地已装原模组时）

        /// <summary>
        /// Save Manager 的 173 协议没有「客户端 → 房主」且需要房主权限的请求：
        /// probe / restore / world-probe / luggage / scene-* 都由房主发起；客户端只回 reply / scene-reply，
        /// 应答不是权限请求（原模组自己按 requestId + actor + viewId / SceneLoadBarrier 校验）。
        /// 因此所有消息都放行，不向 PEAKSaveManager.SaveManagerPlugin.OnEvent 挂 gate。
        /// 参数名 photonEvent 与原反编译源码 OnEvent(EventData photonEvent) 保持一致。
        /// </summary>
        private static bool GatePrefix(EventData photonEvent)
        {
            return true;
        }

        /// <summary>
        /// 没有需要房主权限的客户端请求 → 不挂任何 Harmony 前缀；保留本方法供 HostAuthorityGates.Install 统一调用。
        /// </summary>
        internal static void InstallGates(Harmony harmony)
        {
            if (harmony == null) return;
            if (!AdapterUtil.Installed(Guid)) return;
            // 无客户端发起的房主权限请求，故此处留空（保留原模组 OnEvent 原样运行）。
        }
    }
}
