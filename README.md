# StackPerf — 堆叠家具约束烘焙 mod

针对 gogh（Focus with Your Avatar）高层家具堆叠卡顿的修复。
v2.0.0 = **本 mod 1.x 的互操作加固/配置/日志基建** ⊕ **ConstraintBaker（kasa）
的烘焙判据**：<https://github.com/luminelcy/gogh-ConstraintBaker>

## 根因（已实证）

- 游戏用 `RoomPlaceZoneIdLinkage` 给每个子物件挂 `ParentConstraint`（绑到父物件的
  放置区）。堆 N 层 = N 个约束串成深链，**每帧全部求值**。
- 本机实测（同一塔房间）：254 个约束醒着 **7 fps**，全部睡着 40 fps；全睡 109 fps。
- GoghPerf 的"动过的永远不睡"在塔房间里永远判定为在动 → 永远醒着 → 卡。

## v1 方案暴露的三个问题（用户实测反馈，均已定位到代码级根因）

1. **旋转君被冻结**：它的旋转走"约束源 → 约束输出"，v1 场景级休眠把输出睡死 →
   不动；放开又因整链求值回卡。
2. **角色不能动、不能交互**：v1 全场景扫描把**头像自己的 `ParentConstraint`**
   （`AvatarTransformChanger._parentConstraint`，dump 实锤 + 日志实锤
   `S_HomeScene: tracking 1 (1 asleep)`）也睡了——头像位姿靠该约束传递，睡后
   transform 永不变化 → "动了才醒"永不触发 → 死锁。
3. **全静止后交互失效**：任何"游戏移动 source、由约束携带位姿"的交互路径，睡死后
   同样无唤醒契机。

## v2 的策略（合并 ConstraintBaker，判据全部朝"保留约束"保守失效）

| 关卡 | 规则 | 挡住什么 |
|---|---|---|
| 范围 | 只扫 `SceneContext/RoomObjectParent` 子树 | 头像/相机/预览根本进不了视野 |
| 节点名 | 必须叫 `*_Constraint`（游戏 `BuildParentConstraintName` 生成） | 头像等杂项约束永不触碰 |
| 结构 | `sourceCount == 1`、source 与物品根（`P_RoomItem_*`/`P_RoomBase_*`）齐全 | 结构异常 → 保留 |
| 马达 | source 所属物品**自己的子树**（排除 `RoomItemsParent` 下的堆叠负载）含 `Animator` 或旋转马达 `RoomItemAnimatorRotationBehaviour` → **永久保留** | 旋转君本体、它上面塔的第一层：转起来正确 |
| 其余 | **烘焙**：快照"源在节点父空间的位姿"→ `enabled = false`，位姿由层级携带（刚体运动不改相对位姿，拖动/编辑旋转/被马达带着整塔转都不致失效） | 深链求值 → 静态零成本 |
| 看门狗 | 每 5 秒核对快照，漂移 = 判据漏掉的运动源 → **恢复 + 永久保留**（自愈不振荡） | 兜底一切未知交互 |

附加规则：**别人（游戏拖拽/其他 mod）已禁用的约束不插手**；被外部重新启用的下轮
重扫自动重新分类。与 ConstraintBaker 同装语义兼容（双方都朝"保留"失效），但
**装一个就够**。

## 快捷键 / 日志

- **F9**：烘焙开/关（关 = 恢复全部已烘焙约束；开 = 立即重扫再烘）。
- 场景日志：`scene 'S_RoomScene': baking static stacking constraints` /
  `no 'SceneContext/RoomObjectParent' -> StackPerf idle`。
- 分类日志（数量变化时）：`bake: 490 baked / 12 kept alive`。
- 每 10 秒：`baked X / kept Y / recovered Z | frame avg N ms`。
- 漂移恢复：`pose drift on a baked constraint, restored and kept: <节点名>`（Warning）。
- 错误日志 60 秒限频，重扫/看门狗计时器 `finally` 强制推进——任何异常都不会刷屏。

## 配置（`UserData\MelonPreferences.cfg` 的 `[StackPerf]` 段，首次启动生成；
旧 `[GoghStackPerf]` 段为改名前遗留，已作废可删除）

| 键 | 默认 | 说明 |
|---|---|---|
| Enabled | true | 总开关（关掉会恢复全部已烘焙约束） |
| RescanSeconds | 3.0 | 重扫间隔（新放置/外部改动的跟进） |
| WatchdogSeconds | 5.0 | 漂移核对间隔 |
| PositionEpsilon | 0.0001 | 源位姿漂移容差（米，节点父空间） |
| RotationEpsilonDeg | 0.05 | 源姿态漂移容差（度） |
| LogStats | true | 每 10 秒输出统计 |

## 版本历史

- **改名（2026-09-25）**：`GoghStackPerf` → **`StackPerf`**，同步改 MelonInfo
  显示名、DLL 文件名、日志前缀、配置段名与命名空间；旧 `[GoghStackPerf]`
  配置段作废。
- **v2.0.0（当前）**：合并 ConstraintBaker 烘焙判据（范围/节点名/结构/马达保留/
  漂移看门狗，来源 kasa，已致谢），修复 1.x 的三个死锁（旋转君冻结、头像冻结、
  交互失效）；只处理 `ParentConstraint`（dump 证实游戏零使用其余约束类型，
  Rotation/Scale/Aim/LookAt 在本构建 class pointer = 0）；统计改为
  `baked/kept/recovered`；F9 语义改为烘焙开/关；移除指纹/wake-all/Idle 计时。
- **v1.0.3**：1.x 末版——加入**约束输入源指纹**（`IConstraint.sourceCount` /
  `GetSource(i).sourceTransform`，成员名以 gogh AnimationModule 为准）缓解旋转类
  死锁（已被 v2 判据取代）。
- **v1.0.2**：`RotationConstraint` 等类型在本构建无运行时类 →
  `Il2CppType.From(t, false)` 跳过 + 每类型独立容错（单类型失败不再中断重扫）。
- **v1.0.1**：泛型 `FindObjectsByType<T>` 在本游戏 `MethodInfoStoreGeneric` 静态
  初始化 NRE → 非泛型重载 + `Il2CppType.From` + `Il2CppObjectPool.Get<T>` 包装
  （冷缓存元素是基类包装，`as` 会静默失败）。
- **v1.0.0**：初版（场景级指纹休眠 + wake-all，存在 1.x 三大死锁，已废弃）。
- 错误加固（1.x 沿用至今）：重扫计时 `finally` 推进、错误 60 秒限流、指针键 +
  Unity fake-null 判活（防销毁后指针复用）。

## 构建 / 安装

```
dotnet build -c Release
copy bin\Release\net6.0\StackPerf.dll "<gogh>\Mods\"
```

重启游戏生效。只操作运行时组件的 `enabled`，**不碰存档数据**。

工程：本仓库（net6.0；仅引用 MelonLoader\net6 与
Il2CppAssemblies 下的引擎程序集——**不引用任何游戏程序集**，马达按 il2cpp 类名
运行时识别，游戏更新不易震碎本 mod）。
