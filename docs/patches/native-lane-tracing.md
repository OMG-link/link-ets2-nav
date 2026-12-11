# 原生车道追踪补丁

第 9 条抽样路线在汇入口 `30338224ED830080` 规划时，通用追踪进入了下游收费站 `327CD7E01AC60001`。同时，追踪使用 `RouteEdge.LanePaths` 保留的最短车道通路，遗漏了入口槽位 `1` 的实际存续分支 `53`。两项修复分开交付和验收。

## 任务一 · 在特殊结构边界结束 500 米追踪

- **适用入口。** `ComponentContinuityIndex` 的正向和反向追踪，以及 `LaneMergeOriginClassifier` 的上游溯源，在进入下一个地图组件前检查结构归属。碰到已确认的特殊结构，在靠近追踪起点的一侧边界结束。以边界之前已确认的车道事件定稿。结构边界本身不产生车道终止或汇入事件。
- **收费站和边检站。** 复用 `NearbyMapSnapshot.TollStations` 和 `BorderStationIndex` 提供的 `NearbyMapSnapshot.BorderStations`。对即将进入的组件，收费站与边检站归属直接从已完成的识别结果取得。命中任一集合即可收束追踪。沿用 [V2.4.0 收费站规则](../tasks/navigation-actions/v2.4.0.md)和 [V2.5.0 边检区规则](../tasks/navigation-actions/v2.5.0.md)。
- **环岛检测按组件记录。** 扩展 `RoundaboutMapIndex.BuildNewSectors` 的发布结果，为道路和预制件分别记录已确认属于环岛、已检测且确认属于普通组件、尚待检测完成三种状态。环岛正结果沿用 `RoadAnnotations`。资料齐备的组件在地图窗口发布前完成检测。对待完成的组件，保留该组件 UID、未闭合的检测边界和实际缺失的地图对象 UID。复用 `RoundaboutBuilder.BoundaryDependencies`、`NativeLaneSeamIndex.Get` 和现有地图对象查询，把依赖保留到具体组件。
- **按路线顺序等待，完整定稿后发布。** 环岛归属待确认时，追踪停在组件入口，规划停在首个受影响的导航动作。该动作只登记待确认状态和实际缺失的 `MissingMapObjects`，沿用 `RoadPathSource.ReportMapIssue` 等待回调。等待期间，后续动作保持未规划状态。依赖补齐后，先完成该组件的环岛检测，再从首个受影响的动作整体重试。确认是环岛就在边界收束，确认是普通组件就继续追踪。动作类型、位置、结束边界、文案和触发条件全部确定后一次发布，再按路线顺序规划下一动作。沿用[导航动作发布约定](../rules-manual/navigation-action-publication.md)。

### 既有追踪结束条件

特殊结构边界是新增的结束条件。已满足既有条件时，按该条件收束。只有还需进入下一组件时，才检查该组件的特殊结构归属并登记所需依赖。

- **距离上限。** 沿用 `ComponentContinuity.WindowMeters`、`LaneTraceDistance.Advance` 和上游溯源的既有 500 米上限。
- **普通交叉路口与原生接口。** `ComponentContinuityIndex` 遇到 `PrefabJunctionInfo.IsJunction` 确认的普通交叉路口时，在路口边界收束。直接相连的预制件接口已确认没有可接续的原生车道时，在接口处收束。接口资料暂缺时，按具体缺失对象登记等待。
- **主线参考车道全部结束。** 沿用 `ComponentContinuityIndex` 的观察范围，最后一条主线参考车道的原生结束点可提前收束追踪。仍有主线参考车道延续时，继续观察。主线和侧车道在同一个原生合流点结束时，沿用侧车道终止的判定，也受既有距离上限约束。
- **追踪已有明确结论。** 主进路在本组件内已确认延续时，沿用本地定稿规则。侧车道已确认终止或与主线驶向不同出口时，按实际事件结束。反向追踪证明分线点没有存续分支时，沿用该分线点的收束规则。`LaneMergeOriginClassifier` 在有效范围内确认两条车道来自不同入口时，沿用既有汇入判定并结束溯源。

## 任务二 · 在预制件内追踪原生车道

- **道路沿用同一槽位。** 从道路入口槽位延续到同向出口的同一槽位。组件之间从实际出口端点接下一入口端点。预制件直接相连时，复用 `NativeLaneSeamIndex.Get` 和 `NativeLaneSeam.Pairs` 的接口配对结果。
- **预制件沿原生导航线追踪。** 从 `(地图节点 UID, 车道槽位)` 定位 `NativeLanePort`，使用 `NativeLaneGeometry`。沿用 `LaneContinuity.Analyze`、`NativeLaneIdentityTracer.FromInput` 和 `FromOutput` 的原生延续规则处理正向与反向追踪。到达出口或反向到达入口时使用实际 `Port` 的节点和槽位。遇到合流终止、分线新生或确认无主线延续时，保留原生事件的位置和原因。需要追溯新增车道来源时，沿用现有共同前缀的来源规则，从原生分线点取证。
- **更换追踪依据。** `ComponentContinuityIndex` 的起始车道、后续车道和主线车道都按同一原生规则追踪。`LaneMergeOriginClassifier` 的前驱和来源也按原生端点及导航线取得。`RouteEdge.LanePaths` 的最短车道通路继续供路线几何和投影使用，从车道身份追踪中移除。路线动作仍按已确认的原生结果匹配稳定导航路线。

## 按路线顺序生成特殊结构动作

任务一同时修复动作生成顺序。`TollStationRoutePlanner.Build`、`BorderStationRoutePlanner.Build` 和 `RoundaboutRoutePlanner.Build` 当前都在扫描区间时生成动作，可能先于前面的待确认动作执行。

- **预识别只提供区间。** `NavigationStructurePlanner.Build` 可以预扫稳定导航路线，复用 `SpecialStructureRouteRanges.Find` 和已有归组规则取得特殊结构的范围，供 `InSpecialStructure` 屏蔽站内和环岛内的普通动作。此阶段只产出范围及边界资料，`NavigationManeuver` 留到顺序遍历时构造。
- **遍历到本次区间的首个组件才生成动作。** 以 `NavigationManeuverDetector.FindSequence` 的路线访问顺序贯穿普通动作、收费站、边检站和环岛。每次访问先处理当前动作所需的资料与全部追踪依赖，包括 `ComponentManeuverPlanner` 和 `LaneMergeDetector` 的判定。遍历到特殊结构区间的首个组件后，先确认本次通过所需的入口、出口和播报条件，再按现有规则生成收费站或边检站动作，或生成环岛本次通过的动作序列。待本次通过的动作完整定稿后，再推进到下一访问位置。
- **第一个待确认动作阻断后续动作生成。** 缺资料时登记当前动作的具体依赖，暂停顺序遍历。依赖补齐后从该动作整体重试。后续区间的预识别仍可用于判断组件归属。等待期间，后续动作的构造、音频准备和发布次数均为零。最终列表的排序或过滤只负责整理已经按顺序生成的结果。

## 交付顺序与验收

1. **先交付特殊结构边界与回调。** 覆盖收费站、边检站、已确认环岛三种边界，双向追踪均在边界收束。分别回归上列既有结束条件，复用 `ComponentReferenceRangeTests` 验证主线参考车道、同一原生合流点与距离上限。构造普通交叉路口位于待检测环岛之前的路线，核对追踪在路口收束，回调登记次数为零。分批发布一个环岛候选所需的组件，在待确认动作之后安排另一个资料齐全的动作。等待期间应只登记缺失的 UID，待确认动作的发布次数与后续动作的规划、发布次数均为零。补齐后分别验证确认为环岛和普通组件的结果，核对动作按路线顺序一次完整发布。
2. **再交付原生车道追踪。** 复用 `NativeLaneIdentityTests.MainContinuationSurvivesWhenRepresentativePathUsesShorterSideBranch` 的样本，在上层 `ComponentContinuityIndex` 验证入口槽位 `1` 可延续到出口槽位 `2`，同时验证反向追踪和仅替换最短车道通路时结果一致。在收费站实图样本中单独运行预制件内的追踪，确认正向经过 `53` 并在 `64` 得到 `MergeDeath`，反向从出口槽位 `1` 得到 `SplitBirth`，普通可通行路径仍可到达出口槽位 `1`。
3. **验收顺序生成。** 在待环岛资料的汇入动作后，分别安排资料齐全的收费站、边检站或环岛，再接普通动作。第一阶段可识别后续特殊结构的区间，记录其动作构造次数为零。依赖补齐后，核对生成记录先是汇入，再是特殊结构动作，再是后续普通动作。验收直接观察动作构造时机，同时复用 `TollStationPublicationTests` 验证收费站和边检站分批发布时各只进入一次。
4. **合并验收。** 用种子 `20261210` 复跑第 9 条路线 `07A048F51B480000` → `32A0E560C5130002`。汇入口的追踪在收费站入口收束，通过第 1,300 帧并完成回放。随实现提交 `LinkEts2Nav.Probe` 离线审计，核对当前官方地图上的环岛待检测结果均具有具体依赖，原生追踪结果均能按已定义的端点或事件处理。运行时发现已由离线审计证明不会出现的矛盾时，按契约异常报告组件、地图节点和车道槽位。
