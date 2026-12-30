using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Bootstrap;
using ExitGames.Client.Photon;
using HarmonyLib;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace HostPermission
{
    /// <summary>
    /// 对扫描到的第三方「自制握手协议」模组做握手伪装（房主端）：
    ///   - So_Fly     事件 146，协议 200；Hello/Request 后广播 SubState(1)
    ///   - Self_to_Shelf 事件 163，协议 203，magic tony4twentys.Self_To_Shelf；
    ///     收到 SubConfigRequest(1) 后广播 SubConfig(0) 配置快照
    ///   - PEAK_Blow_Darts 哈希事件码（180 + abs(FNV1a("%name%")) % 20），
    ///     收到 SubConfigRequest(2) 后广播 SubConfig(1) 配置
    ///
    /// 如果房主自己也装了对应模组，用 Harmony 拦掉它的 OnEvent / 立即广播，
    /// 由 HostPermission 的同一套握手接管，避免它用自己的权限/广播覆盖。
    /// </summary>
    internal static class ModHandshakeSpoofs
    {
        private const string SoFlyGuid = "tony4twentys.So_Fly";
        private const string SelfToShelfGuid = "tony4twentys.Self_To_Shelf";
        private const string BlowDartsGuid = "tony4twentys.PEAK_Blow_Darts";

        private const byte SoFlyCode = 146;
        private const int SoFlyVersion = 200;

        private const byte SelfToShelfCode = 163;
        private const int SelfToShelfVersion = 203;
        private const string SelfToShelfMagic = "tony4twentys.Self_To_Shelf";

        private const string BlowDartsMagic = "tony.PEAK_Blow_Darts";
        private const int BlowDartsVersion = 100;

        private const string SkygearGuid = "tony4twentys.PEAK_Skygear";
        private const byte SkygearCode = 172;
        private const int SkygearVersion = 117;
        private const string SkygearDefaultCfg =
            "1.5|1.5|1|0.025|1.5|1.5|1|0.025|1.5|1.5|1|0.025|1|0.025|1.5|1.5|1|0.025|1.5|20|1|20|0|0|1.5|3|3|0|3|3|0|0|1|0|1|8|1.5|0|100|120|1|1|0|0|1.5|100|1|6|1";

        private const string PeakTrollsGuid = "trainergre3n.peaktrolls";
        private const byte PeakTrollsCode = 173;
        private const string PeakTrollsMarkKey = "ptrolls";
        private const string PeakTrollsCfgKey = "ptrolls_cfg";
        private static readonly float[] PeakTrollsDefaultCfg = new float[37]
        {
            4f, 3f, 3f, 4f, 4f, 6f, 100f, 1f, 1f, 20f, 1f,
            2f, 1f, 1f, 0f, 120f, 1f, 1f, 1f, 2f, 60f, 1f, 2f, 8f,
            1f, 15f, 0f, 15f, 15f, 20f, 15f, 120f, 15f, 15f, 15f, 15f, 60f
        };

        private static readonly byte BlowDartsCode = ComputeBlowDartsEventCode();
        private static readonly HashSet<int> SoFlyPeers = new HashSet<int>();

        private static float _proactiveDue = -1f;
        private static float _nextPeriodicAt = 0f;

        /// <summary>新玩家进房 / 换房主 / 进房后调用：很快主动重播一遍状态，兜住「只握手一次」的模组。</summary>
        internal static void RequestProactiveBroadcast()
        {
            _proactiveDue = Time.unscaledTime + 0.25f;
        }

        internal static void Reset()
        {
            SoFlyPeers.Clear();
            _proactiveDue = -1f;
            _nextPeriodicAt = 0f;
        }

        internal static void Tick()
        {
            try
            {
                if (!Plugin.Enabled.Value) return;
                if (!HostState.IsRealMaster || !PhotonNetwork.InRoom) return;

                if (!Installed(PeakTrollsGuid)) EnsurePeakTrollsHandshake();

                // 适配器的 Tick（属性类握手 / 周期广播；适配器自己做节流）
                // 房主本地已装原模组时跳过我们的伪装：握手交还原模组。
                SafeAdapterIfAbsent("OnTheLookout.Tick", Adapter_OnTheLookout.Guid, () => Adapter_OnTheLookout.Tick());
                SafeAdapterIfAbsent("RollOfTheScout.Tick", Adapter_RollOfTheScout.Guid, () => Adapter_RollOfTheScout.Tick());
                SafeAdapterIfAbsent("AntiCheatContinuum.Tick", Adapter_AntiCheatContinuum.Guid, () => Adapter_AntiCheatContinuum.Tick());
                SafeAdapterIfAbsent("PeakMx.Tick", Adapter_PeakMx.Guid, () => Adapter_PeakMx.Tick());
                SafeAdapterIfAbsent("Thunderfen.Tick", Adapter_Thunderfen.Guid, () => Adapter_Thunderfen.Tick());
                SafeAdapterIfAbsent("TrappedLuggage.Tick", Adapter_TrappedLuggage.Guid, () => Adapter_TrappedLuggage.Tick());
                SafeAdapterIfAbsent("PointsChallenge.Tick", Adapter_PointsChallenge.Guid, () => Adapter_PointsChallenge.Tick());
                SafeAdapterIfAbsent("LastFlight.Tick", Adapter_LastFlight.Guid, () => Adapter_LastFlight.Tick());
                SafeAdapterIfAbsent("SaveManager.Tick", Adapter_SaveManager.Guid, () => Adapter_SaveManager.Tick());
                SafeAdapterIfAbsent("ToozysMinigames.Tick", Adapter_ToozysMinigames.Guid, () => Adapter_ToozysMinigames.Tick());
                SafeAdapterIfAbsent("HunterMode.Tick", Adapter_HunterMode.Guid, () => Adapter_HunterMode.Tick());

                float now = Time.unscaledTime;
                if (_proactiveDue >= 0f)
                {
                    if (now < _proactiveDue) return;
                    _proactiveDue = -1f;
                }
                else
                {
                    if (now < _nextPeriodicAt) return;
                }
                _nextPeriodicAt = now + 10f;

                if (!Installed(SoFlyGuid)) BroadcastSoFlyState();
                if (!Installed(SelfToShelfGuid)) SendSelfToShelfConfig();
                if (!Installed(BlowDartsGuid)) SendBlowDartsConfig();
                if (!Installed(SkygearGuid)) BroadcastSkygearCfg();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("ModHandshakeSpoofs.Tick: " + ex);
            }
        }

        private static bool Installed(string guid) => Chainloader.PluginInfos.ContainsKey(guid);

        private static byte ComputeBlowDartsEventCode()
        {
            int num = -2128831035;
            const string text = "tony4twentys.PEAK_Blow_Darts";
            for (int i = 0; i < text.Length; i++)
                num = unchecked((num ^ text[i]) * 16777619);
            int abs = num != int.MinValue ? Math.Abs(num) : 0;
            return (byte)(180 + abs % 20);
        }

        internal static void OnEvent(EventData e)
        {
            if (e == null) return;
            if (e.Code == SoFlyCode) OnSoFly(e);
            else if (e.Code == SelfToShelfCode) OnSelfToShelf(e);
            else if (e.Code == BlowDartsCode) OnBlowDarts(e);
            else if (e.Code == SkygearCode) OnSkygear(e);
            else if (e.Code == PeakTrollsCode) OnPeakTrolls(e);

            // 由规格书实现的协议适配器（各适配器自己校验 event code / payload）
            // 房主本地已装原模组时跳过我们的伪装：握手交还原模组。
            SafeAdapterIfAbsent("OnTheLookout.OnEvent", Adapter_OnTheLookout.Guid, () => Adapter_OnTheLookout.OnEvent(e));
            SafeAdapterIfAbsent("RollOfTheScout.OnEvent", Adapter_RollOfTheScout.Guid, () => Adapter_RollOfTheScout.OnEvent(e));
            SafeAdapterIfAbsent("AntiCheatContinuum.OnEvent", Adapter_AntiCheatContinuum.Guid, () => Adapter_AntiCheatContinuum.OnEvent(e));
            SafeAdapterIfAbsent("PeakMx.OnEvent", Adapter_PeakMx.Guid, () => Adapter_PeakMx.OnEvent(e));
            SafeAdapterIfAbsent("Thunderfen.OnEvent", Adapter_Thunderfen.Guid, () => Adapter_Thunderfen.OnEvent(e));
            SafeAdapterIfAbsent("TrappedLuggage.OnEvent", Adapter_TrappedLuggage.Guid, () => Adapter_TrappedLuggage.OnEvent(e));
            SafeAdapterIfAbsent("PointsChallenge.OnEvent", Adapter_PointsChallenge.Guid, () => Adapter_PointsChallenge.OnEvent(e));
            SafeAdapterIfAbsent("LastFlight.OnEvent", Adapter_LastFlight.Guid, () => Adapter_LastFlight.OnEvent(e));
            SafeAdapterIfAbsent("SaveManager.OnEvent", Adapter_SaveManager.Guid, () => Adapter_SaveManager.OnEvent(e));
            SafeAdapterIfAbsent("ToozysMinigames.OnEvent", Adapter_ToozysMinigames.Guid, () => Adapter_ToozysMinigames.OnEvent(e));
            SafeAdapterIfAbsent("HunterMode.OnEvent", Adapter_HunterMode.Guid, () => Adapter_HunterMode.OnEvent(e));
        }

        private static void SafeAdapter(string name, Action act)
        {
            try { act(); }
            catch (Exception ex) { Plugin.Log.LogDebug("[hostpermission] adapter " + name + ": " + ex); }
        }

        private static void SafeAdapterIfAbsent(string name, string guid, Action act)
        {
            if (Installed(guid)) return;
            SafeAdapter(name, act);
        }

        // ------------------------------------------------------------ PEAK Skygear (172, 协议 117)

        private static void OnSkygear(EventData e)
        {
            if (Installed(SkygearGuid)) return;
            if (e.CustomData is not object[] a || a.Length < 2) return;
            if (!(a[0] is int ver) || ver != SkygearVersion) return;   // PEAK-MX 的 172 是字符串 MX_AHG

            byte sub = Convert.ToByte(a[1]);
            if (sub == 2)   // SubConfigRequest → 广播 SubConfig(1)
            {
                if (!PermissionStore.HasActor(e.Sender, Perm.Teleport)) return;
                BroadcastSkygearCfg();
            }
            else if (sub == 4 && a.Length >= 5)   // SubDropUnpacked → 生成已拆包降落伞
            {
                if (!PermissionStore.HasActor(e.Sender, Perm.ItemSpawn)) return;
                float x = Convert.ToSingle(a[2]);
                float y = Convert.ToSingle(a[3]);
                float z = Convert.ToSingle(a[4]);
                if (!Finite(x) || !Finite(y) || !Finite(z)) return;
                SpawnUnpackedParachute(new Vector3(x, y, z));
            }
        }

        private static void BroadcastSkygearCfg()
        {
            PhotonNetwork.RaiseEvent(
                SkygearCode,
                new object[] { SkygearVersion, (byte)1, SkygearDefaultCfg },
                new RaiseEventOptions { Receivers = ReceiverGroup.All },
                SendOptions.SendReliable);
        }

        private static void SpawnUnpackedParachute(Vector3 pos)
        {
            if (!ItemDatabase.TryGetItem((ushort)176, out Item item) || item == null) return;
            GameObject go = PhotonNetwork.Instantiate("0_Items/" + item.gameObject.name, pos, Quaternion.identity, 0, null);
            if (go == null) return;
            PhotonView view = go.GetComponent<PhotonView>();
            if (view == null) return;

            var data = new ItemInstanceData(Guid.NewGuid());
            var entry = data.RegisterNewEntry<IntItemData>((DataEntryKey)172);
            entry.Value = 1;
            view.RPC("SetItemInstanceDataRPC", RpcTarget.All, new object[] { data });
            view.RPC("SetKinematicRPC", RpcTarget.All, new object[] { false, pos, go.transform.rotation });
            Plugin.Log.LogInfo($"[hostpermission] Skygear 握手代执行：生成已拆包降落伞 @ {pos}");
        }

        // ------------------------------------------------------------ PeakTrolls (173, 属性握手)

        private static void EnsurePeakTrollsHandshake()
        {
            Photon.Realtime.Player? lp = PhotonNetwork.LocalPlayer;
            if (lp != null && !lp.CustomProperties.ContainsKey(PeakTrollsMarkKey))
            {
                lp.SetCustomProperties(new Hashtable { { PeakTrollsMarkKey, "1.0.0" } });
            }

            Room? room = PhotonNetwork.CurrentRoom;
            if (room != null)
            {
                object? cfg = room.CustomProperties[PeakTrollsCfgKey];
                if (!(cfg is float[] arr) || arr.Length < 37)
                {
                    room.SetCustomProperties(new Hashtable { { PeakTrollsCfgKey, PeakTrollsDefaultCfg } });
                }
            }
        }

        private static void OnPeakTrolls(EventData e)
        {
            if (Installed(PeakTrollsGuid)) return;
            if (e.CustomData is not object[] a || a.Length < 6) return;
            byte type = Convert.ToByte(a[0]);
            if (type != 201 && type != 202) return;   // SwapRelay / StatusRelay
            if (!PermissionStore.HasActor(e.Sender, type == 201 ? Perm.Teleport : Perm.Status)) return;

            int viewId = (int)Convert.ToSingle(a[5]);
            PhotonView? view = PhotonView.Find(viewId);
            if (view == null) return;

            if (type == 201)
            {
                float x = Convert.ToSingle(a[2]);
                float y = Convert.ToSingle(a[3]);
                float z = Convert.ToSingle(a[4]);
                if (!Finite(x) || !Finite(y) || !Finite(z)) return;
                view.RPC("WarpPlayerRPC", RpcTarget.All, new Vector3(x, y, z), true);
                Plugin.Log.LogInfo($"[hostpermission] PeakTrolls 握手代执行：SwapRelay view={viewId}");
            }
            else
            {
                float[]? extra = a.Length > 7 ? a[7] as float[] : null;
                if (extra == null || extra.Length > CharacterAfflictions.NumStatusTypes) return;
                for (int i = 0; i < extra.Length; i++)
                    if (!Finite(extra[i])) return;
                view.RPC("RPC_ApplyStatusesFromFloatArray", view.Owner, extra);
                Plugin.Log.LogInfo($"[hostpermission] PeakTrolls 握手代执行：StatusRelay view={viewId}");
            }
        }

        private static bool Finite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

        private static bool Allowed(int actor)
        {
            Photon.Realtime.Player? p = PhotonNetwork.CurrentRoom?.GetPlayer(actor);
            return PermissionStore.IsGranted(p);
        }

        // ------------------------------------------------------------ So_Fly (146)

        private static void OnSoFly(EventData e)
        {
            if (Installed(SoFlyGuid)) return;
            if (e.CustomData is not object[] a || a.Length < 2) return;
            if (Convert.ToInt32(a[0]) != SoFlyVersion) return;

            byte sub = Convert.ToByte(a[1]);
            if (sub != 0 && sub != 2) return;   // Hello / Request

            if (e.Sender > 0) SoFlyPeers.Add(e.Sender);
            if (PhotonNetwork.LocalPlayer != null) SoFlyPeers.Add(PhotonNetwork.LocalPlayer.ActorNumber);

            BroadcastSoFlyState();
        }

        private static void BroadcastSoFlyState()
        {
            // 只给授权名单里的玩家全部能力位（SoFlyAbility.All = 0xFF）
            var parts = new List<string>();
            Photon.Realtime.Player[] players = PhotonNetwork.PlayerList;
            for (int i = 0; i < players.Length; i++)
            {
                Photon.Realtime.Player p = players[i];
                if (p.IsLocal) continue;
                if (PermissionStore.HasElevated(p)) parts.Add(p.ActorNumber + ":255");
            }
            parts.Sort(StringComparer.Ordinal);

            int[] peers = new int[SoFlyPeers.Count];
            SoFlyPeers.CopyTo(peers);

            PhotonNetwork.RaiseEvent(
                SoFlyCode,
                new object[] { SoFlyVersion, (byte)1, string.Join(";", parts), peers },
                new RaiseEventOptions { Receivers = ReceiverGroup.Others },
                SendOptions.SendReliable);
        }

        // ------------------------------------------------------------ Self_to_Shelf (163)

        private static void OnSelfToShelf(EventData e)
        {
            if (Installed(SelfToShelfGuid)) return;
            if (e.CustomData is not object[] a || a.Length < 3) return;
            if (!(a[0] is string magic) || magic != SelfToShelfMagic) return;
            if (Convert.ToInt32(a[1]) != SelfToShelfVersion) return;

            byte sub = Convert.ToByte(a[2]);
            if (sub != 1) return;   // SubConfigRequest

            SendSelfToShelfConfig();
        }

        private static void SendSelfToShelfConfig()
        {
            // 与 SelfToShelf 配置默认值一致：pullOtherPlayers=true, huddle=2, shelf=0.2, cloud=0.2
            var payload = new object[]
            {
                SelfToShelfMagic, SelfToShelfVersion, (byte)0,
                true, 2f, 0.2f, 0.2f
            };
            PhotonNetwork.RaiseEvent(
                SelfToShelfCode, payload,
                new RaiseEventOptions { Receivers = ReceiverGroup.Others },
                SendOptions.SendReliable);
        }

        // ------------------------------------------------------------ PEAK_Blow_Darts

        private static void OnBlowDarts(EventData e)
        {
            if (Installed(BlowDartsGuid)) return;
            if (e.CustomData is not object[] a || a.Length < 3) return;
            if (!(a[0] is string magic) || magic != BlowDartsMagic) return;
            if (Convert.ToInt32(a[1]) != BlowDartsVersion) return;

            byte sub = Convert.ToByte(a[2]);
            if (sub != 2) return;   // SubConfigRequest

            SendBlowDartsConfig();
        }

        private static void SendBlowDartsConfig()
        {
            // 最小配置：只要 ENABLE_Mod，客户端收到 sub1 即 HostModConfirmed=true
            string cfg = Convert.ToBase64String(Encoding.UTF8.GetBytes("ENABLE_Mod=True\n"));
            var payload = new object[] { BlowDartsMagic, BlowDartsVersion, (byte)1, cfg };
            PhotonNetwork.RaiseEvent(
                BlowDartsCode, payload,
                new RaiseEventOptions { Receivers = ReceiverGroup.Others },
                SendOptions.SendReliable);
        }

        // ------------------------------------------------------------ 已安装模组的拦截

        /// <summary>Harmony prefix：返回 false 即跳过原方法。</summary>
        internal static bool BlockInstalledHandler() => false;

        /// <summary>房主自己装了这些模组时，把它们的握手/广播逻辑拦掉，由 HostPermission 接管。</summary>
        internal static void InstallInstalledBlocks(Harmony harmony)
        {
            try
            {
                if (Installed(SoFlyGuid))
                {
                    Block(harmony, "SoFly.HostHandshake", "OnEvent", new[] { typeof(EventData) });
                    Block(harmony, "SoFly.HostHandshake", "BroadcastNow", Type.EmptyTypes);
                    Plugin.Log.LogInfo("[hostpermission] So_Fly 已安装 → 拦截它的握手/广播。");
                }
                if (Installed(SelfToShelfGuid))
                {
                    Block(harmony, "ShelfToShelfNetProxy", "OnEvent", new[] { typeof(EventData) });
                    Block(harmony, "ShelfToShelfNetProxy", "BroadcastNow", Type.EmptyTypes);
                    Plugin.Log.LogInfo("[hostpermission] Self_to_Shelf 已安装 → 拦截它的握手/广播。");
                }
                if (Installed(BlowDartsGuid))
                {
                    Block(harmony, "PEAK_Blow_Darts.PEAKBlowDartsPlugin+NetProxy", "OnEvent", new[] { typeof(EventData) });
                    Block(harmony, "PEAK_Blow_Darts.PEAKBlowDartsPlugin", "HandleEvent", new[] { typeof(EventData) });
                    Block(harmony, "PEAK_Blow_Darts.PEAKBlowDartsPlugin", "BroadcastConfigNow", Type.EmptyTypes);
                    Plugin.Log.LogInfo("[hostpermission] PEAK_Blow_Darts 已安装 → 拦截它的握手/广播。");
                }
                if (Installed(SkygearGuid))
                {
                    Block(harmony, "PeakSkygear.FlightNet", "OnEvent", new[] { typeof(EventData) });
                    Block(harmony, "PeakSkygear.FlightNet", "BroadcastNow", Type.EmptyTypes);
                    Block(harmony, "PeakSkygear.FlightNet", "RequestHostSync", Type.EmptyTypes);
                    Block(harmony, "PeakSkygear.FlightNet", "ScheduleBroadcast", Type.EmptyTypes);
                    Block(harmony, "PeakSkygear.FlightNet", "OnPlayerEnteredRoom", new[] { typeof(Photon.Realtime.Player) });
                    Block(harmony, "PeakSkygear.FlightNet", "OnMasterClientSwitched", new[] { typeof(Photon.Realtime.Player) });
                    Plugin.Log.LogInfo("[hostpermission] PEAK_Skygear 已安装 → 拦截它的握手/广播。");
                }
                if (Installed(PeakTrollsGuid))
                {
                    Block(harmony, "PeakTrolls.Plugin", "OnEvent", new[] { typeof(EventData) });
                    Block(harmony, "PeakTrolls.Plugin", "Send", null);
                    Block(harmony, "PeakTrolls.Plugin", "HostPush", Type.EmptyTypes);
                    Block(harmony, "PeakTrolls.Plugin", "MarkSelf", Type.EmptyTypes);
                    Plugin.Log.LogInfo("[hostpermission] PeakTrolls 已安装 → 拦截它的握手/广播。");
                }

                // 规格书适配器自带的已安装拦截
                SafeAdapter("OnTheLookout.Blocks", () => Adapter_OnTheLookout.InstallBlocks(harmony));
                SafeAdapter("RollOfTheScout.Blocks", () => Adapter_RollOfTheScout.InstallBlocks(harmony));
                SafeAdapter("AntiCheatContinuum.Blocks", () => Adapter_AntiCheatContinuum.InstallBlocks(harmony));
                SafeAdapter("PeakMx.Blocks", () => Adapter_PeakMx.InstallBlocks(harmony));
                SafeAdapter("Thunderfen.Blocks", () => Adapter_Thunderfen.InstallBlocks(harmony));
                SafeAdapter("TrappedLuggage.Blocks", () => Adapter_TrappedLuggage.InstallBlocks(harmony));
                SafeAdapter("PointsChallenge.Blocks", () => Adapter_PointsChallenge.InstallBlocks(harmony));
                SafeAdapter("LastFlight.Blocks", () => Adapter_LastFlight.InstallBlocks(harmony));
                SafeAdapter("SaveManager.Blocks", () => Adapter_SaveManager.InstallBlocks(harmony));
                SafeAdapter("ToozysMinigames.Blocks", () => Adapter_ToozysMinigames.InstallBlocks(harmony));
                SafeAdapter("HunterMode.Blocks", () => Adapter_HunterMode.InstallBlocks(harmony));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[hostpermission] 安装模组拦截失败: " + ex);
            }
        }

        private static void Block(Harmony harmony, string typeName, string methodName, Type[]? args)
        {
            try
            {
                Type? t = AccessTools.TypeByName(typeName);
                if (t == null) { Plugin.Log.LogDebug($"[hostpermission] 找不到类型 {typeName}"); return; }
                MethodInfo? m = args == null ? AccessTools.Method(t, methodName) : AccessTools.Method(t, methodName, args);
                if (m == null) { Plugin.Log.LogDebug($"[hostpermission] 找不到方法 {typeName}.{methodName}"); return; }
                harmony.Patch(m, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(ModHandshakeSpoofs), nameof(BlockInstalledHandler))));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[hostpermission] patch {typeName}.{methodName} 失败: " + ex);
            }
        }
    }
}
