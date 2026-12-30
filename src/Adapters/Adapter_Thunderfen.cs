using System;
using System.Collections.Generic;
using BepInEx.Bootstrap;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace HostPermission
{
    /// <summary>
    /// Thunderfen（local.peak.poisonforest.solo）房主端握手适配器。
    ///
    /// 没有握手请求/应答事件：握手完全靠 Photon CustomProperties。
    ///   - 房间属性 TF_MapRun2 / TF_MapChoice2 / TF_World1{ fingerprint, run, epochAt }
    ///   - 每个玩家 TF_Peer1{ fingerprint, epoch, healthy, placement[16] }
    /// 全员匹配且 placement 一致后，房主把 TF_World1[2] 改成 PhotonNetwork.Time + 0.75。
    ///
    /// 事件 180 + magic "ThunderfenMP1" 是房主 -> 全体的动作广播（不是握手）：
    /// 这里只按 EnvelopeGate 严格校验 + receipts 去重；若本地装了原模组，则反射调
    /// SharedWorld.Dispatch 把消息派发给本机的各模块订阅者。
    /// </summary>
    internal static class Adapter_Thunderfen
    {
        internal const string Guid = "local.peak.poisonforest.solo";

        private const byte EventCode = 180;
        private const string Magic = "ThunderfenMP1";

        private const string WorldKey = "TF_World1";
        private const string MapRunKey = "TF_MapRun2";
        private const string MapChoiceKey = "TF_MapChoice2";
        private const string PeerKey = "TF_Peer1";
        private const string InventoryKey = "TF_MapInventory2";

        private const int MaxInventoryMaps = 32;
        private const int ReceiptCapacity = 4096;
        private const double CommitDelay = 0.75;
        private const float PlacementTolerance = 0.01f;
        private const float InventoryWaitSeconds = 30f;
        private const float FingerprintRetrySeconds = 1f;

        private static Room? _room;
        private static int _masterId = 0;
        private static string? _lastRun;
        private static string? _fallbackRun;
        private static string? _roomFingerprint;
        private static float[]? _roomPlacement;
        private static float _choiceWaitStart = -1f;

        // 本机构建指纹（反射原模组或按规格书哈希链复刻），按 run + 所选地图缓存。
        private static string? _buildFingerprint;
        private static string? _buildFingerprintRun;
        private static string? _buildFingerprintChoice;
        private static float _nextFingerprintTryAt = 0f;

        private static readonly Queue<string> ReceiptQueue = new Queue<string>();
        private static readonly HashSet<string> Receipts = new HashSet<string>(StringComparer.Ordinal);

        // SetCustomProperties 要到服务端回包后本地缓存才更新；加节流避免回包前每帧重发同一份属性。
        private static float _nextRoomWriteAt = 0f;
        private static float _nextPeerWriteAt = 0f;
        private const float WriteThrottleSeconds = 0.5f;

        private static System.Reflection.MethodInfo? _dispatchMethod;

        // ------------------------------------------------------------------ OnEvent

        /// <summary>
        /// 事件 180：房主 -> 全体的动作广播。EnvelopeGate 与规格书一致：
        /// sender == MasterClient；object[5]{ "ThunderfenMP1", epoch, kind(&lt;40), id(&lt;100), data(object[]&lt;=32) }；
        /// receipts.Take(id) 去重（容量 4096 FIFO）。
        /// </summary>
        internal static void OnEvent(EventData e)
        {
            try
            {
                if (!Plugin.Enabled.Value || e == null || e.Code != EventCode) return;
                if (!PhotonNetwork.InRoom || PhotonNetwork.OfflineMode) return;
                if (!HostState.IsRealMaster) return;

                Room? room = PhotonNetwork.CurrentRoom;
                if (room == null) return;

                // 用房间状态里的真实 MasterClientId（不走可能被伪房主 patch 的 PhotonNetwork.MasterClient）。
                if (e.Sender <= 0 || e.Sender != room.MasterClientId) return;

                if (!(e.CustomData is object[] p) || p.Length != 5) return;
                if (!(p[0] is string magic) || !string.Equals(magic, Magic, StringComparison.Ordinal)) return;

                string? epoch = CurrentEpoch(room);
                if (string.IsNullOrEmpty(epoch)) return;

                if (!(p[1] is string envelopeEpoch) || !string.Equals(envelopeEpoch, epoch, StringComparison.Ordinal)) return;
                if (!(p[2] is string kind) || kind.Length >= 40) return;
                if (!(p[3] is string id) || id.Length >= 100) return;
                if (!(p[4] is object[] data) || data.Length > 32) return;

                if (!TakeReceipt(id)) return;

                DispatchLocally(kind, id, data);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("Adapter_Thunderfen.OnEvent: " + ex);
            }
        }

        // ------------------------------------------------------------------ Tick

        /// <summary>
        /// 每帧调用（仅真实房主生效）。只写缺失/不一致的房间/玩家属性：
        /// 选 run -> 选地图 -> 算 fingerprint -> 写 TF_World1(0.0) -> 写 TF_Peer1 ->
        /// 全员匹配/healthy/placement 一致后提交 epochAt = PhotonNetwork.Time + 0.75。
        /// </summary>
        internal static void Tick()
        {
            try
            {
                if (!Plugin.Enabled.Value)
                {
                    ResetRoomState();
                    return;
                }
                if (!PhotonNetwork.InRoom || PhotonNetwork.OfflineMode)
                {
                    ResetRoomState();
                    return;
                }
                if (!HostState.IsRealMaster)
                {
                    ResetRoomState();
                    return;
                }

                Room? room = PhotonNetwork.CurrentRoom;
                Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
                if (room == null || local == null) return;

                if (!ReferenceEquals(_room, room) || _masterId != room.MasterClientId)
                {
                    _room = room;
                    _masterId = room.MasterClientId;
                    ResetRunState();
                    ClearReceipts();
                }

                // ---- 1) run：优先 TF_MapRun2，其次 TF_World1[1]，否则生成本局 "N:" run。
                object[]? world = room.CustomProperties[WorldKey] as object[];
                string? mapRun = room.CustomProperties[MapRunKey] as string;
                string? worldRun = (world != null && world.Length == 3) ? world[1] as string : null;
                string? run = IsRun(mapRun) ? mapRun : (IsRun(worldRun) ? worldRun : null);
                if (run == null)
                {
                    if (!IsRun(_fallbackRun)) _fallbackRun = "N:" + System.Guid.NewGuid().ToString("N");
                    run = _fallbackRun!;
                }
                else
                {
                    _fallbackRun = run;
                }

                if (!string.Equals(_lastRun, run, StringComparison.Ordinal))
                {
                    _lastRun = run;
                    _roomFingerprint = null;
                    _roomPlacement = null;
                    _choiceWaitStart = -1f;
                    // epoch（= run）变了，原模组会清 receipts；这里也清，避免新 epoch 的 sequence 与旧 id 撞车。
                    ClearReceipts();
                }

                Hashtable pending = new Hashtable();
                if (!(mapRun is string currentMapRun) || !string.Equals(currentMapRun, run, StringComparison.Ordinal))
                    pending[MapRunKey] = run;

                // ---- 2) 地图选择：N: 用所有客户端 TF_MapInventory2 的交集选图；C: 只沿用已存在的合法 choice。
                string[]? choice = room.CustomProperties[MapChoiceKey] as string[];
                if (!IsChoice(run, choice))
                {
                    if (run.StartsWith("N:", StringComparison.Ordinal))
                    {
                        string[]? picked = TryPickChoice(room, run);
                        if (picked != null)
                        {
                            pending[MapChoiceKey] = picked;
                            pending[MapRunKey] = run;
                            WriteRoom(room, pending);
                            return; // 下一帧再继续：fingerprint 依赖选定地图的 ContentHash
                        }
                    }
                    if (pending.Count > 0) WriteRoom(room, pending);
                    return;
                }
                _choiceWaitStart = -1f;

                string choiceHash = choice![1];

                // ---- 3) 指纹：同 run 已有 TF_World1[0] 直接沿用；装了原模组用它的 Fingerprint()；
                //         没装则只能从已有 TF_Peer1 借同构建指纹（新 run 无法凭空造出）。
                string? fp = ResolveRoomFingerprint(world, run, choiceHash);
                if (fp == null)
                {
                    if (pending.Count > 0) WriteRoom(room, pending);
                    return;
                }

                // ---- 4) TF_World1：缺失/不一致/epochAt 非法时重写。
                double epochAt = 0.0;
                bool worldValid = world != null && world.Length == 3
                    && world[0] is string worldFp && string.Equals(worldFp, fp, StringComparison.Ordinal)
                    && world[1] is string runInWorld && string.Equals(runInWorld, run, StringComparison.Ordinal)
                    && TryDouble(world[2], out epochAt) && epochAt >= 0.0;

                if (!worldValid)
                {
                    pending[WorldKey] = new object[3] { fp, run, 0.0 };
                    pending[MapRunKey] = run;
                    WriteRoom(room, pending);
                    return;
                }

                if (pending.Count > 0) WriteRoom(room, pending);

                // ---- 5) 本地玩家 TF_Peer1 必须写（全员统计包含房主自己）。
                // placement 取本机 admittedPose（若原模组已加载）或某个已上报客户端的 placement。
                EnsureLocalPeer(local, fp, run);
                float[]? placement = _roomPlacement;
                if (placement == null) return;

                // 已提交（epochAt > 0）后无需再统计，属性保持即可。
                if (epochAt > 0.0) return;

                // ---- 6) 全员匹配 + healthy + placement 一致（容差 0.01，16 个 float）。
                Photon.Realtime.Player[] players = PhotonNetwork.PlayerList;
                if (players == null) return;

                int peers = 0;
                int matching = 0;
                int loaded = 0;
                for (int i = 0; i < players.Length; i++)
                {
                    Photon.Realtime.Player? p = players[i];
                    if (p == null || p.IsInactive) continue;
                    peers++;

                    if (!(p.CustomProperties[PeerKey] is object[] peer) || peer.Length != 4) continue;
                    if (!(peer[0] is string peerFp) || !string.Equals(peerFp, fp, StringComparison.Ordinal)) continue;
                    if (!(peer[1] is string peerRun) || !string.Equals(peerRun, run, StringComparison.Ordinal)) continue;
                    matching++;

                    if (!(peer[2] is bool healthy) || !healthy) continue;
                    if (!(peer[3] is float[] peerPlacement) || !SamePlacement(placement, peerPlacement)) continue;
                    loaded++;
                }

                if (peers > 0 && matching == peers && loaded == peers)
                {
                    double epoch = PhotonNetwork.Time + CommitDelay;
                    Hashtable props = new Hashtable
                    {
                        { WorldKey, new object[3] { fp, run, epoch } },
                        { MapRunKey, run }
                    };
                    WriteRoom(room, props);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("Adapter_Thunderfen.Tick: " + ex);
            }
        }

        // ------------------------------------------------------------------ 房间属性：指纹

        private static string? ResolveRoomFingerprint(object[]? world, string run, string choiceHash)
        {
            // 同一 run 已发布的 TF_World1[0]：原模组也不会覆盖它（mismatch 时只会停在报错）。
            if (world != null && world.Length == 3
                && world[1] is string worldRun && string.Equals(worldRun, run, StringComparison.Ordinal)
                && world[0] is string existing && IsHex64(existing))
            {
                _roomFingerprint = existing;
                return existing;
            }

            if (_roomFingerprint != null) return _roomFingerprint;

            if (AdapterUtil.Installed(Guid))
            {
                // 装了原模组时以本机 Fingerprint() 为准，不借客户端的。
                string? installed = TryBuildFingerprint(run, choiceHash, true);
                if (installed != null)
                {
                    _roomFingerprint = installed;
                    return installed;
                }
                return null;
            }

            // 没装原模组：只能从已有 TF_Peer1（同 run）借指纹（换主/重连等场景）。
            string? peer = FindPeerFingerprint(run);
            if (peer != null)
            {
                _roomFingerprint = peer;
                return peer;
            }

            // 极端情况下本机有部分 PoisonForest 程序集/数据但没有 Solo 插件：尝试复刻哈希链。
            string? files = TryBuildFingerprint(run, choiceHash, false);
            if (files != null)
            {
                _roomFingerprint = files;
                return files;
            }

            // TODO: 房主未装 Thunderfen 且房间没有同 run 的 TF_Peer1 指纹时，无法自算指纹，
            //       握手会停在这里（客户端需要匹配的 TF_World1[0] 才会写 TF_Peer1）。后续可考虑
            //       从客户端握手前的其他属性/外部数据源取同构建指纹。
            return null;
        }

        private static string? TryBuildFingerprint(string run, string choiceHash, bool requireReady)
        {
            if (_buildFingerprint != null
                && string.Equals(_buildFingerprintRun, run, StringComparison.Ordinal)
                && string.Equals(_buildFingerprintChoice, choiceHash, StringComparison.Ordinal))
            {
                return _buildFingerprint;
            }

            float now = Time.unscaledTime;
            if (now < _nextFingerprintTryAt) return null;
            _nextFingerprintTryAt = now + FingerprintRetrySeconds;

            if (requireReady)
            {
                // 原模组在 MapRotation.Activate 后才会切换 GeneratedData 的 ContentHash；
                // 必须等本地选中的地图与房间 TF_MapChoice2[1] 一致，指纹才会和客户端相同。
                if (!SelectedFolderReady()) return null;
                if (!GeneratedContentMatches(choiceHash)) return null;
            }

            string? fp = null;
            if (AdapterUtil.Installed(Guid))
                fp = CallInstalledFingerprint();

            if (!IsHex64(fp))
                fp = ComputeFingerprintByFiles();

            if (!IsHex64(fp)) return null;

            _buildFingerprint = fp;
            _buildFingerprintRun = run;
            _buildFingerprintChoice = choiceHash;
            return fp;
        }

        private static string? FindPeerFingerprint(string run)
        {
            Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
            string? fp = PeerFingerprint(local, run);
            if (fp != null) return fp;

            Photon.Realtime.Player[] players = PhotonNetwork.PlayerList;
            if (players == null) return null;
            for (int i = 0; i < players.Length; i++)
            {
                fp = PeerFingerprint(players[i], run);
                if (fp != null) return fp;
            }
            return null;
        }

        private static string? PeerFingerprint(Photon.Realtime.Player? p, string run)
        {
            if (p == null) return null;
            if (!(p.CustomProperties[PeerKey] is object[] peer) || peer.Length != 4) return null;
            if (!(peer[0] is string fp) || !IsHex64(fp)) return null;
            if (!(peer[1] is string peerRun) || !string.Equals(peerRun, run, StringComparison.Ordinal)) return null;
            return fp;
        }

        // ------------------------------------------------------------------ 玩家属性：TF_Peer1

        private static void EnsureLocalPeer(Photon.Realtime.Player local, string fp, string run)
        {
            if (_roomPlacement == null || !IsPlacement(_roomPlacement))
                _roomPlacement = ChoosePlacement(fp, run);
            if (_roomPlacement == null) return;

            if (local.CustomProperties[PeerKey] is object[] existing && existing.Length == 4
                && existing[0] is string eFp && string.Equals(eFp, fp, StringComparison.Ordinal)
                && existing[1] is string eRun && string.Equals(eRun, run, StringComparison.Ordinal)
                && existing[2] is bool eHealthy && eHealthy
                && existing[3] is float[] ePlacement && SamePlacement(_roomPlacement, ePlacement))
            {
                return;
            }

            try
            {
                float now = Time.unscaledTime;
                if (now < _nextPeerWriteAt) return;
                _nextPeerWriteAt = now + WriteThrottleSeconds;

                local.SetCustomProperties(new Hashtable
                {
                    { PeerKey, new object[4] { fp, run, true, _roomPlacement } }
                });
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("Adapter_Thunderfen.SetCustomProperties(TF_Peer1): " + ex);
            }
        }

        private static float[]? ChoosePlacement(string fp, string run)
        {
            // 房主本地装了 Thunderfen 且 SharedWorld 已 admitted：优先用它的 admittedPose。
            float[]? pose = TryInstalledAdmittedPose();
            if (pose != null) return pose;

            Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
            pose = PeerPlacement(local, fp, run);
            if (pose != null) return pose;

            Photon.Realtime.Player[] players = PhotonNetwork.PlayerList;
            if (players == null) return null;
            for (int i = 0; i < players.Length; i++)
            {
                pose = PeerPlacement(players[i], fp, run);
                if (pose != null) return pose;
            }
            return null;
        }

        private static float[]? PeerPlacement(Photon.Realtime.Player? p, string fp, string run)
        {
            if (p == null) return null;
            if (!(p.CustomProperties[PeerKey] is object[] peer) || peer.Length != 4) return null;
            if (!(peer[0] is string peerFp) || !string.Equals(peerFp, fp, StringComparison.Ordinal)) return null;
            if (!(peer[1] is string peerRun) || !string.Equals(peerRun, run, StringComparison.Ordinal)) return null;
            if (!(peer[2] is bool healthy) || !healthy) return null;
            if (!(peer[3] is float[] placement) || !IsPlacement(placement)) return null;
            return CopyPlacement(placement);
        }

        private static bool IsPlacement(float[]? p)
        {
            if (p == null || p.Length != 16) return false;
            for (int i = 0; i < 16; i++)
                if (!AdapterUtil.Finite(p[i])) return false;
            return true;
        }

        private static bool SamePlacement(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != 16 || b.Length != 16) return false;
            for (int i = 0; i < 16; i++)
            {
                if (!AdapterUtil.Finite(a[i]) || !AdapterUtil.Finite(b[i])) return false;
                if (Math.Abs(a[i] - b[i]) > PlacementTolerance) return false;
            }
            return true;
        }

        private static float[] CopyPlacement(float[] p)
        {
            float[] copy = new float[16];
            Array.Copy(p, copy, 16);
            return copy;
        }

        // ------------------------------------------------------------------ 地图清单与 Pick

        private static string[]? TryPickChoice(Room room, string run)
        {
            Photon.Realtime.Player[] players = PhotonNetwork.PlayerList;
            if (players == null) return null;

            List<string[]> lists = new List<string[]>();
            int missing = 0;

            for (int i = 0; i < players.Length; i++)
            {
                Photon.Realtime.Player? p = players[i];
                if (p == null || p.IsLocal || p.IsInactive) continue;

                if (p.CustomProperties[InventoryKey] is string[] inventory && IsInventory(run, inventory))
                    lists.Add(inventory);
                else
                    missing++;
            }

            if (lists.Count == 0)
            {
                if (missing > 0 && _choiceWaitStart < 0f) _choiceWaitStart = Time.unscaledTime;
                return null;
            }

            if (missing > 0)
            {
                if (_choiceWaitStart < 0f) _choiceWaitStart = Time.unscaledTime;
                // 规格书：最多等 30s；超时后只用已上报的清单继续（HostPermission 自己的兜底策略）。
                if (Time.unscaledTime - _choiceWaitStart < InventoryWaitSeconds) return null;
            }

            HashSet<string>? common = null;
            for (int k = 0; k < lists.Count; k++)
            {
                string[] inventory = lists[k];
                if (common == null)
                {
                    common = new HashSet<string>(StringComparer.Ordinal);
                    for (int j = 1; j < inventory.Length; j++) common.Add(inventory[j]);
                }
                else
                {
                    HashSet<string> next = new HashSet<string>(StringComparer.Ordinal);
                    for (int j = 1; j < inventory.Length; j++)
                    {
                        string hash = inventory[j];
                        if (common.Contains(hash)) next.Add(hash);
                    }
                    common = next;
                }
                if (common.Count == 0) return null;
            }

            if (common == null || common.Count == 0) return null;

            List<string> sorted = new List<string>(common);
            sorted.Sort(StringComparer.Ordinal);

            string pick = PickForToday(sorted);
            if (!IsHex64(pick)) return null;

            // 仅用于客户端找不到该 hash 时的提示；客户端 Activate 成功时用本地 maps 里的 Name。
            string name = "Thunderfen " + pick.Substring(0, 12);
            return new string[3] { run, pick, name };
        }

        /// <summary>MapSelection.Pick 的复刻：当日 UTC 日期 SHA256 前 4 字节（大端）做索引。</summary>
        private static string PickForToday(List<string> sortedHashes)
        {
            string day = System.DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            byte[] hash = Sha256Bytes(System.Text.Encoding.UTF8.GetBytes(day));
            uint index = ((uint)hash[0] << 24) | ((uint)hash[1] << 16) | ((uint)hash[2] << 8) | hash[3];
            return sortedHashes[(int)(index % (uint)sortedHashes.Count)];
        }

        private static bool IsInventory(string run, string[]? inv)
        {
            if (!IsRun(run) || inv == null) return false;
            if (inv.Length < 2 || inv.Length > MaxInventoryMaps + 1) return false;
            if (!string.Equals(inv[0], run, StringComparison.Ordinal)) return false;
            for (int i = 1; i < inv.Length; i++)
                if (!IsHex64(inv[i])) return false;
            return true;
        }

        // ------------------------------------------------------------------ 属性读写与工具

        private static string? CurrentEpoch(Room room)
        {
            if (room.CustomProperties[WorldKey] is object[] world && world.Length == 3
                && world[1] is string epoch && !string.IsNullOrEmpty(epoch))
                return epoch;
            return null;
        }

        private static void WriteRoom(Room room, Hashtable props)
        {
            if (props == null || props.Count == 0) return;
            try
            {
                float now = Time.unscaledTime;
                if (now < _nextRoomWriteAt) return;
                _nextRoomWriteAt = now + WriteThrottleSeconds;

                room.SetCustomProperties(props);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("Adapter_Thunderfen.SetCustomProperties(room): " + ex);
            }
        }

        private static bool IsRun(string? run)
        {
            if (run == null || run.Length != 34) return false;
            if (!run.StartsWith("N:", StringComparison.Ordinal) && !run.StartsWith("C:", StringComparison.Ordinal)) return false;
            return System.Guid.TryParseExact(run.Substring(2), "N", out _);
        }

        private static bool IsHex64(string? s)
        {
            if (s == null || s.Length != 64) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }
            return true;
        }

        private static bool IsChoice(string run, string[]? choice)
        {
            return IsRun(run) && choice != null && choice.Length == 3
                && string.Equals(choice[0], run, StringComparison.Ordinal)
                && IsHex64(choice[1])
                && !string.IsNullOrEmpty(choice[2]);
        }

        private static bool TryDouble(object? value, out double d)
        {
            switch (value)
            {
                case double dv: d = dv; break;
                case float fv: d = fv; break;
                case int iv: d = iv; break;
                case long lv: d = lv; break;
                default: d = 0.0; return false;
            }
            return !double.IsNaN(d) && !double.IsInfinity(d);
        }

        private static void ResetRunState()
        {
            _lastRun = null;
            _fallbackRun = null;
            _roomFingerprint = null;
            _roomPlacement = null;
            _choiceWaitStart = -1f;
        }

        private static void ResetRoomState()
        {
            if (_room != null || _masterId != 0 || Receipts.Count > 0)
            {
                _room = null;
                _masterId = 0;
                ResetRunState();
                ClearReceipts();
            }
        }

        private static bool TakeReceipt(string id)
        {
            if (Receipts.Contains(id)) return false;
            Receipts.Add(id);
            ReceiptQueue.Enqueue(id);
            while (ReceiptQueue.Count > ReceiptCapacity)
            {
                string old = ReceiptQueue.Dequeue();
                Receipts.Remove(old);
            }
            return true;
        }

        private static void ClearReceipts()
        {
            ReceiptQueue.Clear();
            Receipts.Clear();
        }

        // ------------------------------------------------------------------ 反射原模组

        private static void DispatchLocally(string kind, string id, object[] data)
        {
            if (!AdapterUtil.Installed(Guid)) return;
            try
            {
                if (_dispatchMethod == null)
                {
                    Type? type = AccessTools.TypeByName("PoisonForestSolo.SharedWorld");
                    if (type == null) return;
                    _dispatchMethod = AccessTools.Method(type, "Dispatch",
                        new[] { typeof(string), typeof(string), typeof(object[]) });
                }
                _dispatchMethod?.Invoke(null, new object[] { kind, id, data });
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("Adapter_Thunderfen.Dispatch: " + ex);
            }
        }

        private static object? GetInstalledSharedWorld()
        {
            try
            {
                Type? type = AccessTools.TypeByName("PoisonForestSolo.SharedWorld");
                if (type == null) return null;
                System.Reflection.FieldInfo? field = type.GetField("instance",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                return field?.GetValue(null);
            }
            catch
            {
                return null;
            }
        }

        private static string? CallInstalledFingerprint()
        {
            try
            {
                Type? type = AccessTools.TypeByName("PoisonForestSolo.SharedWorld");
                if (type == null) return null;
                object? instance = GetInstalledSharedWorld();
                if (instance == null) return null;

                System.Reflection.MethodInfo? method = AccessTools.Method(type, "Fingerprint", Type.EmptyTypes);
                return method?.Invoke(instance, null) as string;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("Adapter_Thunderfen.Fingerprint: " + ex);
                return null;
            }
        }

        private static float[]? TryInstalledAdmittedPose()
        {
            if (!AdapterUtil.Installed(Guid)) return null;
            try
            {
                Type? type = AccessTools.TypeByName("PoisonForestSolo.SharedWorld");
                if (type == null) return null;
                object? instance = GetInstalledSharedWorld();
                if (instance == null) return null;

                System.Reflection.FieldInfo? field = type.GetField("admittedPose",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (field?.GetValue(instance) is float[] pose && IsPlacement(pose))
                    return CopyPlacement(pose);
            }
            catch
            {
            }
            return null;
        }

        private static bool SelectedFolderReady()
        {
            try
            {
                Type? type = AccessTools.TypeByName("PoisonForestSolo.MapRotation");
                if (type == null) return false;
                System.Reflection.PropertyInfo? prop = type.GetProperty("SelectedFolder",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                return prop != null && !string.IsNullOrEmpty(prop.GetValue(null) as string);
            }
            catch
            {
                return false;
            }
        }

        private static string? ReadGeneratedContentHash()
        {
            try
            {
                Type? type = AccessTools.TypeByName("PoisonForestGeneration.GeneratedData");
                if (type == null) return null;
                System.Reflection.PropertyInfo? prop = type.GetProperty("ContentHash",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                return prop?.GetValue(null) as string;
            }
            catch
            {
                return null;
            }
        }

        private static bool GeneratedContentMatches(string choiceHash)
        {
            string? contentHash = ReadGeneratedContentHash();
            return !string.IsNullOrEmpty(contentHash)
                && string.Equals(contentHash, choiceHash, StringComparison.Ordinal);
        }

        // ------------------------------------------------------------------ 指纹哈希链复刻（规格书 §2.5）

        /// <summary>
        /// 规格书 §2.5 的原样复刻：
        /// "ThunderfenMP1" + SHA256(PllBiomeDefinition 程序集) + "|" + GeneratedData.ContentHash
        /// + 对所有 "local.peak.poisonforest." 插件（按键 Ordinal 排序）："|" + key + ":" + SHA256(dll)
        ///   若同目录存在 "&lt;dll名&gt;.settings.json" 则再拼 ":" + SettingsHash(file)；
        /// 最后对整串 UTF-8 做 SHA256，大写 hex。
        /// </summary>
        private static string? ComputeFingerprintByFiles()
        {
            try
            {
                Type? biomeType = AccessTools.TypeByName("PllBiomeDefinition");
                if (biomeType == null) return null;

                string? assemblyLocation = biomeType.Assembly.Location;
                if (string.IsNullOrEmpty(assemblyLocation) || !System.IO.File.Exists(assemblyLocation)) return null;

                string? contentHash = ReadGeneratedContentHash();
                if (string.IsNullOrEmpty(contentHash)) return null;

                System.Text.StringBuilder sb = new System.Text.StringBuilder(Magic);
                sb.Append(Sha256Hex(System.IO.File.ReadAllBytes(assemblyLocation)));
                sb.Append('|').Append(contentHash);

                List<string> keys = new List<string>();
                foreach (KeyValuePair<string, BepInEx.PluginInfo> item in Chainloader.PluginInfos)
                {
                    if (item.Key.StartsWith("local.peak.poisonforest.", StringComparison.Ordinal))
                        keys.Add(item.Key);
                }
                keys.Sort(StringComparer.Ordinal);

                for (int i = 0; i < keys.Count; i++)
                {
                    string key = keys[i];
                    if (!Chainloader.PluginInfos.TryGetValue(key, out BepInEx.PluginInfo? info) || info == null) return null;

                    string? location = info.Location;
                    if (string.IsNullOrEmpty(location) || !System.IO.File.Exists(location)) return null;

                    sb.Append('|').Append(key).Append(':').Append(Sha256Hex(System.IO.File.ReadAllBytes(location)));

                    string dir = System.IO.Path.GetDirectoryName(location) ?? "";
                    string settingsPath = System.IO.Path.Combine(dir,
                        System.IO.Path.GetFileNameWithoutExtension(location) + ".settings.json");
                    if (System.IO.File.Exists(settingsPath))
                        sb.Append(':').Append(SettingsHash(settingsPath));
                }

                return Sha256Hex(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("Adapter_Thunderfen.ComputeFingerprintByFiles: " + ex);
                return null;
            }
        }

        private static string SettingsHash(string path)
        {
            string input = System.IO.File.ReadAllText(path);
            input = System.Text.RegularExpressions.Regex.Replace(input,
                "\"(?:showOverlay|spawnKey|clearKey|presetKey|forceStrikeKey|toggleAutomaticKey)\"\\s*:\\s*(?:true|false|\"[^\"]*\")\\s*,?",
                "");
            input = System.Text.RegularExpressions.Regex.Replace(input, ",\\s*}", "}");

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            bool inString = false;
            bool escaped = false;
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (inString || !char.IsWhiteSpace(c))
                {
                    sb.Append(c);
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (c == '\\' && inString)
                    {
                        escaped = true;
                    }
                    else if (c == '"')
                    {
                        inString = !inString;
                    }
                }
            }
            return Sha256Hex(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
        }

        private static string Sha256Hex(byte[] bytes)
        {
            byte[] hash = Sha256Bytes(bytes);
            return BitConverter.ToString(hash).Replace("-", "");
        }

        private static byte[] Sha256Bytes(byte[] bytes)
        {
            using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                return sha.ComputeHash(bytes);
        }

        // ------------------------------------------------------------------ 房主权限闸门

        /// <summary>
        /// Thunderfen 没有「客户端请求房主代做」的事件：
        ///   - 事件 180 是房主 → 全体的动作广播，接收端 EnvelopeGate 强制 sender == MasterClient，
        ///     客户端发来的 180 本来就会被原模组拒绝，无需再加闸门；
        ///   - 客户端唯一上行的 TF_MapInventory2 是玩家 CustomProperties（不是 Photon 事件），
        ///     无法在 SharedWorld.Receive 上按 Sender 拦截；它只是选图用的握手清单，
        ///     OnEvent 里也没有与之对应的 Allowed 校验分支。
        /// 因此 InstallGates 是空操作，不挂任何 Harmony 前缀（Thunderfen.Receive 保持原样）。
        /// </summary>
        internal static void InstallGates(Harmony harmony)
        {
            if (!AdapterUtil.Installed(Guid)) return;
            // 空操作：没有需要房主权限的客户端事件请求。
        }

        // ------------------------------------------------------------------ 已安装原模组的拦截

        /// <summary>
        /// 房主本地也装了 Thunderfen 时，拦掉它自己的握手/广播入口：
        ///   - Receive(EventData)：180 接收入口（避免和本适配器的 EnvelopeGate 重复处理）
        ///   - Emit(string, object[], bool)：180 动作广播
        ///   - Charge(string, int, float, float, long)：charge 广播
        ///   - Tick()：握手主逻辑 + TF_World1/TF_Peer1/epochAt 写入
        /// 不拦 Dispatch（本地派发路径）以及各子模块的 OnShared（保留本机视觉/效果）。
        ///
        /// TODO: HostPermission 目前只接管握手属性；Emit/Charge/Tick 被拦后，
        ///       房主本地装了原模组时这些动作广播/本地 ready 状态不会推进，
        ///       需要后续在本适配器里补 180 的 kind 级转发 + 本地 Dispatch。
        /// </summary>
        internal static void InstallBlocks(Harmony harmony)
        {
            try
            {
                if (!AdapterUtil.Installed(Guid)) return;

                const string SharedWorld = "PoisonForestSolo.SharedWorld";

                AdapterUtil.Block(harmony, SharedWorld, "Receive", new[] { typeof(EventData) });
                AdapterUtil.Block(harmony, SharedWorld, "Emit", new[] { typeof(string), typeof(object[]), typeof(bool) });
                AdapterUtil.Block(harmony, SharedWorld, "Charge", new[] { typeof(string), typeof(int), typeof(float), typeof(float), typeof(long) });
                AdapterUtil.Block(harmony, SharedWorld, "Tick", Type.EmptyTypes);

                Plugin.Log.LogInfo("[hostpermission] Thunderfen 已安装 → 拦截它的握手/广播入口（Receive/Emit/Charge/Tick）。");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] Thunderfen InstallBlocks 失败: " + ex);
            }
        }
    }
}
