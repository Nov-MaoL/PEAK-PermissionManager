# PermissionManager

房主端权限管理模组；客户端也装时还能开「伪房主」兜底。

GitHub: <https://github.com/Nov-MaoL/PEAK-PermissionManager>

房主按 **P**（可在窗口里点「修改触发键」改成任意键）打开窗口，给房间里的玩家授予/撤销管理权限。被授权者可以有三种方式用上房主权限：

1. **直接发房主专属 RPC 的模组**（WarpPlayerRPC / RPC_ApplyStatusesFromFloatArray 等）——房主端拦截并代播
2. **自制握手协议的模组**——房主端伪造握手成功并接管请求：
   - PEAK_MENU（193/194 + CustomProperties）
   - SimpleTeleportFix HostRelay（197/198/199）
   - So_Fly（146）、Self_to_Shelf（163）、PEAK_Blow_Darts（180–199 哈希码）
   - PEAK_Skygear（172/117：配置应答 + 生成已拆包降落伞）
   - PeakTrolls（`ptrolls` / `ptrolls_cfg` 属性握手 + 173 的 SwapRelay/StatusRelay 代执行）
   - PEAK-MX、OnTheLookout、RollOfTheScout、AntiCheatContinuum、Thunderfen、Trapped_Luggage、
     PEAK_Points_Challenge、LastFlight、Save_Manager_Continued、Toozys_Minigames、Q_HunterMode_CN
   仅在房主没装对应模组时伪装/接管；房主自己也装了时，握手/广播/本地玩法交还原模组，只拦截「需要房主权限的请求」按权限名单放行
3. **兜底**：客户端也装本模组且被授权 → 本机 IsMasterClient 变 true，点亮其它模组的房主分支（「伪房主」）

## 权限（逐玩家细化）

房主按 P，对每个玩家单独勾选：

| 权限 | 管什么 |
|---|---|
| 传送 Teleport | PEAK_MENU 传送、WarpPlayerRPC 代播、PeakTrolls SwapRelay、SimpleTeleportFix HostRelay 等 |
| 状态 Status | PEAK_MENU 状态扣减/吹箭加状态、RPC_ApplyStatusesFromFloatArray、PeakTrolls StatusRelay 等 |
| 物品生成 ItemSpawn（**默认放行**） | `RPC_SpawnItemInHandMaster` / `InstantiateAndGrabRPC`、`0_Items/` 前缀的 Photon Instantiate、Skygear 生成伞、Self_to_Shelf 等 |
| 踢房 Kick | RPC_GetKicked、AntiCheatContinuum 的 DetectionReport 等 |
| 伪房主 PseudoHost | 客户端把本机 IsMasterClient 伪装为 true（仅已握手客户端可见该项） |

- 「管理员」= 给该玩家 `Teleport | Status | ItemSpawn | Kick | PseudoHost` 全开；管理员玩家可在**自己的窗口**里管理其他玩家的权限（经房主校验后生效）
- 「清除」= 重置为默认（物品生成）
- 未配置的玩家默认 **物品生成** 放行，其余默认禁止
- 移除的旧项：复活 Revive、生物生成 MobSpawn（没装本模组的端拦不住，已从 UI 移除，枚举位保留兼容旧名单）

## 状态/传送类 RPC 守卫与回退

房主端对**无 sender 校验**的状态/传送类 RPC（`RPCA_Stick` / `RPC_SyncPetrify` / `RPCA_PassOut` /
`RPC_EnableThorn` / `RPC_DisableThorn` / `SyncStatusesRPC` / `SyncAfflictionsRPC` /
`RPCA_ReviveAtPosition` / `RPCA_Zombify`）：
- 发送者是房主、或该角色 owner 自己 → 放行（原版行为不受影响）
- 有对应权限（Status / Teleport）→ 放行
- 都没有 → 房主端改前快照 + 跳过执行 + 广播反向 RPC 把其它客户端的状态/位置退回改前值

## 名单与连接

名单保存在 `BepInEx/config/meow.hostpermission.ids`（每行 `SteamID=Teleport,Status,...`，旧版纯 SteamID 行按管理员读入）。
授权状态通过 SecureChannel 单播明文下发（客户端 Hello 112 → 房主 State 113，只认 sender == MasterClient），不再写入房间属性。

界面多语言：配置 `Language = auto / zh-CN / zh-TW / en`。

需先安装 BepInExPack_PEAK。

## 构建

```powershell
dotnet build -c Release -p:PeakGameDir="<PEAK 安装目录>" -p:OfficialRelease=true
# 内部测试版：dotnet build -c Release -p:BuildTag=internal.N
```
