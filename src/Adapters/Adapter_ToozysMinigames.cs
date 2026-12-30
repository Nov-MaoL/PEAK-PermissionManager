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
    /// Toozys Minigames（Client 1.2.0，一个程序集里三个 BepInPlugin：KOTH / PeakTag / Suite）的房主端握手适配器。
    ///
    /// 握手全部靠房主（MasterClient）的 Player.CustomProperties：
    ///   mg.host   = "1.2.0"；mg.choice = "&lt;mode&gt;:&lt;32hex epoch&gt;"（Suite 一次只激活一个模式：koth / tag）
    ///   koth.host = "1.2.0"；tt.host = "1.2.0"（以及 version / ready / map 等字段）
    ///
    /// 当前 DLL 是 CLIENT-SHARE 版（房主引擎不在程序集里）：
    ///   - KOTH：按客户端校验反推，广播 188 SessionPacket（首次 phase=Prepare、restartOf=""、仅在机场被客户端接受）。
    ///   - Tag：按客户端校验反推，广播 179 state（最小合法 RoundState：armed=false、phase=Lobby，仅完成握手）。
    ///   - 进站请求（190 PushIntent / 192 ChestIntent / 179 sync 等）只做授权过滤 + 帧/JSON 结构校验；房主玩法逻辑 TODO。
    ///
    /// 房主本机也装了模组时，InstallBlocks 会拦掉它自己的握手/会话处理入口，由本适配器接管。
    /// </summary>
    internal static class Adapter_ToozysMinigames
    {
        internal const string Guid = "toozy.peak.koth";
        private const string TagGuid = "toozy.peaktag";
        private const string SuiteGuid = "toozy.peak.minigames";

        private const string Version = "1.2.0";

        /// <summary>
        /// Suite 同时只能激活一个模式（mg.choice 只有一个）。默认伪装 KOTH；要切 Tag 改成 "tag"。
        /// 如果房主本地已有合法的 mg.choice，则会沿用其 mode/epoch。
        /// </summary>
        private const string DefaultMode = "koth";

        private const byte KothSessionEvent = 188;
        private const byte KothPushIntentEvent = 190;
        private const byte KothChestIntentEvent = 192;
        private const byte TagEvent = 179;

        private const string MgHost = "mg.host";
        private const string MgChoice = "mg.choice";
        private const string MgVersion = "mg.version";
        private const string MgAck = "mg.ack";
        private const string MgIdle = "mg.idle";
        private const string MgAirport = "mg.airport";
        private const string KothHost = "koth.host";
        private const string KothVersion = "koth.version";
        private const string KothMap = "koth.map";
        private const string KothReady = "koth.ready";
        private const string TtHost = "tt.host";
        private const string TtVersion = "tt.version";
        private const string TtReady = "tt.ready";

        private const string TagMagicPrefix = "Toozy.PeakTag/2/";
        private const string KothMagicPrefix = "Toozy.KOTH/1/";
        private const string KothPushMagicPrefix = "Toozy.KOTH.Push/1/";
        private const string KothChestMagicPrefix = "Toozy.KOTH.Chest/1/";

        /// <summary>Balance.itemPool 默认值（客户端 Balance 字段默认，长度 &lt; 2048）。</summary>
        private const string DefaultItemPool =
            "2,4,7,12,17,20,24,27,29,31,33,35,36,37,38,39,40,43,45,46,48,58,60,63,64,66,68,70,71,73,75,79,81,83,84,88,89,90,91,92,93,94,97,98,99,100,101,102,103,104,108,111,114,115,117,152,153,154,157,161,164,165,170,172,174,175,176,177,179,180,181,182,184,185,192";

        private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;
        private static readonly string[] AllGuids = { Guid, TagGuid, SuiteGuid };

        private static string _mode = DefaultMode;
        private static string _epoch = "";
        private static string _token = "";
        private static string _sessionSig = "";
        private static int[] _actors = Array.Empty<int>();
        private static string _mapHash = "";
        private static bool _bundleHashChecked;
        private static string _bundleHash = "";
        private static string _tagRoundId = "";
        private static int _tagRevision;
        private static Photon.Realtime.Room? _room;
        private static int _localActor;
        private static float _nextTickAt;
        private static float _nextKothBroadcastAt;
        private static float _nextTagBroadcastAt;
        private static bool _warnedNoMapLogged;

        // ------------------------------------------------------------ 统一接口

        internal static void Tick()
        {
            try
            {
                if (!Plugin.Enabled.Value) return;
                if (PhotonNetwork.OfflineMode) return;
                if (!HostState.IsRealMaster || !PhotonNetwork.InRoom) return;

                Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
                Photon.Realtime.Room? room = PhotonNetwork.CurrentRoom;
                if (local == null || room == null) return;

                if (!ReferenceEquals(_room, room) || _localActor != local.ActorNumber)
                {
                    _room = room;
                    _localActor = local.ActorNumber;
                    _mode = "";
                    _epoch = "";
                    _mapHash = "";
                    _bundleHashChecked = false;
                    _bundleHash = "";
                    _tagRevision = 0;
                    _nextTickAt = 0f;
                    ResetSessionState();
                }

                EnsureSelection(local);
                if (_epoch.Length != 32 || _mode.Length == 0) return;

                float now = Time.unscaledTime;
                if (now >= _nextTickAt)
                {
                    _nextTickAt = now + 0.25f;
                    UpdateMapHash();
                    EnsureAttributes(local);
                }

                if (_mode == "koth") BroadcastKothIfDue(now);
                else if (_mode == "tag") BroadcastTagIfDue(now);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] Adapter_ToozysMinigames.Tick: " + ex);
            }
        }

        internal static void OnEvent(EventData e)
        {
            try
            {
                if (e == null) return;
                if (!Plugin.Enabled.Value) return;
                if (PhotonNetwork.OfflineMode) return;
                if (!HostState.IsRealMaster || !PhotonNetwork.InRoom) return;
                if (_epoch.Length != 32) return;

                switch (e.Code)
                {
                    case KothPushIntentEvent: OnKothPushIntent(e); break;
                    case KothChestIntentEvent: OnKothChestIntent(e); break;
                    case TagEvent: OnTagEvent(e); break;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] Adapter_ToozysMinigames.OnEvent: " + ex);
            }
        }

        // ------------------------------------------------------------ 属性握手

        private static void EnsureSelection(Photon.Realtime.Player local)
        {
            string existing = GetStringProp(local, MgChoice);
            string oldMode = _mode;
            string oldEpoch = _epoch;

            bool existingValid = TryParseChoice(existing, out string exMode, out string exEpoch)
                                 && (exMode == "koth" || exMode == "tag");

            if (_epoch.Length == 32)
            {
                // 已经选过：若房主属性被改成另一个合法选择，则沿用；否则保留我们的值并在 EnsureAttributes 里写回。
                if (existingValid && (exMode != _mode || exEpoch != _epoch))
                {
                    _mode = exMode;
                    _epoch = exEpoch;
                }
            }
            else
            {
                if (existingValid)
                {
                    _mode = exMode;
                    _epoch = exEpoch;
                }
                else
                {
                    _mode = DefaultMode;
                    _epoch = NewHex32();
                }
            }

            if (_mode != "koth" && _mode != "tag")
            {
                _mode = DefaultMode;
                _epoch = NewHex32();
            }

            if (oldMode != _mode || oldEpoch != _epoch)
                ResetSessionState();
        }

        private static void ResetSessionState()
        {
            _token = NewHex32();
            _sessionSig = "";
            _actors = Array.Empty<int>();
            _tagRoundId = NewHex32();
            _nextKothBroadcastAt = 0f;
            _nextTagBroadcastAt = 0f;
            _nextTickAt = 0f;
            _warnedNoMapLogged = false;
        }

        private static void EnsureAttributes(Photon.Realtime.Player local)
        {
            Hashtable? props = local.CustomProperties;
            var set = new Hashtable();

            string choice = _mode + ":" + _epoch;

            if (!StringPropEquals(props, MgHost, Version)) set[MgHost] = Version;
            if (!StringPropEquals(props, MgChoice, choice)) set[MgChoice] = choice;
            if (!StringPropEquals(props, KothHost, Version)) set[KothHost] = Version;
            if (!StringPropEquals(props, TtHost, Version)) set[TtHost] = Version;
            if (!StringPropEquals(props, MgVersion, Version)) set[MgVersion] = Version;
            if (!StringPropEquals(props, KothVersion, Version)) set[KothVersion] = Version;
            if (!StringPropEquals(props, TtVersion, Version)) set[TtVersion] = Version;

            // 房主自身的确认字段：只有不一致时写
            if (!StringPropEquals(props, MgAck, choice)) set[MgAck] = choice;
            if (!BoolPropEquals(props, MgIdle, true)) set[MgIdle] = true;

            bool airport = true;
            Character? localChar = Character.localCharacter;
            if (localChar != null) airport = localChar.inAirport;
            if (!BoolPropEquals(props, MgAirport, airport)) set[MgAirport] = airport;

            // ready 是客户端写的字段，房主侧只在缺失时补空串，不覆盖客户端已有值
            if (!HasProp(props, KothReady)) set[KothReady] = "";
            if (!HasProp(props, TtReady)) set[TtReady] = "";

            // mapHash 由客户端 koth.map 反推；拿不到合法 64 hex 时不要乱写
            if (_mapHash.Length == 64 && !StringPropEquals(props, KothMap, _mapHash))
                set[KothMap] = _mapHash;

            if (set.Count == 0) return;

            try
            {
                local.SetCustomProperties(set);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] Toozys SetCustomProperties 失败: " + ex.Message);
            }
        }

        private static void UpdateMapHash()
        {
            // 优先取房间里「其它玩家」的 koth.map（客户端本地算的 SHA256(koth_level.bundle)）；
            // 房主自己的 koth.map 是本适配器写入的缓存，只在没有其它玩家哈希时兜底，避免旧缓存压过新客户端。
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var order = new List<string>();
            string localHash = "";

            Photon.Realtime.Player[]? players = PhotonNetwork.PlayerList;
            if (players != null)
            {
                for (int i = 0; i < players.Length; i++)
                {
                    Photon.Realtime.Player p = players[i];
                    if (p == null) continue;
                    string ph = GetStringProp(p, KothMap);
                    if (!IsHex(ph, 64)) continue;
                    string key = ph.ToLowerInvariant();
                    if (p.ActorNumber == _localActor)
                    {
                        localHash = key;
                        continue;
                    }
                    if (!counts.ContainsKey(key))
                    {
                        counts[key] = 0;
                        order.Add(key);
                    }
                    counts[key] = counts[key] + 1;
                }
            }

            string best = "";
            int bestCount = 0;
            for (int i = 0; i < order.Count; i++)
            {
                string key = order[i];
                int c = counts[key];
                if (c > bestCount)
                {
                    best = key;
                    bestCount = c;
                }
            }

            if (best.Length != 64 && localHash.Length == 64) best = localHash;

            if (best.Length != 64)
            {
                if (!_bundleHashChecked)
                {
                    _bundleHashChecked = true;
                    _bundleHash = TryHashLocalBundle();
                }
                if (_bundleHash.Length == 64) best = _bundleHash;
            }

            if (best.Length == 64)
            {
                _mapHash = best;
                _warnedNoMapLogged = false;
            }
        }

        private static string TryHashLocalBundle()
        {
            try
            {
                for (int i = 0; i < AllGuids.Length; i++)
                {
                    if (!Chainloader.PluginInfos.TryGetValue(AllGuids[i], out var info) || info == null) continue;
                    if (info.Instance == null) continue;
                    string? location = info.Instance.Info?.Location;
                    if (string.IsNullOrEmpty(location)) continue;
                    string? dir = System.IO.Path.GetDirectoryName(location);
                    if (string.IsNullOrEmpty(dir)) continue;
                    string path = System.IO.Path.Combine(dir, "koth_level.bundle");
                    if (!System.IO.File.Exists(path)) continue;

                    using (var sha = System.Security.Cryptography.SHA256.Create())
                    using (var fs = System.IO.File.OpenRead(path))
                    {
                        byte[] hash = sha.ComputeHash(fs);
                        var sb = new System.Text.StringBuilder(64);
                        for (int j = 0; j < hash.Length; j++)
                            sb.Append(hash[j].ToString("x2", Inv));
                        return sb.ToString();
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] Toozys bundle 哈希失败: " + ex.Message);
            }
            return "";
        }

        // ------------------------------------------------------------ KOTH 188 SessionPacket

        private static void BroadcastKothIfDue(float now)
        {
            if (_mapHash.Length != 64)
            {
                if (!_warnedNoMapLogged)
                {
                    _warnedNoMapLogged = true;
                    Plugin.Log.LogDebug("[hostpermission] Toozys KOTH 等待客户端 koth.map（64 hex）；暂不广播 188。");
                }
                return;
            }

            List<Photon.Realtime.Player> list = GetSortedPlayers();
            if (list.Count < 1 || list.Count > 20) return;

            var sig = new System.Text.StringBuilder();
            int[] actors = new int[list.Count];
            bool hasHost = false;
            for (int i = 0; i < list.Count; i++)
            {
                int a = list[i].ActorNumber;
                actors[i] = a;
                if (a == _localActor) hasHost = true;
                sig.Append(a.ToString(Inv)).Append(',');
            }
            if (!hasHost) return;

            if (sig.ToString() != _sessionSig)
            {
                // 大厅成员变化：按客户端协议只能开新会话（旧包是 Prepare 时客户端不会 CanRestart，见规格书 §2.3）
                _sessionSig = sig.ToString();
                _token = NewHex32();
                _nextKothBroadcastAt = 0f;
            }
            _actors = actors;

            if (now < _nextKothBroadcastAt) return;
            _nextKothBroadcastAt = now + 2.5f;

            string json = BuildSessionJson(actors);
            try
            {
                PhotonNetwork.RaiseEvent(
                    KothSessionEvent,
                    new object[2] { KothMagicPrefix + _epoch, json },
                    new RaiseEventOptions { Receivers = ReceiverGroup.All },
                    SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] Toozys 188 发送失败: " + ex.Message);
            }
        }

        private static string BuildSessionJson(int[] actors)
        {
            var sb = new System.Text.StringBuilder(512);
            sb.Append("{\"token\":\"").Append(EscapeJson(_token))
              .Append("\",\"restartOf\":\"\",\"round\":1,\"version\":\"").Append(Version)
              .Append("\",\"mapHash\":\"").Append(EscapeJson(_mapHash))
              .Append("\",\"host\":").Append(_localActor.ToString(Inv))
              .Append(",\"actors\":[");

            for (int i = 0; i < actors.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(actors[i].ToString(Inv));
            }

            // actors.Length <= 4 时 spawns 可以空；超过 4 个必须给至少 actors.Length 个合法点。
            // TODO: 超过 4 人时这里只生成满足校验的占位点（x 间隔 2m，y=0），真实地图出生点待 host 引擎/实测确认。
            sb.Append("],\"phase\":0,\"roomWasOpen\":true,\"notice\":\"\",\"spawns\":[");
            if (actors.Length > 4)
            {
                for (int i = 0; i < actors.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    float x = i * 2f;
                    sb.Append("{\"x\":").Append(x.ToString("R", Inv))
                      .Append(",\"y\":0,\"z\":0,\"yaw\":0}");
                }
            }
            sb.Append("],\"mode\":0,\"teams\":[]}");
            return sb.ToString();
        }

        private static void OnKothPushIntent(EventData e)
        {
            if (_mode != "koth") return;
            if (e.CustomData is not object[] a || a.Length != 2) return;
            if (a[0] is not string magic || magic != KothPushMagicPrefix + _epoch) return;
            if (a[1] is not string json || json.Length > 2048) return;
            if (!AdapterUtil.Allowed(e.Sender, Perm.Status)) return;

            if (!TryParseJsonObject(json, out Dictionary<string, object?> obj)) return;
            if (!GetStr(obj, "token", out string token) || _token.Length != 32 || token != _token) return;
            if (!GetLong(obj, "round", out long round) || round <= 0 || round > int.MaxValue) return;
            if (!GetLong(obj, "sequence", out long sequence) || sequence <= 0) return;
            if (!GetLong(obj, "chargeId", out long chargeId) || chargeId <= 0 || chargeId > sequence) return;
            if (!GetLong(obj, "kind", out long kind) || kind < 0 || kind > 3) return;
            if (kind == 0 && chargeId != sequence) return; // Begin 必须新开 chargeId
            if (Array.IndexOf(_actors, e.Sender) < 0) return;

            // TODO: 房主侧命中判定并广播 191 PushResult（CLIENT-SHARE 无 host 引擎；规则按 PushRules 反推：
            //       Range=3、MinForwardDot=0.7071、FullCharge=2s、Shove=0.5s、Speed=2*Distance/0.5）。
            Plugin.Log.LogDebug($"[hostpermission] Toozys KOTH PushIntent 校验通过 sender={e.Sender} round={round} seq={sequence} charge={chargeId} kind={kind}");
        }

        private static void OnKothChestIntent(EventData e)
        {
            if (_mode != "koth") return;
            if (e.CustomData is not object[] a || a.Length != 2) return;
            if (a[0] is not string magic || magic != KothChestMagicPrefix + _epoch) return;
            if (a[1] is not string json || json.Length > 16384) return;
            if (!AdapterUtil.Allowed(e.Sender, Perm.ItemSpawn)) return;

            if (!TryParseJsonObject(json, out Dictionary<string, object?> obj)) return;
            if (!GetStr(obj, "token", out string token) || _token.Length != 32 || token != _token) return;
            if (!GetLong(obj, "sequence", out long sequence) || sequence <= 0) return;
            // TODO: 真实宝箱数量来自 host 侧 ArenaChest 列表（客户端校验 chest < count，count <= 64）；这里先按 0..63 结构校验。
            if (!GetLong(obj, "chest", out long chest) || chest < 0 || chest >= 64) return;
            if (!GetLong(obj, "kind", out long kind) || kind < 0 || kind > 2) return;
            if (Array.IndexOf(_actors, e.Sender) < 0) return;

            // TODO: 推进宝箱状态机（open/ready/remaining）并广播 193 ChestSnapshot（rows.Length == 实际箱子数，sequence 递增）。
            Plugin.Log.LogDebug($"[hostpermission] Toozys KOTH ChestIntent 校验通过 sender={e.Sender} chest={chest} seq={sequence} kind={kind}");
        }

        // ------------------------------------------------------------ Tag 179

        private static void OnTagEvent(EventData e)
        {
            if (_mode != "tag") return;
            if (e.CustomData is not object[] a || a.Length != 3) return;
            if (a[0] is not string magic || magic != TagMagicPrefix + _epoch) return;
            if (a[1] is not string kind || kind.Length > 32) return;
            if (a[2] is not string data || data.Length > 100000) return;
            if (!AdapterUtil.Allowed(e.Sender, Perm.Status)) return;

            switch (kind)
            {
                case "sync":
                    if (data.Length != 0) return;
                    if (_tagRoundId.Length == 32) SendTagState();
                    break;

                case "runner-action":
                {
                    if (!TryParseJsonObject(data, out Dictionary<string, object?> obj)) return;
                    if (!GetStr(obj, "roundId", out string rid) || _tagRoundId.Length != 32 || rid != _tagRoundId) return;
                    if (!GetLong(obj, "action", out long action) || action < 0 || action > 3) return;
                    // TODO: 房主端 RunnerAction（Stasis/Blind/Sprint/Dismantle）冷却校验、生效并递增 revision 广播 state。
                    Plugin.Log.LogDebug($"[hostpermission] Toozys Tag runner-action 校验通过 sender={e.Sender} action={action}");
                    break;
                }

                case "dismantle-hold":
                {
                    if (!TryParseJsonObject(data, out Dictionary<string, object?> obj)) return;
                    if (!GetStr(obj, "roundId", out string rid) || _tagRoundId.Length != 32 || rid != _tagRoundId) return;
                    if (!GetLong(obj, "view", out long view) || view <= 0 || view > int.MaxValue) return;
                    if (!GetBool(obj, "holding", out bool holding)) return;
                    // TODO: 累积 holding 1.0s 后广播 179 dismantle-approved（RemovalApproval { roundId, views[1..16] }）。
                    Plugin.Log.LogDebug($"[hostpermission] Toozys Tag dismantle-hold 校验通过 sender={e.Sender} view={view} holding={holding}");
                    break;
                }

                case "campfire":
                {
                    if (data.Length == 0 || data.Length > 10) return;
                    if (!int.TryParse(data, System.Globalization.NumberStyles.None, Inv, out int viewId) || viewId <= 0) return;
                    // TODO: PhotonView.Find(viewId) 校验后点燃篝火并广播 state。
                    Plugin.Log.LogDebug($"[hostpermission] Toozys Tag campfire 校验通过 sender={e.Sender} view={viewId}");
                    break;
                }

                case "ghost-respawn":
                {
                    if (!TryParseJsonObject(data, out Dictionary<string, object?> obj)) return;
                    if (!GetStr(obj, "roundId", out string rid) || _tagRoundId.Length != 32 || rid != _tagRoundId) return;
                    if (!GetLong(obj, "target", out long target) || target <= 0 || target > int.MaxValue) return;
                    // TODO: 校验 target 后重生并递增 revision 广播 state。
                    Plugin.Log.LogDebug($"[hostpermission] Toozys Tag ghost-respawn 校验通过 sender={e.Sender} target={target}");
                    break;
                }
            }
        }

        private static void BroadcastTagIfDue(float now)
        {
            if (now < _nextTagBroadcastAt) return;
            _nextTagBroadcastAt = now + 3f;
            SendTagState();
        }

        private static void SendTagState()
        {
            try
            {
                if (_tagRoundId.Length != 32) _tagRoundId = NewHex32();
                _tagRevision = unchecked(_tagRevision + 1);
                if (_tagRevision <= 0) _tagRevision = 1;

                string json = BuildRoundStateJson(_tagRevision);
                PhotonNetwork.RaiseEvent(
                    TagEvent,
                    new object[3] { TagMagicPrefix + _epoch, "state", json },
                    new RaiseEventOptions { Receivers = ReceiverGroup.All },
                    SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] Toozys 179 state 发送失败: " + ex.Message);
            }
        }

        /// <summary>
        /// 最小合法 RoundState（WireJson 要求 public 字段全部存在、不能多不能少）：
        /// armed=false、phase=Lobby、members=当前玩家（全部 Runner）、全部时间字段为 0。
        /// TODO: 真正的 Tag 房主引擎（armed、队伍分配、冷却、warp/conversion 等）待实现。
        /// </summary>
        private static string BuildRoundStateJson(int revision)
        {
            var sb = new System.Text.StringBuilder(4096);
            sb.Append("{\"schema\":1,\"revision\":").Append(revision.ToString(Inv))
              .Append(",\"armed\":false,\"soloTest\":false,\"roundId\":\"").Append(EscapeJson(_tagRoundId))
              .Append("\",\"phase\":0")
              .Append(",\"balance\":{\"startingItems\":2,\"itemInterval\":45,\"runnerItemInterval\":25,\"safeZoneRadius\":30,\"initialHeadStart\":20,\"campfireHeadStart\":20,\"speedBonus\":15,\"staminaBonus\":15,\"tagDistance\":2,\"conversionDelay\":3,\"respawnDelay\":5,\"headStartBlur\":0.85,\"itemPool\":\"").Append(DefaultItemPool).Append("\"}")
              .Append(",\"abilities\":{\"stasisDuration\":2.5,\"stasisCooldown\":45,\"stasisRange\":10,\"stasisImmunity\":8,\"blindDuration\":4,\"blindCooldown\":40,\"blindRange\":10,\"blindIntensity\":100,\"blindFadeDuration\":1,\"sprintDuration\":4,\"sprintCooldown\":45,\"sprintBonus\":25,\"dismantleRange\":4,\"dismantleCooldown\":3}")
              .Append(",\"level\":{\"mode\":0,\"scene\":\"\",\"startStage\":0,\"middleBiome\":1,\"highBiome\":2,\"lastBiome\":3}")
              .Append(",\"startPlacementRequested\":false,\"startSpreadRequested\":false")
              .Append(",\"runnerZone\":{\"placed\":false,\"x\":0,\"y\":0,\"z\":0},\"seekerZone\":{\"placed\":false,\"x\":0,\"y\":0,\"z\":0}")
              .Append(",\"startingSeekers\":1,\"members\":[");

            List<Photon.Realtime.Player> list = GetSortedPlayers();
            int limit = list.Count <= 128 ? list.Count : 128;
            for (int i = 0; i < limit; i++)
            {
                if (i > 0) sb.Append(',');
                AppendMember(sb, list[i]);
            }

            sb.Append("],\"usedCampfires\":[],\"startedAt\":0,\"nextGiftAt\":0,\"nextRunnerGiftAt\":0,\"safeZones\":[],")
              .Append("\"giftsResumeAt\":0,\"tagsBlockedUntil\":0,\"hasCheckpoint\":false,\"checkpointX\":0,\"checkpointY\":0,\"checkpointZ\":0,\"notice\":\"\"}");
            return sb.ToString();
        }

        private static void AppendMember(System.Text.StringBuilder sb, Photon.Realtime.Player p)
        {
            string identity = p.UserId ?? "";
            string name = p.NickName ?? "";
            if (identity.Length > 512) identity = identity.Substring(0, 512);
            if (name.Length > 512) name = name.Substring(0, 512);

            sb.Append("{\"actor\":").Append(p.ActorNumber.ToString(Inv))
              .Append(",\"identity\":\"").Append(EscapeJson(identity))
              .Append("\",\"name\":\"").Append(EscapeJson(name))
              .Append("\",\"team\":0,\"preference\":0,\"manualTeam\":false,\"connected\":true")
              .Append(",\"frozenUntil\":0,\"pendingItems\":0,\"respawnAt\":0,\"stasisUntil\":0,\"stasisImmuneUntil\":0")
              .Append(",\"blindUntil\":0,\"sprintUntil\":0,\"stasisReady\":0,\"blindReady\":0,\"sprintReady\":0,\"dismantleReady\":0}");
        }

        // ------------------------------------------------------------ 房主本地已装模组时的拦截

        internal static void InstallBlocks(Harmony harmony)
        {
            try
            {
                if (AdapterUtil.Installed(Guid))
                {
                    string koth = "Toozy.PeakKoth.Plugin";
                    AdapterUtil.Block(harmony, koth, "OnSessionEvent", new[] { typeof(EventData) });
                    AdapterUtil.Block(harmony, koth, "ReceiveReplayTelemetry", new[] { typeof(EventData) });
                    AdapterUtil.Block(harmony, koth, "NetworkTick", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, koth, "Update", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, koth, "Awake", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, koth, "OnDestroy", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, koth, "RegisterSuite", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, koth, "AcceptSession", null);
                    AdapterUtil.Block(harmony, koth, "SendPushIntent", null);
                    AdapterUtil.Block(harmony, koth, "SendChestIntent", null);
                    AdapterUtil.Block(harmony, koth, "ReceivePushEvent", new[] { typeof(EventData) });
                    AdapterUtil.Block(harmony, koth, "ReceiveChestEvent", new[] { typeof(EventData) });
                    AdapterUtil.Block(harmony, koth, "ReceiveHillScores", new[] { typeof(EventData) });
                    AdapterUtil.Block(harmony, koth, "get_HostAvailable", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, koth, "get_SuiteEnabled", Type.EmptyTypes);

                    string chest = "Toozy.PeakKoth.ArenaChest";
                    AdapterUtil.Block(harmony, chest, "Interact", new[] { typeof(Character) });
                    AdapterUtil.Block(harmony, chest, "Interact_CastFinished", new[] { typeof(Character) });
                    AdapterUtil.Block(harmony, chest, "CancelCast", new[] { typeof(Character) });
                    AdapterUtil.Block(harmony, chest, "Apply", null);

                    Plugin.Log.LogInfo("[hostpermission] Toozys KOTH 已安装 → 拦截它的握手/会话处理。");
                }

                if (AdapterUtil.Installed(TagGuid))
                {
                    string tag = "Toozy.PeakTag.Plugin";
                    AdapterUtil.Block(harmony, tag, "OnNetworkEvent", new[] { typeof(EventData) });
                    AdapterUtil.Block(harmony, tag, "Send", new[] { typeof(string), typeof(string), typeof(bool) });
                    AdapterUtil.Block(harmony, tag, "Tick", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, tag, "Update", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, tag, "UpdateCore", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, tag, "Awake", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, tag, "OnDestroy", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, tag, "RunStarted", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, tag, "Abort", new[] { typeof(string) });
                    AdapterUtil.Block(harmony, tag, "ApplyWarp", null);
                    AdapterUtil.Block(harmony, tag, "ApplyRemoval", null);
                    AdapterUtil.Block(harmony, tag, "ReceiveConversion", null);
                    AdapterUtil.Block(harmony, tag, "get_HostAvailable", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, tag, "get_Mode", Type.EmptyTypes);

                    Plugin.Log.LogInfo("[hostpermission] Toozys PeakTag 已安装 → 拦截它的握手/广播。");
                }

                if (AdapterUtil.Installed(SuiteGuid))
                {
                    string suite = "Toozy.PeakMinigames.Suite";
                    AdapterUtil.Block(harmony, suite, "TickSelection", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, suite, "ApplySelection", new[] { typeof(string), typeof(string) });
                    AdapterUtil.Block(harmony, suite, "Update", Type.EmptyTypes);
                    AdapterUtil.Block(harmony, suite, "Awake", Type.EmptyTypes);

                    Plugin.Log.LogInfo("[hostpermission] Toozys Suite 已安装 → 拦截它的模式选择。");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] 安装 Toozys 拦截失败: " + ex);
            }
        }

        // ------------------------------------------------------------ 房主权限闸门（原模组已安装时）

        /// <summary>
        /// Harmony 前缀（Toozy.PeakKoth.Plugin.OnSessionEvent / Toozy.PeakTag.Plugin.OnNetworkEvent 共用）：
        /// 只拦「需要房主权限」的客户端上行请求 —— KOTH 190 PushIntent / 192 ChestIntent，
        /// Tag 179 的 sync / runner-action / dismantle-hold / campfire / ghost-respawn。
        /// 其它事件（握手广播、房主→客户端快照等）或 payload 结构不符时返回 true 放行给原模组。
        /// 参数名 ev 与原方法一致；返回 true = 放行，false = 跳过原处理。
        /// </summary>
        private static bool GatePrefix(EventData ev)
        {
            try
            {
                if (ev == null) return true;

                if (ev.Code == KothPushIntentEvent)
                {
                    if (ev.CustomData is not object[] a || a.Length != 2) return true;
                    if (a[0] is not string magic || !magic.StartsWith(KothPushMagicPrefix, StringComparison.Ordinal)) return true;
            return AdapterUtil.Allowed(ev.Sender, Perm.Status);
                }

                if (ev.Code == KothChestIntentEvent)
                {
                    if (ev.CustomData is not object[] a || a.Length != 2) return true;
                    if (a[0] is not string magic || !magic.StartsWith(KothChestMagicPrefix, StringComparison.Ordinal)) return true;
            return AdapterUtil.Allowed(ev.Sender, Perm.ItemSpawn);
                }

                if (ev.Code == TagEvent)
                {
                    if (ev.CustomData is not object[] a || a.Length != 3) return true;
                    if (a[0] is not string magic || !magic.StartsWith(TagMagicPrefix, StringComparison.Ordinal)) return true;
                    if (a[1] is not string kind || a[2] is not string) return true;
                    switch (kind)
                    {
                        case "sync":
                        case "runner-action":
                        case "dismantle-hold":
                        case "campfire":
                        case "ghost-respawn":
            return AdapterUtil.Allowed(ev.Sender, Perm.Status);
                        default:
                            return true;
                    }
                }

                return true;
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

                var prefix = typeof(Adapter_ToozysMinigames).GetMethod(
                    nameof(GatePrefix),
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                if (prefix == null) return;

                // KOTH：OnSessionEvent(EventData ev) —— 190/192 是客户端→房主请求，188/189/191/193/177 放行。
                AdapterUtil.PatchPrefix(harmony, "Toozy.PeakKoth.Plugin", "OnSessionEvent",
                    new[] { typeof(EventData) }, prefix);

                // Tag：OnNetworkEvent(EventData ev) —— 只拦 179 里客户端→房主的 5 种 kind，host→client 广播放行。
                if (AdapterUtil.Installed(TagGuid))
                {
                    AdapterUtil.PatchPrefix(harmony, "Toozy.PeakTag.Plugin", "OnNetworkEvent",
                        new[] { typeof(EventData) }, prefix);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] 安装 Toozys gate 失败: " + ex);
            }
        }

        // ------------------------------------------------------------ 通用 helper

        private static List<Photon.Realtime.Player> GetSortedPlayers()
        {
            var list = new List<Photon.Realtime.Player>();
            Photon.Realtime.Player[]? players = PhotonNetwork.PlayerList;
            if (players != null)
            {
                for (int i = 0; i < players.Length; i++)
                {
                    Photon.Realtime.Player p = players[i];
                    if (p != null && p.ActorNumber > 0) list.Add(p);
                }
            }
            list.Sort((a, b) => a.ActorNumber.CompareTo(b.ActorNumber));
            return list;
        }

        private static string NewHex32()
        {
            return System.Guid.NewGuid().ToString("N");
        }

        private static bool TryParseChoice(string choice, out string mode, out string epoch)
        {
            mode = "";
            epoch = "";
            if (string.IsNullOrEmpty(choice)) return false;
            string[] parts = choice.Split(':');
            if (parts.Length != 2) return false;
            string m = parts[0];
            string e = parts[1];
            if (m != "none" && m != "tag" && m != "koth") return false;
            if (!IsHex(e, 32)) return false;
            mode = m;
            epoch = e;
            return true;
        }

        private static bool IsHex(string? s, int len)
        {
            if (s == null || s.Length != len) return false;
            for (int i = 0; i < s.Length; i++)
                if (!System.Uri.IsHexDigit(s[i])) return false;
            return true;
        }

        private static string GetStringProp(Photon.Realtime.Player p, string key)
        {
            try
            {
                Hashtable? props = p.CustomProperties;
                if (props == null || !props.ContainsKey(key)) return "";
                object? v = props[key];
                return v as string ?? "";
            }
            catch
            {
                return "";
            }
        }

        private static bool StringPropEquals(Hashtable? props, string key, string expected)
        {
            if (props == null || !props.ContainsKey(key)) return false;
            object? v = props[key];
            return v is string s && s == expected;
        }

        private static bool BoolPropEquals(Hashtable? props, string key, bool expected)
        {
            if (props == null || !props.ContainsKey(key)) return false;
            object? v = props[key];
            return v is bool b && b == expected;
        }

        private static bool HasProp(Hashtable? props, string key)
        {
            return props != null && props.ContainsKey(key);
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new System.Text.StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", Inv));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------ 最小 JSON 解析（不用 Newtonsoft；仅请求体字段校验）

        private static bool TryParseJsonObject(string text, out Dictionary<string, object?> result)
        {
            result = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (text == null || text.Length == 0 || text.Length > 100000) return false;
            try
            {
                int pos = 0;
                SkipWs(text, ref pos);
                if (pos >= text.Length || text[pos] != '{') return false;
                if (!TryParseJsonObjectBody(text, ref pos, 1, out Dictionary<string, object?> dict)) return false;
                SkipWs(text, ref pos);
                if (pos != text.Length) return false;
                result = dict;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryParseJsonValue(string s, ref int pos, int depth, out object? value)
        {
            value = null;
            if (depth > 8 || pos >= s.Length) return false;
            char c = s[pos];
            if (c == '{')
            {
                if (!TryParseJsonObjectBody(s, ref pos, depth + 1, out Dictionary<string, object?> d)) return false;
                value = d;
                return true;
            }
            if (c == '[')
            {
                if (!TryParseJsonArrayBody(s, ref pos, depth + 1, out List<object?> list)) return false;
                value = list;
                return true;
            }
            if (c == '"')
            {
                if (!TryParseJsonString(s, ref pos, out string str)) return false;
                value = str;
                return true;
            }
            if (MatchWord(s, ref pos, "true")) { value = true; return true; }
            if (MatchWord(s, ref pos, "false")) { value = false; return true; }
            if (MatchWord(s, ref pos, "null")) { value = null; return true; }
            return TryParseJsonNumber(s, ref pos, out value);
        }

        private static bool TryParseJsonObjectBody(string s, ref int pos, int depth, out Dictionary<string, object?> dict)
        {
            dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            pos++; // '{'
            SkipWs(s, ref pos);
            if (pos < s.Length && s[pos] == '}')
            {
                pos++;
                return true;
            }

            while (pos < s.Length)
            {
                SkipWs(s, ref pos);
                if (!TryParseJsonString(s, ref pos, out string key)) return false;
                SkipWs(s, ref pos);
                if (pos >= s.Length || s[pos] != ':') return false;
                pos++;
                SkipWs(s, ref pos);
                if (!TryParseJsonValue(s, ref pos, depth, out object? v)) return false;
                dict[key] = v;
                SkipWs(s, ref pos);
                if (pos >= s.Length) return false;
                if (s[pos] == ',')
                {
                    pos++;
                    continue;
                }
                if (s[pos] == '}')
                {
                    pos++;
                    return true;
                }
                return false;
            }
            return false;
        }

        private static bool TryParseJsonArrayBody(string s, ref int pos, int depth, out List<object?> list)
        {
            list = new List<object?>();
            pos++; // '['
            SkipWs(s, ref pos);
            if (pos < s.Length && s[pos] == ']')
            {
                pos++;
                return true;
            }

            while (pos < s.Length)
            {
                SkipWs(s, ref pos);
                if (!TryParseJsonValue(s, ref pos, depth, out object? v)) return false;
                list.Add(v);
                SkipWs(s, ref pos);
                if (pos >= s.Length) return false;
                if (s[pos] == ',')
                {
                    pos++;
                    continue;
                }
                if (s[pos] == ']')
                {
                    pos++;
                    return true;
                }
                return false;
            }
            return false;
        }

        private static bool TryParseJsonString(string s, ref int pos, out string value)
        {
            value = "";
            if (pos >= s.Length || s[pos] != '"') return false;
            pos++;
            var sb = new System.Text.StringBuilder();
            while (pos < s.Length)
            {
                char c = s[pos++];
                if (c == '"')
                {
                    value = sb.ToString();
                    return true;
                }
                if (c == '\\')
                {
                    if (pos >= s.Length) return false;
                    char esc = s[pos++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (pos + 4 > s.Length) return false;
                            int cp = 0;
                            for (int i = 0; i < 4; i++)
                            {
                                int h = HexVal(s[pos + i]);
                                if (h < 0) return false;
                                cp = (cp << 4) | h;
                            }
                            pos += 4;
                            sb.Append((char)cp);
                            break;
                        default:
                            return false;
                    }
                }
                else
                {
                    if (c < 0x20) return false;
                    sb.Append(c);
                }
            }
            return false;
        }

        private static bool TryParseJsonNumber(string s, ref int pos, out object? value)
        {
            value = null;
            int start = pos;
            if (pos < s.Length && s[pos] == '-') pos++;
            int digits = 0;
            while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') { pos++; digits++; }
            if (digits == 0) { pos = start; return false; }
            if (pos < s.Length && s[pos] == '.')
            {
                pos++;
                int frac = 0;
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') { pos++; frac++; }
                if (frac == 0) { pos = start; return false; }
            }
            if (pos < s.Length && (s[pos] == 'e' || s[pos] == 'E'))
            {
                pos++;
                if (pos < s.Length && (s[pos] == '+' || s[pos] == '-')) pos++;
                int exp = 0;
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') { pos++; exp++; }
                if (exp == 0) { pos = start; return false; }
            }

            string num = s.Substring(start, pos - start);
            if (!double.TryParse(num, System.Globalization.NumberStyles.Float, Inv, out double d))
            {
                pos = start;
                return false;
            }
            if (double.IsNaN(d) || double.IsInfinity(d))
            {
                pos = start;
                return false;
            }
            value = d;
            return true;
        }

        private static void SkipWs(string s, ref int pos)
        {
            while (pos < s.Length)
            {
                char c = s[pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') pos++;
                else break;
            }
        }

        private static bool MatchWord(string s, ref int pos, string word)
        {
            if (pos + word.Length > s.Length) return false;
            if (string.CompareOrdinal(s, pos, word, 0, word.Length) != 0) return false;
            pos += word.Length;
            return true;
        }

        private static int HexVal(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private static bool GetStr(Dictionary<string, object?> d, string key, out string value)
        {
            value = "";
            if (!d.TryGetValue(key, out object? o) || o is not string s) return false;
            value = s;
            return true;
        }

        private static bool GetLong(Dictionary<string, object?> d, string key, out long value)
        {
            value = 0;
            if (!d.TryGetValue(key, out object? o) || o is not double x) return false;
            if (double.IsNaN(x) || double.IsInfinity(x)) return false;
            if (!AdapterUtil.Finite((float)x)) return false;
            if (x < -9.0e18 || x > 9.0e18) return false;
            if (Math.Floor(x) != x) return false;
            value = (long)x;
            return true;
        }

        private static bool GetBool(Dictionary<string, object?> d, string key, out bool value)
        {
            value = false;
            if (!d.TryGetValue(key, out object? o) || o is not bool b) return false;
            value = b;
            return true;
        }
    }
}
