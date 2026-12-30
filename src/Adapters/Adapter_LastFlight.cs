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
    /// LastFlight（raydone-LastFlight，GUID "LastFlight"）房主端协议适配器。
    /// 规格书：D:\DSH-Go\peak-market-scan\handshake_specs\LastFlight.md
    ///
    /// LastFlight 没有请求/应答式握手：
    ///   - 玩家属性 CustomProperties["TN_Items"] = (int)5；
    ///   - 房主每 0.35 秒广播 191 Report（9 项数组，Night 权限位）。
    /// 客户端开局 6 秒后检查 Reports 里是否有 MasterClient 的条目，缺了判 "the host has no mod"。
    ///
    /// 已实现的 OnEvent 请求（都会先 AdapterUtil.Allowed(e.Sender) 过滤）：
    ///   - 165 Climb 子命令 1/2（绑绳/解绑）→ 维护 _ties，广播 166 Ties；
    ///   - 167 PlaceAsk（把神器放入圆环）→ 维护 4 字节阶段，广播 168 Artifacts（revision 递增）；
    ///   - 173 MarkAsk（粉笔标记，≤24 个）→ 校验距离/法线/节流，广播 174 Marks。
    /// 其余请求（177/158/160/156/181/189、165-5/6/7/9、179/192 等）见 TODO。
    /// </summary>
    internal static class Adapter_LastFlight
    {
        internal const string Guid = "LastFlight";

        // 握手：玩家属性
        private const string ItemsProperty = "TN_Items";
        private const int ItemsVersion = 5;
        private const float ItemsCheckInterval = 1f;

        // 191 周期信标
        private const byte EvReport = 191;
        private const float ReportInterval = 0.35f;
        private const string ReportBuild = "00000000"; // 8 位十六进制，仅调试面板比较，不参与门禁
        private const string ReportLight = "V3";
        private const string ReportGhost = "ok";
        private const byte ReportNight = (byte)(2 | 8); // Moths(bit1) | Mimic(bit3)，bit2=0 允许保留语音短语

        // 事件码
        private const byte EvClimb = 165;
        private const byte EvTies = 166;
        private const byte EvPlaceAsk = 167;
        private const byte EvArtifacts = 168;
        private const byte EvMarkAsk = 173;
        private const byte EvMarks = 174;

        // 校验/节流常量（照规格书）
        private const int MaxTies = 30;
        private const int MaxMarks = 24;
        private const float TieRange = 6.5f;
        private const float MarkRange = 8f;
        private const float MarkAskInterval = 0.4f;
        private const float TieRebroadcastInterval = 10f;
        private const float ArtifactsRebroadcastInterval = 8f;
        private const float MarksRebroadcastInterval = 10f;

        private static readonly List<int[]> Ties = new List<int[]>();
        private static readonly byte[] ArtifactStages = new byte[4]; // ArtifactStage: None=0, Lying=1, Taken=2, Lost=3, Placed=4
        private static readonly List<ChalkMark> Marks = new List<ChalkMark>();
        private static readonly Dictionary<int, float> LastMarkAsked = new Dictionary<int, float>();

        private static int _tieRevision;
        private static int _artifactRevision;
        private static int _markRevision;
        private static int _markLastId;

        private static Room? _lastRoom;
        private static float _nextItemsCheckAt;
        private static float _nextReportAt;
        private static float _nextTieBroadcastAt;
        private static float _nextArtifactBroadcastAt;
        private static float _nextMarkBroadcastAt;

        private struct ChalkMark
        {
            public int Id;
            public byte Kind;
            public Vector3 At;
            public Vector3 Normal;
            public Vector3 Up;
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
                    case EvClimb:
                        OnClimb(e);
                        break;
                    case EvPlaceAsk:
                        OnPlaceAsk(e);
                        break;
                    case EvMarkAsk:
                        OnMarkAsk(e);
                        break;
                    default:
                        // TODO: 其余「请房主代做」的请求未实现（规格书 §5）：
                        //   177 TalkAsk → 178 Talk（需要 LastFlight 对话目录里的合法 lineId）
                        //   158 KeepAsk → 159 Keeps（维持 KeepStage/Who 状态）
                        //   160 TicketSay → 161 Ticket（EndTicket；取走时还需 InstantiateItemRoom 放奖励）
                        //   156 TaleAsk → 157 Tale（电台状态）
                        //   181 RelicFlash → 命中时 185 Abort（需要 _hunts 状态）
                        //   189 DevRequest → 190 DevState（DevMode/DevHelpers）
                        //   165 子命令 5/6/7/9（摆锤/路牌，需要世界位置拟合与距离校验）
                        //   179 Ghost / 192 Abduct 等房主广播；170 Knock / 172 Whistle 等本地事件
                        // 处理任意请求前都必须先 AdapterUtil.Allowed(e.Sender)，并按规格书校验类型/长度/有限值。
                        break;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] LastFlight.OnEvent: " + ex);
            }
        }

        internal static void Tick()
        {
            try
            {
                if (!Plugin.Enabled.Value || !HostState.IsRealMaster || !PhotonNetwork.InRoom) return;
                if (!EnsureRoom()) return;

                Photon.Realtime.Player? local = PhotonNetwork.LocalPlayer;
                if (local == null || local.ActorNumber <= 0) return;

                float now = Time.unscaledTime;

                if (now >= _nextItemsCheckAt)
                {
                    _nextItemsCheckAt = now + ItemsCheckInterval;
                    EnsureItemsProperty(local);
                }

                if (now >= _nextReportAt)
                {
                    _nextReportAt = now + ReportInterval;
                    SendReport(local.ActorNumber);
                }

                // 与原生一致的周期重播；仅在已产生状态时发，避免空广播刷屏。
                if (now >= _nextTieBroadcastAt)
                {
                    _nextTieBroadcastAt = now + TieRebroadcastInterval;
                    if (Ties.Count > 0) SendTies();
                }
                if (now >= _nextArtifactBroadcastAt)
                {
                    _nextArtifactBroadcastAt = now + ArtifactsRebroadcastInterval;
                    if (_artifactRevision > 0) SendArtifacts();
                }
                if (now >= _nextMarkBroadcastAt)
                {
                    _nextMarkBroadcastAt = now + MarksRebroadcastInterval;
                    if (Marks.Count > 0) SendMarks();
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] LastFlight.Tick: " + ex);
            }
        }

        // ------------------------------------------------------------ 握手属性 / 191 信标

        private static void EnsureItemsProperty(Photon.Realtime.Player local)
        {
            var props = local.CustomProperties;
            if (props != null && props.ContainsKey(ItemsProperty)
                && props[ItemsProperty] is int value && value == ItemsVersion)
                return;

            local.SetCustomProperties(new Hashtable { { ItemsProperty, ItemsVersion } }); // 必须是 boxed Int32
        }

        private static void SendReport(int actor)
        {
            if (actor <= 0) return;

            object[] report =
            {
                actor,        // [0] int actor
                100f,         // [1] float Charge
                0f,           // [2] float Anxiety
                false,        // [3] bool BlindLamp
                true,         // [4] bool LampOn
                ReportBuild,  // [5] string Build
                ReportLight,  // [6] string Light
                ReportGhost,  // [7] string Ghost
                ReportNight   // [8] byte Night
            };

            PhotonNetwork.RaiseEvent(
                EvReport,
                report,
                new RaiseEventOptions { Receivers = ReceiverGroup.Others },
                SendOptions.SendReliable);
        }

        // ------------------------------------------------------------ 165 Climb（1/2：绑绳/解绑）

        private static void OnClimb(EventData e)
        {
            if (e.CustomData is not object[] d || d.Length == 0) return;
            if (d[0] is not byte sub) return;
            if (sub != 1 && sub != 2) return; // 5/6/7/9 TODO；3/4/8/10/11 是全员本地广播，不归房主处理
            if (!AdapterUtil.Allowed(e.Sender, Perm.Status)) return;

            if (sub == 1)
            {
                if (d.Length != 2 || d[1] is not int target) return;
                if (target <= 0 || target == e.Sender) return;
                if (PhotonNetwork.CurrentRoom?.GetPlayer(target) == null) return;
                if (Ties.Count >= MaxTies || IsTied(e.Sender) || IsTied(target)) return;

                Character? a = FindPlayerCharacter(e.Sender);
                Character? b = FindPlayerCharacter(target);
                if (a == null || b == null || a.data == null || b.data == null) return;
                if (a.data.dead || b.data.dead) return;
                if (Vector3.Distance(a.Center, b.Center) > TieRange) return;

                Ties.Add(new[] { e.Sender, target });
                // TODO: 原生 HostTie 还要求发起者物品栏里有 TrailKind.Tether；HostPermission 取不到 LastFlight 物品槽，暂未校验。
                SendTies();
            }
            else
            {
                if (d.Length != 1) return;
                int removed = Ties.RemoveAll(t => t.Length == 2 && (t[0] == e.Sender || t[1] == e.Sender));
                if (removed > 0) SendTies();
            }
        }

        private static bool IsTied(int actor)
        {
            for (int i = 0; i < Ties.Count; i++)
            {
                int[] t = Ties[i];
                if (t.Length == 2 && (t[0] == actor || t[1] == actor)) return true;
            }
            return false;
        }

        private static void SendTies()
        {
            int n = Ties.Count;
            int[] flat = new int[n * 2];
            for (int i = 0; i < n; i++)
            {
                flat[i * 2] = Ties[i][0];
                flat[i * 2 + 1] = Ties[i][1];
            }

            _tieRevision++;
            _nextTieBroadcastAt = Time.unscaledTime + TieRebroadcastInterval;
            PhotonNetwork.RaiseEvent(
                EvTies,
                new object[] { _tieRevision, flat },
                new RaiseEventOptions { Receivers = ReceiverGroup.Others },
                SendOptions.SendReliable);

            Plugin.Log.LogDebug($"[hostpermission] LastFlight ties rev={_tieRevision} n={n}");
        }

        // ------------------------------------------------------------ 167 PlaceAsk / 168 Artifacts

        private static void OnPlaceAsk(EventData e)
        {
            if (e.CustomData is not object[] d || d.Length != 1) return;
            if (!AdapterUtil.Allowed(e.Sender, Perm.ItemSpawn)) return;
            if (d[0] is not byte kind || kind >= ArtifactStages.Length) return;

            // TODO: 原生 HostPlace 还检查圆环距离 ≤6f 与 Carries/InPack；当前只做协议级状态更新。
            if (ArtifactStages[kind] == 4) return; // 已 Placed
            ArtifactStages[kind] = 4;
            SendArtifacts();

            Plugin.Log.LogDebug($"[hostpermission] LastFlight place artifact actor={e.Sender} kind={kind}");
        }

        private static void SendArtifacts()
        {
            byte[] stages = (byte[])ArtifactStages.Clone();
            _artifactRevision++;
            _nextArtifactBroadcastAt = Time.unscaledTime + ArtifactsRebroadcastInterval;
            PhotonNetwork.RaiseEvent(
                EvArtifacts,
                new object[] { _artifactRevision, stages },
                new RaiseEventOptions { Receivers = ReceiverGroup.Others },
                SendOptions.SendReliable);
        }

        // ------------------------------------------------------------ 173 MarkAsk / 174 Marks

        private static void OnMarkAsk(EventData e)
        {
            if (e.CustomData is not object[] d || d.Length != 4) return;
            if (!AdapterUtil.Allowed(e.Sender, Perm.Status)) return;
            if (d[0] is not byte kind || kind > 4) return;
            if (d[1] is not Vector3 at || d[2] is not Vector3 normal || d[3] is not Vector3 up) return;
            if (!FiniteVec(at) || !FiniteVec(normal) || !FiniteVec(up)) return;
            if (normal.sqrMagnitude < 0.5f || up.sqrMagnitude < 0.5f) return;

            float now = Time.time;
            if (LastMarkAsked.TryGetValue(e.Sender, out float last) && now - last < MarkAskInterval) return;

            Character? c = FindPlayerCharacter(e.Sender);
            if (c == null || c.data == null || c.data.dead) return;
            if (Vector3.Distance(c.Center, at) > MarkRange) return;

            LastMarkAsked[e.Sender] = now;
            Marks.Add(new ChalkMark
            {
                Id = ++_markLastId,
                Kind = kind,
                At = at,
                Normal = normal.normalized,
                Up = up.normalized
            });
            while (Marks.Count > MaxMarks) Marks.RemoveAt(0);
            SendMarks();

            Plugin.Log.LogDebug($"[hostpermission] LastFlight mark actor={e.Sender} kind={kind} count={Marks.Count}");
        }

        private static void SendMarks()
        {
            int n = Marks.Count;
            int[] ids = new int[n];
            byte[] kinds = new byte[n];
            float[] coords = new float[n * 9];
            for (int i = 0; i < n; i++)
            {
                ChalkMark m = Marks[i];
                ids[i] = m.Id;
                kinds[i] = m.Kind;
                int o = i * 9;
                coords[o] = m.At.x;
                coords[o + 1] = m.At.y;
                coords[o + 2] = m.At.z;
                coords[o + 3] = m.Normal.x;
                coords[o + 4] = m.Normal.y;
                coords[o + 5] = m.Normal.z;
                coords[o + 6] = m.Up.x;
                coords[o + 7] = m.Up.y;
                coords[o + 8] = m.Up.z;
            }

            _markRevision++;
            _nextMarkBroadcastAt = Time.unscaledTime + MarksRebroadcastInterval;
            PhotonNetwork.RaiseEvent(
                EvMarks,
                new object[] { _markRevision, ids, kinds, coords },
                new RaiseEventOptions { Receivers = ReceiverGroup.Others },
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
                Ties.Clear();
                Marks.Clear();
                LastMarkAsked.Clear();
                Array.Clear(ArtifactStages, 0, ArtifactStages.Length);
                _tieRevision = 0;
                _artifactRevision = 0;
                _markRevision = 0;
                _markLastId = 0;
                _nextItemsCheckAt = 0f;
                _nextReportAt = 0f;
                _nextTieBroadcastAt = 0f;
                _nextArtifactBroadcastAt = 0f;
                _nextMarkBroadcastAt = 0f;
            }
            return true;
        }

        private static Character? FindPlayerCharacter(int actor)
        {
            Character[] all = Resources.FindObjectsOfTypeAll<Character>();
            for (int i = 0; i < all.Length; i++)
            {
                Character c = all[i];
                if (c == null || c.gameObject == null || !c.gameObject.activeInHierarchy) continue;
                if (c.photonView == null) continue;
                if (!c.IsPlayerControlled || !c.IsRegisteredToPlayer) continue;
                if (c.photonView.OwnerActorNr == actor) return c;
            }
            return null;
        }

        private static bool FiniteVec(Vector3 v)
            => AdapterUtil.Finite(v.x) && AdapterUtil.Finite(v.y) && AdapterUtil.Finite(v.z);

        // ------------------------------------------------------------ 房主本地已装原模组时的拦截

        /// <summary>房主本地也装了 LastFlight 时，用 prefix 跳过它自己的握手/广播/执行入口（规格书 §7.1）。</summary>
        internal static void InstallBlocks(Harmony harmony)
        {
            try
            {
                if (harmony == null) return;
                if (!AdapterUtil.Installed(Guid)) return;

                const string P = "LastFlight.LastFlightPlugin";

                // 握手 / 周期广播
                AdapterUtil.Block(harmony, P, "UpdateItemsHandshake", Type.EmptyTypes);
                AdapterUtil.Block(harmony, P, "SendReport", Type.EmptyTypes);
                AdapterUtil.Block(harmony, P, "HostUpdate", new[] { typeof(float) });

                // 事件总入口与广播入口
                Type[] eventArg = new[] { typeof(EventData) };
                AdapterUtil.Block(harmony, P, "OnEvent", eventArg);
                AdapterUtil.Block(harmony, P, "OnTalk", eventArg);
                AdapterUtil.Block(harmony, P, "Raise", new[] { typeof(byte), typeof(object) });
                AdapterUtil.Block(harmony, P, "RaiseTalk", new[] { typeof(object[]), typeof(int) });
                AdapterUtil.Block(harmony, P, "AskTalk", new[] { typeof(object[]) });
                AdapterUtil.Block(harmony, P, "RaiseGhost", new[] { typeof(object[]) });

                // 房主侧请求处理器（规格书 §5）
                AdapterUtil.Block(harmony, P, "HostPlace", new[] { typeof(int), typeof(int) });
                AdapterUtil.Block(harmony, P, "HostAddLoot", new[] { typeof(Luggage), typeof(List<PhotonView>) });
                AdapterUtil.Block(harmony, P, "OnClimbEvent", new[] { typeof(int), typeof(object[]) });
                AdapterUtil.Block(harmony, P, "HostTie", new[] { typeof(int), typeof(int) });
                AdapterUtil.Block(harmony, P, "HostUntie", new[] { typeof(int) });
                AdapterUtil.Block(harmony, P, "HostPendulum", new[] { typeof(int), typeof(Vector3), typeof(Vector3) });
                AdapterUtil.Block(harmony, P, "HostGrab", new[] { typeof(int), typeof(int) });
                AdapterUtil.Block(harmony, P, "HostLetGo", new[] { typeof(int) });
                AdapterUtil.Block(harmony, P, "HostPlaceLamp", new[] { typeof(int), typeof(Vector3), typeof(Vector3) });
                AdapterUtil.Block(harmony, P, "HostAddMark", new[] { typeof(int), typeof(object[]) });
                AdapterUtil.Block(harmony, P, "HostKeepAsk", new[] { typeof(int), typeof(byte), typeof(int) });
                AdapterUtil.Block(harmony, P, "HostTicketSay", new[] { typeof(int), typeof(bool) });
                AdapterUtil.Block(harmony, P, "HostTaleAsk", new[] { typeof(int) });
                AdapterUtil.Block(harmony, P, "HostOnFlash", new[] { typeof(int), typeof(bool), typeof(int) });
                AdapterUtil.Block(harmony, P, "HeardWhistle", new[] { typeof(int) });
                AdapterUtil.Block(harmony, P, "HeardKnock", new[] { typeof(int) });

                // 状态广播（避免原模组周期广播覆盖本适配器的 revision）
                AdapterUtil.Block(harmony, P, "SendTies", Type.EmptyTypes);
                AdapterUtil.Block(harmony, P, "SendPendulums", Type.EmptyTypes);
                AdapterUtil.Block(harmony, P, "SendLamps", Type.EmptyTypes);
                AdapterUtil.Block(harmony, P, "SendMarks", Type.EmptyTypes);
                AdapterUtil.Block(harmony, P, "SendKeeps", Type.EmptyTypes);
                AdapterUtil.Block(harmony, P, "SendTicket", null);    // 参数 LastFlight.TicketState（internal）
                AdapterUtil.Block(harmony, P, "SendTale", Type.EmptyTypes);
                AdapterUtil.Block(harmony, P, "SendArtifacts", null); // 参数 LastFlight.ArtifactStage[]（internal）

                // 177 主机侧接收（LastFlightLobby.ReceiveAsk(int, object[])）
                AdapterUtil.Block(harmony, "LastFlight.LastFlightLobby", "ReceiveAsk", new[] { typeof(int), typeof(object[]) });

                // 保留：EveryoneHasItems（物品兼容性门禁）、Update（非房主本地逻辑）、
                // OnDevRequest/OnDevState（未接管 Dev）、ReceiveTalk（本地 178 显示）。
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] LastFlight.InstallBlocks: " + ex);
            }
        }

        // ------------------------------------------------------------ 房主权限闸门（房主本地已装原模组时）

        /// <summary>
        /// 挂在 LastFlight.LastFlightPlugin.OnEvent 上的权限闸门（只判断，不执行）：
        ///   - 不是「需要房主权限的请求」→ true（原模组照常处理）
        ///   - 是，且发送者在授权名单里 → true（放行给原模组执行）
        ///   - 否则 → false（跳过原模组 OnEvent）
        /// 参数名 photonEvent 必须与反编译源码 OnEvent(EventData photonEvent) 一致（Harmony 按参数名注入）。
        /// </summary>
        private static bool GatePrefix(EventData photonEvent)
        {
            try
            {
                if (photonEvent == null) return true;

                switch (photonEvent.Code)
                {
                    // 规格书 §5 里「请房主代做」的请求：未授权拦掉，授权放行给原模组。
                    case 156: // TaleAsk
                    case 158: // KeepAsk
                    case 160: // TicketSay
                    case 167: // PlaceAsk
                    case 173: // MarkAsk
                    case 177: // TalkAsk
                    case 181: // RelicFlash（房主额外执行 HostOnFlash）
                    case 189: // DevRequest
            return AdapterUtil.Allowed(photonEvent.Sender, Perm.Status);

                    case 165: // Climb：仅 1/2/5/6/7/9 是房主专属；3/4/8/10/11 是全员本地广播
                        if (photonEvent.CustomData is not object[] d || d.Length < 1) return true;
                        byte sub = Convert.ToByte(d[0]); // 与原模组 OnClimbEvent 的 Convert.ToByte 一致
                        if (sub == 1 || sub == 2 || sub == 5 || sub == 6 || sub == 7 || sub == 9)
            return AdapterUtil.Allowed(photonEvent.Sender, Perm.Status);
                        return true;

                    default:
                        return true;
                }
            }
            catch
            {
                return true; // gate 自身异常时放行，避免打断原模组
            }
        }

        /// <summary>
        /// 房主本地装了 LastFlight 时，只在原模组 OnEvent 上挂权限闸门；握手/广播/本地玩法交还原模组。
        /// 必须在所有插件加载完成后调用（此时 AdapterUtil.Installed 才能看到 LastFlight）。
        /// </summary>
        internal static void InstallGates(Harmony harmony)
        {
            try
            {
                if (harmony == null) return;
                if (!AdapterUtil.Installed(Guid)) return;

                AdapterUtil.PatchPrefix(
                    harmony,
                    "LastFlight.LastFlightPlugin",
                    "OnEvent",
                    new[] { typeof(EventData) },
                    typeof(Adapter_LastFlight).GetMethod(nameof(GatePrefix), BindingFlags.Static | BindingFlags.NonPublic));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] LastFlight.InstallGates: " + ex);
            }
        }
    }
}
