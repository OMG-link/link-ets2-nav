# 终点货场归属确认补丁

沿用 [V2.2.4 的到达动作定稿规则](../tasks/navigation-actions/v2.2.4.md#确认和发布)和[导航动作发布约定](../rules-manual/navigation-action-publication.md)。修复终点相邻预制件的附属对象阻塞到达提示，以及终点资料等待被误报为合流或分流失败的问题。

## 规则

- **以稳定导航路线确认终点。** 沿用 `NavigationDestination.Find` 确认终点节点和沿程位置。到达文案发布前须定稿。
- **终点相连的预制件齐备即可查询货场名。** 检查终点两侧的地图组件引用。若仍有引用无法确认组件类型，或相连预制件还未进入当前地图窗口，只为对应的组件 UID 登记 `MissingMapObjects`，沿用 `RoadPathSource.ReportMapIssue` 等待地图发布。已确认的道路以及这些组件上与终点无关的节点不构成货场归属依赖。
- **公司归属随预制件所属区块的地图窗口读取一起取得。** 复用 `GameDataManager.ReadWindow` 和 `CompanyPlaceReader.Build`，在同一份 `NearbyMapSnapshot` 中使用已构建的公司索引。移除 `CompanyPlaceIndex.PendingOwnership` 对 `Prefab.SlaveItems` 的等待，以及 `NavigationStructurePlanner.Build` 在到达分支对 `RoadPathSource.DescribeMissingConnection` 的通用连接检查。到达分支以相连预制件的就绪状态为准，无需为单个 `Company` 或其他附属对象登记等待。
- **用现有索引定稿。** 相连预制件就绪后，调用 `CompanyPlaceIndex.AtTerminal`。唯一匹配的公司有可用显示名时沿用货场名文案，其余情形沿用通用到达文案。终点位于环岛内时，`RoundaboutRoutePlanner.Build` 沿用现有收束规则，使用本补丁的终点就绪条件。

## 规划诊断

`NavigationRuntime.ReportConnectionFailure` 当前用 `Unresolved` 选择告警原因，再按沿程查找地图组件。终点等待落在路线末端，导致日志写成合流或分流失败，三个定位字段也都为空。

- **保留问题发生处的原因和位置。** `NavigationStructurePlanner.Build` 在发现问题时保留实际原因和受影响的路线访问位置。`NavigationRuntime.ReportConnectionFailure` 直接使用这些信息。已加载路线的连接或几何失败应记录受影响的地图组件、入口和出口节点。地图组件尚未确定时，记录发生问题的路线节点对。合流或分流告警使用实际判定及其 `RoadForkDiagnostic` 原因。同一问题持续多帧时沿用现有去重。
- **按地图等待处理终点依赖。** 终点相连预制件暂缺时，由 `MissingMapObjects` 和 `RoadPathSource.ReportMapIssue` 登记等待。需要查看等待原因时，诊断显示终点节点 UID 和缺失的地图对象 UID。该位置只有一个终点节点，诊断使用终点节点字段。若已取得违反同区块契约的证据，契约异常直接报告公司和预制件的 UID 与区块。

## 验收

- **全图复核同区块契约。** 随实现提交 `LinkEts2Nav.Probe` 离线扫描入口，通过 GDM 按对象实际存储的地图区块核对每条 `Company.Prefab` 关系。ETS2 `1.62.3.3` 官方地图及本次挂载 DLC 的基线是 1,148 个区块、1,899 条归属、0 条跨区块。扫描发现父预制件缺失或跨区块时失败并输出两个对象的 UID 和区块。运行时已有证据显示归属违反该契约时，按地图契约异常处理。
- **分批发布与文案。** 终点相连预制件分批进入地图窗口时，最后一项就绪后才定稿。覆盖普通终点、唯一有名货场、无可用名称、多个候选公司及环岛内终点。地图一次发布和分批发布生成相同的最终文案与环岛收束结果。
- **复跑德布勒森路线。** 用随机种子 `20261210` 复跑第 4 条路线 `4FAD7EA3BB1D0003` → `0093572833F50500`。终点相连预制件 `009357287A6504FF` 就绪后，应确认通用到达文案。公交停靠点 `66966EDFE1860B53` 的引用未解析时，第 943 帧继续回放，最终播报到达。对比保留和过滤该停靠点的两次规划结果，终点等待、动作和文案一致。
- **诊断指向实际问题。** 单独延迟发布德布勒森终点预制件，核对待加载状态包含终点节点和缺失 UID，合流或分流告警数为零。分别复测真实的已加载连接失败和合流或分流判定失败，核对日志报告各自的原因与地图位置，且检测工具仍能识别这些失败。
