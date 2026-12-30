using System;
using System.Reflection;
using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace HostPermission
{
    /// <summary>
    /// 房主端「改前快照 + 反向广播回退」守卫：
    /// 对无 sender 校验的状态/传送类 RPC，在 ExecuteRpc 前缀里先拍目标角色改前快照，
    /// 若发送者既不是房主、也不是角色 owner、也没有对应权限 → 跳过本机执行并广播反向 RPC，
    /// 让其它客户端（包括没装 HostPermission 的）用合法 RPC 把状态/位置回退到改前值。
    /// </summary>
    internal static class RpcRevert
    {
        private static MethodInfo? _deserializeStatuses;

        internal static bool TryHandle(int viewId, string method, object[]? args, Photon.Realtime.Player sender)
        {
            try
            {
                if (!Plugin.Enabled.Value) return false;
                if (!HostState.IsRealMaster || !PhotonNetwork.InRoom) return false;
                if (sender == null || sender.IsLocal || sender.IsMasterClient) return false;

                bool isTeleport = method == "RPCA_ReviveAtPosition";
                bool isStatus = method == "RPCA_Stick" || method == "RPC_SyncPetrify" || method == "RPCA_PassOut"
                                || method == "RPC_EnableThorn" || method == "RPC_DisableThorn"
                                || method == "SyncStatusesRPC" || method == "SyncAfflictionsRPC"
                                || method == "RPCA_Zombify";
                if (!isTeleport && !isStatus) return false;

                PhotonView? view = PhotonNetwork.GetPhotonView(viewId);
                if (view == null) return false;
                Character? ch = view.GetComponent<Character>();
                if (ch == null) return false;
                if (view.OwnerActorNr == sender.ActorNumber) return false;   // 角色 owner 自己的正常同步/动作

                if (isTeleport ? PermissionStore.Has(sender, Perm.Teleport) : PermissionStore.Has(sender, Perm.Status))
                    return false;

                // ---- 改前快照 ----
                CharacterAfflictions? aff = ch.refs != null ? ch.refs.afflictions : null;
                float[] before = Array.Empty<float>();
                int beforeCount = CharacterAfflictions.NumStatusTypes;
                if (aff != null)
                {
                    if (aff.currentStatuses != null) before = (float[])aff.currentStatuses.Clone();
                    else before = new float[beforeCount];
                }
                else
                {
                    before = new float[beforeCount];
                }
                int beforePetrify = ch.data != null ? ch.data.petrifyAmount : 0;
                bool beforePassedOut = ch.data != null && ch.data.passedOut;
                Vector3 beforeCenter = ch.Center;

                // ---- 反向广播（只发给其它端，房主本机已跳过执行保持旧状态）----
                switch (method)
                {
                    case "RPCA_Stick":
                        if (args != null && args.Length >= 5)
                        {
                            int stype = Convert.ToInt32(args[3]);
                            float amt = Convert.ToSingle(args[4]);
                            if (amt > 0f && stype >= 0 && stype < before.Length)
                            {
                                var d = new float[before.Length];
                                d[stype] = -amt;
                                RaiseRpcOthers(viewId, "RPC_ApplyStatusesFromFloatArray", new object[] { d });
                            }
                        }
                        RaiseRpcOthers(viewId, "RPCA_Unstick", null);
                        break;
                    case "RPC_SyncPetrify":
                        RaiseRpcOthers(viewId, "RPC_SyncPetrify", new object[] { beforePetrify });
                        break;
                    case "RPCA_PassOut":
                        if (!beforePassedOut) RaiseRpcOthers(viewId, "RPCA_UnPassOut", null);
                        break;
                    case "RPC_EnableThorn":
                        if (args != null && args.Length >= 1) RaiseRpcOthers(viewId, "RPC_DisableThorn", new object[] { Convert.ToInt32(args[0]) });
                        break;
                    case "RPC_DisableThorn":
                        if (args != null && args.Length >= 1) RaiseRpcOthers(viewId, "RPC_EnableThorn", new object[] { Convert.ToInt32(args[0]) });
                        break;
                    case "SyncStatusesRPC":
                        if (args != null && args.Length >= 1 && args[0] is byte[] raw && aff != null)
                        {
                            float[]? after = DecodeStatuses(aff, raw);
                            if (after != null && after.Length == before.Length)
                            {
                                var delta = new float[before.Length];
                                bool any = false;
                                for (int i = 0; i < before.Length; i++)
                                {
                                    float d = before[i] - after[i];
                                    if (Math.Abs(d) > 0.0001f) any = true;
                                    delta[i] = d;
                                }
                                if (any) RaiseRpcOthers(viewId, "RPC_ApplyStatusesFromFloatArray", new object[] { delta });
                            }
                        }
                        break;
                    case "SyncAfflictionsRPC":
                        // Affliction 对象列表无法反算，只在房主端跳过
                        break;
                    case "RPCA_ReviveAtPosition":
                        // 传送类：把被传走的角色位置退回改前
                        RaiseRpcOthers(viewId, "WarpPlayerRPC", new object[] { beforeCenter, false });
                        break;
                    case "RPCA_Zombify":
                        break;
                }

                Plugin.Log.LogInfo($"[hostpermission] 拦截未授权的 {method}（目标 {ch.name}），来自 {sender.NickName} ({sender.UserId})，已广播回退");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] RpcRevert: " + ex);
                return false;
            }
        }

        private static float[]? DecodeStatuses(CharacterAfflictions aff, byte[] raw)
        {
            try
            {
                if (_deserializeStatuses == null)
                {
                    foreach (MethodInfo m in typeof(CharacterAfflictions).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                    {
                        if (m.Name == "DeserializeStatusArray" && m.GetParameters().Length == 1)
                        {
                            _deserializeStatuses = m;
                            break;
                        }
                    }
                }
                if (_deserializeStatuses == null) return null;
                return _deserializeStatuses.Invoke(aff, new object[] { raw }) as float[];
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] DecodeStatuses: " + ex.Message);
                return null;
            }
        }

        /// <summary>以房主(master)身份向「其它端」广播一条原始 RPC（本地不执行）。</summary>
        private static void RaiseRpcOthers(int viewId, string method, object[]? args)
        {
            try
            {
                var rpc = new Hashtable();
                rpc[(byte)0] = viewId;
                rpc[(byte)2] = 0;
                rpc[(byte)3] = method;
                if (args != null && args.Length > 0) rpc[(byte)4] = args;
                PhotonNetwork.RaiseEvent(200, rpc,
                    new RaiseEventOptions { Receivers = ReceiverGroup.Others },
                    SendOptions.SendReliable);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] RaiseRpcOthers: " + ex.Message);
            }
        }
    }
}
