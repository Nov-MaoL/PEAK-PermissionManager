# Changelog

## 1.0.7

- 新增全局开关「反炸房」（`General.AntiGrief`，默认关；房主窗口内可勾）：开启后拦截未授权的 `RPCEndGame` / `RPCEndGame_ForceWin` / `RPCA_Die` / `RPCA_SetDead` / `RPCA_PassOut` / `RPCA_Zombify`；不管石化值
- 状态类 RPC 回退重做：未授权 RPC 先生效，0.4 秒后按「当前状态 vs 改前快照」的差值修正，之后每 1.5 秒兜底重发（差值未变不重发），回退成功即停，10 秒超时；石化走绝对值 `RPC_SyncPetrify`
- 伪房主打开后原版玩家列表的踢人按钮不再被永久隐藏
- 删除生物相关功能：「清理模组生物」按钮与 `CreatureCleanup`、`SpawnGatePatch`、`MobSpawn` 界面/校验
- `RpcRevert` 移除 `RPCA_ReviveAtPosition` 的位置回退

### English

- Added global "Anti-grief" toggle (`General.AntiGrief`, default off) gating the anti-cheat RPC guards (petrify excluded).
- Reworked status revert: snapshot diff, 0.4s default + 1.5s fallback retries, stop on success, 10s timeout; petrify uses absolute sync.
- Pseudo-host now re-enables the vanilla player-list kick button.
- Removed creature cleanup / SpawnGate / MobSpawn; removed RPCA_ReviveAtPosition position revert.

## 1.0.6

- 默认权限配置改成每项一个 true/false（`[DefaultPermissions]` 段：`Teleport`、`Status`、`ItemSpawn`、`Kick`、`PseudoHost`），不再用逗号字符串；改动实时生效

### English

- Default permissions are now individual booleans under `[DefaultPermissions]` (Teleport / Status / ItemSpawn / Kick / PseudoHost) instead of a comma-separated string; changes apply live.

## 1.0.5

- 新增配置项 `General.DefaultPermissions`：可设置「没有单独配置过的玩家」默认拥有的权限（逗号分隔 `Teleport,Status,ItemSpawn,Kick,PseudoHost`，`None` 表示全关；默认 `ItemSpawn`），改动后实时生效
- 权限窗口的「清除」/ 默认显示、权限快照、`HasElevated` 都跟随该配置

### English

- New config `General.DefaultPermissions`: default permissions for players without an explicit entry (comma separated; `None` = none; default `ItemSpawn`), applied live.

## 1.0.4

- 反作弊类 RPC 守卫对齐本地 SummitWatchCN watchlist：补上 RPCA_PassOut / RPCA_Zombify / RPCEndGame_ForceWin 的拦截（房主、角色 owner 自己、被吃情形、有 Status 权限仍放行）；只拦截，不做拉黑/踢人

### English

- Anti-cheat RPC guards aligned with SummitWatchCN watchlist: added RPCA_PassOut / RPCA_Zombify / RPCEndGame_ForceWin; block only (no blacklist/kick).

## 1.0.3

- 结束游戏（RPCEndGame）拦截参考 SummitWatchCN.CursorFix 的结算守卫：除房主与管理员外，正常结算也放行（发起角色在结算点/山顶/传送门/最后进度点、迷你局、天底 inNadir），不再误伤正常结算；「全员阵亡」不作为放行条件

### English

- RPCEndGame guard now matches SummitWatchCN.CursorFix: allow legitimate settlement (settlement point / mini run / inNadir) in addition to host and admins; all-dead is not a pass condition.

## 1.0.2

- 触发键默认改为 **P**；窗口底部新增「修改触发键」，点一下按下任意键即可改（Esc 取消），也支持鼠标键
- 触发键仍可在配置文件 `MenuKey` 里填写任意按键名

### English

- Default trigger key is now **P**; added a "Change trigger key" button to the window to bind any key (or mouse button).

## 1.0.1

- 每日自动发布：检测到新提交。

### English

- Daily automated release.

## 1.0.0

首个公开发布版本。

- 房主端 F10 权限管理：传送 / 状态 / 物品生成 / 踢房 / 伪房主，逐玩家勾选；「管理员」一键全开并可委托管理其他玩家权限
- 非房主模组的房主专属 RPC / 握手协议由房主按权限代播（PEAK_MENU、SimpleTeleportFix、So_Fly、Self_to_Shelf、PEAK_Blow_Darts、PEAK_Skygear、PeakTrolls 等适配）
- 状态/传送类无校验 RPC 守卫：未授权时房主端跳过并广播反向 RPC 回退状态/位置
- 伪房主兜底、清理模组生物按钮、SecureChannel 单播授权状态（Hello 112 / State 113）

### English

- First public release.

## 1.16.0

- 移除 DLL 签名自校验（TamperCheck / .sig / .sha256 / 构建哈希目标）：对逆向与作弊无实际作用，只增加维护成本。
- 移除 SecureChannel 的 RSA-OAEP 加密：授权状态改为 TargetActors 单播明文 { "hp2", proto, granted, hostAllows, hostVersion, permMask }（仍只认 sender == MasterClient）；协议版本号与管理员指令/权限快照保留。

### English

- Remove DLL signature self-check and SecureChannel RSA-OAEP encryption; permission state is unicast plaintext (sender==master enforced).

## 1.15.1

- 删除 TeleportWatch（传送自己不管了）：移除位置监控与各处 Allow 钩子。

### English

- Remove TeleportWatch (self-teleport is no longer handled).


## 1.15.0

- 房主端位置监控 TeleportWatch：未授权（没有 Teleport 权限）的玩家位置跳变超过 8m / 0.25s → 房主广播 WarpPlayerRPC 拉回上一个合法位置。放行的传送（RPCA_ReviveAtPosition / WarpPlayerRPC 代播 / PEAK_MENU 193）会抑制 2.5s。

### English

- Host-side TeleportWatch: revert unauthorized position jumps (local WarpPlayer cheats) via WarpPlayerRPC.


## 1.14.1

- 修复权限名显示 perm.Default：Perm.Default 与 Perm.ItemSpawn 同值，enum.ToString() 返回了 Default 导致找不到翻译；改用显式名字表 PermissionStore.NameOf()（UI / 日志 / 名单序列化都用它）。

### English

- Fix permission label showing perm.Default (enum name collision with ItemSpawn); use explicit flag-name table.


## 1.14.0

- 房主端「改前快照 + 反向广播回退」：对无校验的状态/传送类 RPC（RPCA_Stick / RPC_SyncPetrify / RPCA_PassOut / RPC_EnableThorn / RPC_DisableThorn / SyncStatusesRPC / SyncAfflictionsRPC / RPCA_ReviveAtPosition / RPCA_Zombify），sender 不是房主、不是角色 owner、也没有对应权限（Status/Teleport）时，跳过本机执行并广播反向 RPC 把其它客户端的状态/位置退回改前值（不依赖对端装 HostPermission）。

### English

- Host-side pre-change snapshot + reverse broadcast revert for unvalidated status/teleport RPCs.


## 1.13.2

- 移除「复活」权限项（没装 HostPermission 的端拦不住，和其它守卫一样）；Perm.Revive 不再进 AllFlags/All/Default，RPCA_ReviveAtPosition 守卫删除；权限快照恢复为只发管理员。勾选项现在为：传送/状态/物品生成/踢房/伪房主。

### English

- Remove the Revive permission option (cannot be enforced on clients without this mod); snapshot broadcast back to admin-only.


## 1.13.1

- 复活权限真正生效：给 Character.RPCA_ReviveAtPosition 加守卫（原来它没有任何权限门控，复活类模组直接调它）；房主端查 PermissionStore，客户端查本机 LocalPerms / 房主下发的权限快照。
- 权限快照改为发给所有已握手客户端（原来只给管理员）。

### English

- Revive permission now gates RPCA_ReviveAtPosition on host and handshaked clients; permission snapshot broadcast to all handshaked clients.


## 1.13.0

- 管理员委托管理：被设为管理员（拥有全部权限）的玩家，可在自己的 F10 窗口里管理其他玩家的权限（通过 SecureChannel 指令 114/权限表 115 与房主同步，房主校验管理员身份后落盘）。
- 「踢人」改名「踢房」。

### English

- Admin delegation: players with all permissions can manage other players' permissions from their F10 window (synced to the host via channel events 114/115). Kick renamed to Kick Room.


## 1.12.1

- 移除「生物生成」权限选项（只对装了本模组的端生效，限制不了全房）；Perm.All 与权限勾选列表不再包含它（保留枚举位仅兼容旧名单）。
- UI：窗口加宽到 900、深色不透明底 + 白色文字（对比度提高），右侧按钮不再被裁。

### English

- Remove the 'Mob spawn' permission option; UI widened to 900 with opaque dark background and bright text.


## 1.12.0

- 伪房主权限改为每个玩家的独立权限位（Perm.PseudoHost，第 7 个勾选项「伪房主」），只对握手成功的玩家显示；移除房主端全局「允许被授权玩家启用伪房主」开关。State 里的 hostAllows 改为该玩家的 PseudoHost 权限位。

### English

- Pseudo-host is now a per-player permission (shown only for handshaked players); the global host toggle is removed.


## 1.11.0

- SecureChannel 协议 v2：事件码 112/113，`hp2` 信封 + proto + 模组版本号；不兼容旧版格式（项目从未发版），只保证向前兼容未来的新版本（信封只追加字段）。双方版本不一致会打日志提示。

### English

- SecureChannel protocol v2 envelope (hp2 + proto + version); forward-compatible with future versions only.


## 1.10.1

- SecureChannel 事件码从 247/248 改为 112/113（实测 Photon 服务器不转发 247/248）；Hello 只在首次握手时打日志。

### English

- SecureChannel event codes changed to 112/113 (247/248 were not delivered); log Hello only on first handshake.


## 1.10.0

- 清理模组生物（房主端 F10 窗口按钮）：伪造所有权（照 Scrap_Clean）后删除模组生成的生物；跳过房间对象、场景对象、道具、玩家角色与房主（游戏原生）生成的生物。
- 新增 RPC 守卫：RPCA_Die / RPCA_SetDead / RPC_PetrifyInstantly（无权限发送者拦截，房主/本人/角色拥有者/被吃情形/Status 放行）；RPCEndGame（仅房主或管理员放行）。

### English

- Host-side 'Clean mod creatures' button (ownership forgery, skips room/scene/items/players/host-created); RPC guards for RPCA_Die/RPCA_SetDead/RPC_PetrifyInstantly/RPCEndGame.


## 1.9.2

- SimpleTeleportFix 不再豁免：HostPermission 伪装其握手/代执行时要求「传送 Teleport」权限；房主端已装 SimpleTeleportFix 时仍由原生模组接管（本模组跳过）。

### English

- SimpleTeleportFix is gated by the Teleport permission again; when the host has the original mod installed it keeps handling the protocol.


## 1.9.1

- 移除旧版兼容：删除 HpCrypto 与房间属性 hp.granted/hp.pseudohost 读取回退，授权状态只走 SecureChannel（Hello 247 / State 248）。

### English

- Remove legacy room-property compatibility; authorization only via SecureChannel.


## 1.9.0

- 私密通道 SecureChannel：客户端每 1.5s 向房主发 Hello(247) 自己的 RSA-2048 公钥；房主用该公钥 RSA-OAEP 单播加密 State(248) granted|hostAllows；客户端只接受 Sender==MasterClient，解密后驱动伪房主。
- 授权名单不再写入房间属性（不再对全房间可见）。

### English

- Private host-client channel: per-client RSA-OAEP state delivery via Hello(247)/State(248); grant list no longer published in room properties.


## 1.8.0

- 自校验升级为 RSA-SHA256 签名：公钥内嵌、构建后私钥签名生成 HostPermission.sig（有 .sig 时优先验签，其次才退回 .sha256）。
- 房间属性通道加密：hp.granted / hp.pseudohost 改用 AES-256-CBC + HMAC-SHA256 封装（前缀 e1:），旧版明文仍可读。SimpleTeleportFix 协议不加密。

### English

- RSA-SHA256 code signature verification (embedded public key, detached .sig); encrypted hp.granted/hp.pseudohost room-property channel.


## 1.7.0

- 伪房主开关：房主端新增「允许被授权玩家启用伪房主」（PseudoHost.HostAllow，写入房间属性 hp.pseudohost）；玩家端新增「启用伪房主」（PseudoHost.ClientUse，默认 true，等待房主授权后自动开启）。
- 模组自校验：启动时 SHA-256 校验 HostPermission.dll 与同目录 HostPermission.sha256，不一致则停用并报错。

### English

- Host/client toggles for pseudo-host (hp.pseudohost room property); self-integrity SHA-256 check of the DLL.


## 1.6.4

- 伪房主守卫收敛：只保留 7 个确认的「房主专属广播/回包」入口（SoFly/ShelfToShelf/Skygear/BlowDarts BroadcastNow/BroadcastConfigNow、PeakTrolls HostPush、SimpleTeleportFix HandlePing、PEAK_MENU TeleportNetwork.Receive）。上一版误把 OnEvent/Update/OnJoinedRoom/OnMasterClientSwitched/Tick 等模组客户端正常逻辑也拦了，已移除。

### English

- Narrow pseudo-host guard to 7 host-only broadcast/reply entry points; drop the over-broad 101-entry list.


## 1.6.3

- 伪房主守卫覆盖全部原模组的 Host 侧入口（101 个类型.方法，来自各适配器 InstallBlocks 清单 + PEAK_MENU/SimpleTeleportFix），PseudoHost.Active 时跳过它们的广播/回包/状态推送。

### English

- Pseudo-host reply guard now covers all host-side entry points of the supported mods (101 targets).


## 1.6.2

- 伪房主回包守卫：伪房主客户端（PseudoHost.Active）跳过原模组的房主广播/握手回包入口（So_Fly HostHandshake.BroadcastNow、SimpleTeleportFix HostRelay.HandlePing、PEAK_Skygear FlightNet.BroadcastNow、Self_to_Shelf ShelfToShelfNetProxy.BroadcastNow），握手应答只由真房主 / HostPermission 发出。

### English

- Pseudo-host clients skip host-side handshake reply/broadcast paths of installed mods so only the real host answers handshakes.


## 1.6.1

- 伪房主名单（房间属性 hp.granted）只包含拥有默认之外权限的玩家；仅把默认的 物品生成/复活 关掉的人不再进入伪房主名单。

### English

- The pseudo-host list (hp.granted) now includes only players with permissions beyond the default (ItemSpawn | Revive).


## 1.6.0

- 权限重构：原「生成 Spawn」拆分为 **物品生成 ItemSpawn**（默认放行）、**复活 Revive**（默认放行）、**生物生成 MobSpawn**（默认禁止）；移除「模组协议 Mods」总权限，各适配器请求按语义并入 传送 / 状态 / 物品生成 / 生物生成 / 踢人。
- 新增 SpawnGatePatch：拦截客户端 Photon Instantiate（事件 202）：0_Items/ 物品按 ItemSpawn，MushroomZombie / Scoutmaster / Tornado / Beetle / BeeSwarm / GhostBall 等生物按 MobSpawn 校验（未授权直接拦掉，房主自己不受影响）。
- 默认权限：未配置玩家 = ItemSpawn | Revive；清除 重置为默认，管理员 = 全权限。旧名单里纯 SteamID 行仍按管理员读入。

### English

- Split Spawn into ItemSpawn (default allow) / Revive (default allow) / MobSpawn (default deny); removed the generic Mods permission and mapped adapter requests to concrete categories; added a Photon Instantiate gate for creature/item prefabs.


## 1.5.1

- 物品生成权限把关：RPC_SpawnItemInHandMaster（ItemSpawnerEnhanced / CharacterItems.SpawnItemInHand）与 InstantiateAndGrabRPC（PEAK_MENU 物品生成 / GameUtils.InstantiateAndGrab）现在需要「生成 Spawn」权限，未授权发送者的请求被房主端拦掉。

### English

- Gate item-spawn RPCs (RPC_SpawnItemInHandMaster, InstantiateAndGrabRPC) behind the Spawn permission.


## 1.5.0

- 权限细化：每名玩家可单独开关 传送 / 状态 / 生成 / 踢人 / 模组协议 五项权限，另有「管理员」一键全开与「清除」。
- 界面支持多语言（auto / zh-CN / zh-TW / en，配置项 Language）。
- 旧版纯 SteamID 名单自动按管理员（全部权限）读入。

### English

- Per-player granular permissions (Teleport / Status / Spawn / Kick / Mod protocols), one-click Admin/Clear, and localized UI (zh-CN / zh-TW / en).


## 1.4.4

- SimpleTeleportFix 豁免权限限制：它的握手（198/197）与代执行请求（199）不再检查授权名单，任何人可用；原模组已装时的闸门也直接放行。

### English

- SimpleTeleportFix is exempt from the permission whitelist: its handshake and relay requests are always accepted.


## 1.4.3

- 11 个协议适配器补齐房主权限闸门（房主装了原模组时只拦需要房主权限的请求，其余交还原模组）。
- 伪房主在 Enabled=false 时不再生效。

### English

- Add host-authority gates for the 11 protocol adapters; PseudoHost respects the Enabled toggle.


## 1.4.2

- 房主已装原模组时：只拦「需要房主权限」的请求入口（未授权发送者的请求直接跳过；已授权放行给原模组执行），握手/广播/本地玩法照常交还原模组。
- 新增 HostAuthorityGates：PEAK_MENU 193/194、SimpleTeleportFix 199、PEAK_Skygear 172/4、PeakTrolls 173/201|202、Self_to_Shelf 163/3、PEAK_Blow_Darts sub4。

### English

- When installed: only gate host-authority request handlers behind the grant list; leave handshake/broadcast/local play to the original mod.


## 1.4.1

- 房主本地已装原模组时不再拦截它的握手/广播，完全交还原模组；只在房主没装时做握手伪装与代执行。不再尝试复刻原模组「不需要房主权限」的玩法逻辑。

### English

- When the host has the original mod installed, leave its handshake/broadcast to the original mod (no interception). Spoof/relay only when the host lacks the mod.


## 1.4.0

- 新增 11 个协议适配器：PEAK-MX、OnTheLookout、RollOfTheScout、AntiCheatContinuum、Thunderfen、Trapped_Luggage、PEAK_Points_Challenge、LastFlight、Save_Manager_Continued、Toozys_Minigames、Q_HunterMode_CN（握手伪装 + 已安装拦截 + 部分代执行）。
- 已安装拦截改为首个 Update 时安装（避免其他插件尚未加载时检测不到）。

### English

- Add 11 protocol adapters; installed-plugin blocking now installed on first Update.


## 1.3.0

- 新增 PEAK_Skygear（事件 172 协议 117）与 PeakTrolls（事件 173 + ptrolls/ptrolls_cfg 属性）的握手伪装；Skygear sub4 生成已拆包降落伞、PeakTrolls 201/202 代执行。

### English

- Handshake spoof + host relay for PEAK_Skygear (172/117) and PeakTrolls (173).


## 1.2.0

- 新增 So_Fly（146）、Self_to_Shelf（163）、PEAK_Blow_Darts（180-199 哈希）的握手伪装；房主装了对应模组时拦截其原握手/广播。

### English

- Handshake spoof for So_Fly, Self_to_Shelf, PEAK_Blow_Darts; block their own handshake/broadcast when installed on host.

## 1.1.0

- 自制握手协议模组：伪造握手 + 接管（PEAK_MENU 193/194、SimpleTeleportFix 197/198/199）。
- 客户端伪房主兜底：被授权时本机 IsMasterClient 变 true。
- 授权名单通过房间属性同步到客户端。

### English

- Spoof handshakes and take over host-side requests for PEAK_MENU (193/194) and SimpleTeleportFix (197/198/199).
- Client-side pseudo-host fallback when granted.
- Grant list synced to clients via room properties.

## 1.0.0

- 初版：房主权限管理窗口（F10）、授予/撤销、代执行全端校验房主权限的 RPC。

### English

- Initial release: host permission window (F10), grant/revoke, relay of host-only RPCs.
