# The Escapists 2 LAN Mod — 开发指南

## 首要开发要求：以原版客户端依赖的服务器行为为准

**先查原版联机模块从 Photon 和房主分别收到什么、按什么顺序处理、收到后更新什么状态，再决定 LAN 要实现什么。** 原版客户端的接收代码和实际联机行为是依据；现有 Mod 只是实现，不是规范。不要从 HUD、转圈或物品消失等表象直接猜补丁，也不要把 TCP 连通当成原版入房成功。

- **Photon 提供房间与传输语义。** LAN 只替代合作路径实际依赖的部分：入房结果、actor 名单及属性、主机身份、房间属性、加入/离开/活跃通知、消息投递与缓存语义、共同网络时间。不做房间发现，不复刻 Photon 云服务或 Steam/Crossplay 大厅。
- **房主提供玩法状态。** 监狱时间、加载进度、角色所有权、任务和物品沿用原版房主权威逻辑、快照和 RPC。Mod 负责让请求到达、回复送回、引用能解析；不另造任务/物品协议，不跳过原版加载门槛，也不靠改显示掩盖同步错误。
- **先找第一个分歧。** 沿原版发送点和接收点记录发送者、接收者、数据/属性、到达顺序、前置状态与后续回调。能实测时，对照原版与 LAN 的同一流程，从入房一路查到加载确认、管理器回复和 view ID 绑定。只修改最早不满足原版要求的地方，补对应回归；没双机验证的结果明确标为待验。
- **把生命周期和顺序当成接口的一部分。** 初始 actor 名单与 `Gamers`、`LoadStates` 必须一致，再触发原版入房回调。短线恢复只有在游戏会话仍有效、关键阶段能恢复时才保留 actor；否则走原版清理和重新入房。重启进程是新加入，不能继承旧角色或加载状态。退房后不得让 LAN patch 接管官方联机。

## 原版行为对照与 Mod 接入点

| 需要对照的行为 | 原版依据与 LAN 约束 |
|---|---|
| 入房与关卡 | [Photon 入房响应](LanMod/game_decomp/NetworkingPeer.cs#L746-L765) 初始化房间、actor 和属性；[房间回调](LanMod/game_decomp/T17NetRoomGameView.cs#L773-L783) 导入属性。当前 [LAN 插件](LanMod/LanModPlugin.cs) 用原生 Offline agent 脱离旧云连接，保留 PUN offline room，用 `EnterOfflineRoom` 注入快照。初始蓝图为 `9`，`GameState` 原版映射为 `C2`，不是 `7`；蓝图解析出 `LevelSceneName` 后才开始加载。 |
| 成员、权限与加载 | [Photon 成员和属性事件](LanMod/game_decomp/NetworkingPeer.cs#L1739-L1792) 是入离房顺序的对照。Steam ID 是平台身份，actor ID 是房间身份，view ID 是对象身份，不能互相替代。[NetUserManager](LanMod/game_decomp/NetUserManager.cs#L111-L159) 处理 Gamer 上报（事件 `11`）；[T17NetLoadSync](LanMod/game_decomp/T17NetLoadSync.cs#L521-L567) 由房主按阶段推进并发布 `LoadStates`。LAN 客机为 actor 2+、房主为 1；修补 PUN 公共和内部 Master getter，但不全局关掉 `PhotonNetwork.offlineMode`，也不让原版玩法误走单人分支。 |
| 网络时间与监狱日程 | [Photon 网络时间](LanMod/game_decomp/PhotonNetwork.cs#L488-L500) 必须在同一房间使用共同基准；当前 LAN 用房主计时估算客机偏移。[RoutineManager](LanMod/game_decomp/RoutineManager.cs#L775-L811) 仍由房主通过原版 RPC 提供监狱时间与日程相关状态。 |
| 准入、踢人与断链容忍 | 原生由服务端在分配 actor 前拒绝入房：`MaxPlayers=4`（[T17NetCreateRoomAgent](LanMod/game_decomp/T17NetCreateRoomAgent.cs#L41)）、满 4 名 Gamer 关房（[T17NetRoomManager](LanMod/game_decomp/T17NetRoomManager.cs#L108-L115)）、失败回 `OnPhotonJoinRoomFailed`（[NetworkingPeer](LanMod/game_decomp/NetworkingPeer.cs#L1264-L1313)）；踢人由服务端执行事件 `203`（[CloseConnection](LanMod/game_decomp/PhotonNetwork.cs#L1387-L1407)）；静默断链容忍是 `DisconnectTimeout=60000`（[T17NetManager](LanMod/game_decomp/T17NetManager.cs#L248)）。LAN 由房主在分配 actor 前做同样判定并回 `JoinRejected`（`Gamer` 和 `LoadStates` 只有 4 槽，第 5 个 actor 必须被拒绝而不是悬挂），收到 `203` 就断开目标 socket，KeepAlive 20s/4s、写超时 30s。 |
| 管理器数据、任务与物品 | [NetLoadManagerSync](LanMod/game_decomp/NetLoadManagerSync.cs#L32-L59) 向房主请求加载数据；[ItemManager](LanMod/game_decomp/ItemManager.cs#L1068-L1099)、[QuestManager](LanMod/game_decomp/QuestManager.cs#L1541-L1574) 用原版定向回复。收到回复或 `Finished_OK` 不代表对象引用已还原；任务快照还要[等待并按 view ID 绑定](LanMod/game_decomp/QuestManager.cs#L1659-L1770)。 |
| 选人、移动与互动 | [GlobalStart](LanMod/game_decomp/GlobalStart.cs#L1099-L1119) 预建角色 view；[T17NetworkManager](LanMod/game_decomp/T17NetworkManager.cs#L225-L312) 接收所有权请求并广播槽位绑定；[CharacterSerializer](LanMod/game_decomp/CharacterSerializer.cs#L445-L540) 通过事件 `18` 同步角色与初始状态。RPC `200`、普通视图同步 `201/206`、互动 `19`、战斗 `20` 继续走原版。LAN 从 `OpRaiseEvent` 接出、注回 `NetworkingPeer.OnEvent`（245=payload，254=sender）；保留 `All` / `Others` / `MasterClient` / 显式 actor 的投递语义，避免 ViaServer RPC 本地重复执行。 |

## 当前范围与验收

- 先跑通原版监狱双人合作：房主开局 → 客机手输 IP → 两人选不同角色 → 双向看到移动 → 完成一次共享交互。另检查两端监狱时间和日程一致、任务人物及物品可见。暂不扩展换图、房主迁移或完整的断线事件回放。
- [传输测试](LanMod/LanSessionTests.cs) 覆盖握手、路由、快照、时钟、重连替换、超时、拒绝入房、`203` 踢人、房间增量与超员裁剪；[房间属性测试](LanMod/LanRoomStateTests.cs) 验证增量和删除通知。[真实房主探针](LanMod/LanSessionGameProbe.cs) 不是第二个游戏客户端。双机验收仍需检查实际角色和对象。
- 房主开新局会建同名新房间，客机靠快照里的房间序号判断是新局：清空待处理事件和 view 绑定，按原版 `JoinRoom` 重进。建新房时清空入房缓存并裁剪超出 `MaxPlayers` 的早期连接。房间属性只在建房时发全量，之后只发变更键。
- 双机另测：加载中静默断链、已选角后客机重启并重新加入、房主退出、停止 LAN 后加入官方房间。游戏中不自动保留 actor；新客机在旧成员清理后收到快照和初始缓存。LAN 房间保留原版 `CleanupCacheOnLeave`，退房时复用原版对象与所有权清理；后续房间更新只交付变更键。LAN 游戏事件遵守原版消息队列暂停，延后还没找到根对象的子 view ID 映射，新成员加入会重置视图序列化基线。历史现场的闪退、时间为 0、一直显示熄灯、任务目标和物品不显示仍要用双机核对。
- 查 [BepInEx 日志](BepInEx/LogOutput.log) 和 [Unity 日志](TheEscapists2_Data/output_log.txt)，尽量保留两端同一次运行的副本（重启前复制）。优先记录 `GLOBALSTART_MODE`、actor、`Gamers`、`LoadStates`、管理器请求/回复和缺失的 view ID。

## 发布、运行与构建

发布构建 **0.5.7（LAN 协议 6：房间快照带房间序号，用于识别新房）**。两端退出游戏后，用同一份 [Escapists2.LAN.dll](LanMod/Escapists2.LAN.dll) 替换 [BepInEx 插件](BepInEx/plugins/Escapists2.LAN.dll)，无需改名；[GitHub Release](https://github.com/qihang518887/The-Escapists-2-LAN-Mod/releases) 的发布资产也直接使用该文件名。别覆盖现有 [winmm.dll](winmm.dll)。

Steam 登录后从主菜单操作：房主 `F9` 启动 LAN，再按 `F7` 开私人合作局；客机 `F8` 打开窗口、填 IP、`F10` 加入。放行房主 TCP `25711`。当前一份 Steam 账号不能在本机运行两个游戏实例。启动需先过「按空格键开始」；`ESCAPISTS2_LAN_AUTOHOST=1` 或 `ESCAPISTS2_LAN_AUTOJOIN=<IP>` 在主菜单后触发，`ESCAPISTS2_LAN_AUTODELAY` 控制最早触发秒数。

PowerShell 构建（游戏 Mono 使用 .NET 3.5 引用）：

```powershell
$csc='D:\Program file\build-tools\cardreserve-hotfix\roslyn\tasks\net472\csc.exe'
$refs=@('mscorlib','System','System.Core','UnityEngine','Assembly-CSharp','Photon3Unity3D') | ForEach-Object {"/reference:TheEscapists2_Data\Managed\$_.dll"}
rtk proxy $csc /nologo /noconfig /nostdlib /target:library /langversion:5 /out:LanMod\Escapists2.LAN.dll @refs /reference:BepInEx\core\BepInEx.dll /reference:BepInEx\core\0Harmony.dll LanMod\LanModPlugin.cs LanMod\LanSession.cs LanMod\LanGameplayPatches.cs
rtk proxy $csc /nologo /target:exe /langversion:5 /out:LanMod\LanSessionTests.exe LanMod\LanSession.cs LanMod\LanSessionTests.cs
rtk proxy .\LanMod\LanSessionTests.exe
```

## 发现的bug
1.已经可以正常显示人+任务，但是有些任务会显示“给 我 弄到书本”