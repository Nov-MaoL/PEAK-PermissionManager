using Photon.Pun;

namespace HostPermission
{
    /// <summary>
    /// 真实房主判定 —— 直接读 Photon 房间状态，绕开本模组给客户端打的「伪房主」补丁。
    /// 房主端逻辑都必须用它，不能用 PhotonNetwork.IsMasterClient（伪房主时那个是 true）。
    /// </summary>
    internal static class HostState
    {
        internal static bool IsRealMaster
        {
            get
            {
                try
                {
                    var room = PhotonNetwork.CurrentRoom;
                    var local = PhotonNetwork.LocalPlayer;
                    return room != null && local != null && room.MasterClientId == local.ActorNumber;
                }
                catch
                {
                    return false;
                }
            }
        }
    }
}
