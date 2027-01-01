using System;
using System.Collections.Generic;
using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace HostPermission
{
    /// <summary>
    /// 房主端「改前快照 + 反向广播回退」守卫：
    /// 未授权状态 RPC 先照常执行（房主本机也生效，状态一致），0.4s 后按「当前状态 vs 改前快照」
    /// 计算差值并广播修正 RPC；之后若状态仍与改前不一致，每 1.5s 才兜底重发一次；
    /// 若算出来的差值和上次发出的一模一样（房主本机状态没变过，说明上次的包还在路上/已生效），不重发，避免双扣。
    /// 状态回到改前即停，10 秒超时丢弃。
    /// </summary>
    internal static class RpcRevert
    {
        private sealed class Pending
        {
            internal int ViewId;
            internal float[] Before = Array.Empty<float>();
            internal int BeforePetrify;
            internal bool BeforePassedOut;
            internal float DefaultDue;
            internal float Deadline;
            internal float LastSentAt;
            internal int Tries;
            internal bool HasSent;
            internal float[]? LastDelta;
            internal bool LastPetrifyDiff;
            internal bool LastPassedDiff;
        }

        private static readonly List<Pending> Pendings = new List<Pending>();
        private const float DefaultDelaySeconds = 0.4f;
        private const float DeadlineSeconds = 10f;
        private const float RetryIntervalSeconds = 1.5f;
        private const int MaxTries = 5;

        internal static bool TryHandle(int viewId, string method, object[]? args, Photon.Realtime.Player sender)
        {
            try
            {
                if (!Plugin.Enabled.Value) return false;
                if (!HostState.IsRealMaster || !PhotonNetwork.InRoom) return false;
                if (sender == null || sender.IsLocal || sender.IsMasterClient) return false;

                bool isStatus = method == "RPCA_Stick" || method == "RPC_SyncPetrify" || method == "RPCA_PassOut"
                                || method == "RPC_EnableThorn" || method == "RPC_DisableThorn"
                                || method == "SyncStatusesRPC" || method == "SyncAfflictionsRPC"
                                || method == "RPCA_Zombify";
                if (!isStatus) return false;

                PhotonView? view = PhotonNetwork.GetPhotonView(viewId);
                if (view == null) return false;
                Character? ch = view.GetComponent<Character>();
                if (ch == null) return false;
                if (view.OwnerActorNr == sender.ActorNumber) return false;   // 角色 owner 自己的正常同步/动作

                if (PermissionStore.Has(sender, Perm.Status)) return false;

                // ---- 改前快照 ----
                CharacterAfflictions? aff = ch.refs != null ? ch.refs.afflictions : null;
                float[] before = new float[CharacterAfflictions.NumStatusTypes];
                if (aff != null && aff.currentStatuses != null) before = (float[])aff.currentStatuses.Clone();
                int beforePetrify = ch.data != null ? ch.data.petrifyAmount : 0;
                bool beforePassedOut = ch.data != null && ch.data.passedOut;

                float now = Time.unscaledTime;
                Pendings.Add(new Pending
                {
                    ViewId = viewId,
                    Before = before,
                    BeforePetrify = beforePetrify,
                    BeforePassedOut = beforePassedOut,
                    DefaultDue = now + DefaultDelaySeconds,
                    Deadline = now + DeadlineSeconds,
                });

                Plugin.Log.LogInfo($"[hostpermission] 拦截未授权的 {method}（目标 {ch.name}），来自 {sender.NickName} ({sender.UserId})，等待按当前状态差值回退");
                return false;   // 先让原 RPC 在所有端（含房主）生效，再由 Tick 按差值修正
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] RpcRevert: " + ex);
                return false;
            }
        }

        /// <summary>按当前状态 vs 改前快照计算差值。返回 false 表示状态等于改前（回退成功 / 无需修正）。</summary>
        private static bool ComputeDiff(Character ch, Pending p, out float[]? delta, out bool petrifyDiff, out bool passedDiff)
        {
            delta = null;
            petrifyDiff = false;
            passedDiff = false;
            bool any = false;

            CharacterAfflictions? aff = ch.refs != null ? ch.refs.afflictions : null;
            if (aff != null && aff.currentStatuses != null && aff.currentStatuses.Length == p.Before.Length)
            {
                var d = new float[p.Before.Length];
                bool anyStatus = false;
                for (int i = 0; i < p.Before.Length; i++)
                {
                    float v = p.Before[i] - aff.currentStatuses[i];
                    if (Math.Abs(v) > 0.0001f) { anyStatus = true; d[i] = v; }
                }
                if (anyStatus) { delta = d; any = true; }
            }
            if (ch.data != null)
            {
                petrifyDiff = ch.data.petrifyAmount != p.BeforePetrify;
                passedDiff = ch.data.passedOut != p.BeforePassedOut && !p.BeforePassedOut;
                any |= petrifyDiff || passedDiff;
            }
            return any;
        }

        private static bool SameAsLast(Pending p, float[]? delta, bool petrifyDiff, bool passedDiff)
        {
            if (!p.HasSent) return false;
            if (petrifyDiff != p.LastPetrifyDiff || passedDiff != p.LastPassedDiff) return false;
            float[]? last = p.LastDelta;
            if (last == null || delta == null) return last == null && delta == null;
            if (last.Length != delta.Length) return false;
            for (int i = 0; i < last.Length; i++)
                if (Math.Abs(last[i] - delta[i]) > 0.0001f) return false;
            return true;
        }

        /// <summary>每帧调用：0.4s 默认回退；之后 1.5s 间隔兜底；差值没变（上次包还在路上）不重发；10 秒超时。</summary>
        internal static void Tick()
        {
            if (Pendings.Count == 0) return;
            if (!PhotonNetwork.InRoom) { Pendings.Clear(); return; }
            float now = Time.unscaledTime;
            for (int i = Pendings.Count - 1; i >= 0; i--)
            {
                Pending p = Pendings[i];
                if (now > p.Deadline) { Pendings.RemoveAt(i); continue; }
                if (now < p.DefaultDue) continue;
                if (p.HasSent && now - p.LastSentAt < RetryIntervalSeconds) continue;

                PhotonView? view = PhotonNetwork.GetPhotonView(p.ViewId);
                Character? ch = view != null ? view.GetComponent<Character>() : null;
                if (ch == null) { Pendings.RemoveAt(i); continue; }

                bool any = ComputeDiff(ch, p, out float[]? delta, out bool petrifyDiff, out bool passedDiff);
                { var cur = ch.refs?.afflictions?.currentStatuses; int cnt = 0; if (cur != null) for (int k = 0; k < cur.Length; k++) if (Math.Abs(cur[k] - p.Before[k]) > 0.0001f) cnt++; Plugin.Log.LogDebug($"[hostpermission] diffcheck any={any} changedIdx={cnt} petrify={ch.data?.petrifyAmount}/{p.BeforePetrify} passed={ch.data?.passedOut}/{p.BeforePassedOut}"); }
                if (!any)
                {
                    // 状态已经等于改前快照 → 回退成功，不再兜底
                    Pendings.RemoveAt(i);
                    continue;
                }

                // 算出的差值和上次发的一模一样 → 上次修正包还在路上/已生效，不重发（避免双扣）
                if (SameAsLast(p, delta, petrifyDiff, passedDiff)) continue;

                if (delta != null)
                {
                    var sb = new System.Text.StringBuilder();
                    for (int k = 0; k < delta.Length; k++) if (Math.Abs(delta[k]) > 0.0001f) sb.Append(k).Append("=").Append(delta[k].ToString("F3")).Append(" ");
                    Plugin.Log.LogInfo($"[hostpermission] 回退 delta: {sb}");
                    RaiseRpcAll(p.ViewId, "RPC_ApplyStatusesFromFloatArray", new object[] { delta });
                }
                if (petrifyDiff) RaiseRpcAll(p.ViewId, "RPC_SyncPetrify", new object[] { p.BeforePetrify });
                if (passedDiff) RaiseRpcAll(p.ViewId, "RPCA_UnPassOut", null);

                p.HasSent = true;
                p.LastDelta = delta;
                p.LastPetrifyDiff = petrifyDiff;
                p.LastPassedDiff = passedDiff;
                p.Tries++;
                p.LastSentAt = now;
                if (p.Tries >= MaxTries) { Pendings.RemoveAt(i); continue; }
                if (p.Tries == 1)
                    Plugin.Log.LogInfo($"[hostpermission] 已广播反向回退（第 1 次，按当前差值）。");
                else
                    Plugin.Log.LogInfo($"[hostpermission] 检测到状态仍与改前不一致，兜底重发反向回退（第 {p.Tries} 次，按当前差值）。");
            }
        }

        /// <summary>以房主(master)身份向全体（含房主自己）广播一条 RPC：直接走 PUN 的 PhotonView.RPC，
        /// 由库自己生成标准 RPC 事件包（viewId / timestamp / method / args / prefix 都按 PUN 的格式）。</summary>
        private static void RaiseRpcAll(int viewId, string method, object[]? args)
        {
            try
            {
                PhotonView? view = PhotonNetwork.GetPhotonView(viewId);
                if (view == null)
                {
                    Plugin.Log.LogDebug($"[hostpermission] RaiseRpcAll: view {viewId} not found for {method}");
                    return;
                }
                if (args == null || args.Length == 0) view.RPC(method, RpcTarget.All);
                else view.RPC(method, RpcTarget.All, args);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogDebug("[hostpermission] RaiseRpcAll: " + ex);
            }
        }
    }
}