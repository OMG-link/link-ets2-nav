# 插件职责命名修复

地图窗口、路线几何和语音准备已被多个功能共用，部分入口仍沿用最初的测速探头、标牌或限速命名。按当前职责改名，并沿用原有解析、计算、索引和播报行为。描述数据时使用[项目词汇表](../glossary.md)中的术语。

## 类型与接口

| 当前名称 | 改为 | 迁移规则 |
| --- | --- | --- |
| `NearbyCameraScanner` | `MapWindowScanner` | 沿用 `ReadNearby` 和 `NearbyMapSnapshot` 发布地图窗口。同步 `BackgroundMapScanner`、`MapScanCoverage` 对 `SectorsNear` 的调用，以及 `RandomRouteAudit` 和 Probe 工具中的入口。 [扫描器](../../Plugins/LinkEts2Nav/TrafficRules/MapWindowScanner.cs#L46) |
| `CameraLane`、`CameraCoverage.RoadLanes`、`SignOwnershipGeometry.Offset` 和 `OffsetAt` | `LaneGeometrySample`、`LaneGeometry.RoadLanes`、`LaneGeometry.Offset` 和 `OffsetAt` | 将共用的车道采样和横移实现移到 `Navigation/RouteGeometry`。`RouteReferenceStructure.Reference`、`CameraLaneCatalog` 和随机路线审计沿用同一实现，保留方向、车道槽位、通行筛选和按需采样。`CameraCoverage.FirstEntry` 继续负责测速探头覆盖范围的进入判定。 [车道采样](../../Plugins/LinkEts2Nav/Navigation/RouteGeometry/LaneGeometry.cs#L7) · [横移](../../Plugins/LinkEts2Nav/Navigation/RouteGeometry/LaneGeometry.cs#L59) · [路线参考几何](../../Plugins/LinkEts2Nav/Navigation/RouteGeometry/RouteReferenceFrame.cs#L49) |
| `PrefabPathGeometry.BuildSignPaths` | `PrefabPathGeometry.BuildPrefabPassages` | 标牌归属、测速探头关联及关联审计继续共用现有通路构建，输出的车道通路、入口和出口车道槽位及代表通路保持一致。 [通路构建](../../Plugins/LinkEts2Nav/Navigation/RouteGeometry/PrefabPathGeometry.cs#L17) · [测速探头关联](../../Plugins/LinkEts2Nav/TrafficRules/CameraComponentAssociations.cs#L66) |
| `SignComponentAssociations`、`GameDataManager.PrepareAssociations` | `ComponentAssociationIndex`、`GameDataManager.PrepareAssociationIndexes` | 将现有索引和共用准备流程改名。只触发准备的调用方走 `PrepareAssociationIndexes`。原先消费 `PrepareSignAssociations` 返回值的调用方改用 `GetSignAssociations`，由它继续触发同一准备流程并取得标牌索引。`PrepareCameraAssociations` 继续返回 `CameraComponentAssociations`。沿用现有锁、缓存读取和按种类重建行为。 [索引](../../Plugins/LinkEts2Nav/TrafficRules/ComponentAssociationIndex.cs#L25) · [准备入口](../../Plugins/LinkEts2Nav/MapData/GameDataManager.cs#L141) |
| `SpeedLimitDefinitionReader`、`GameDataManager.SpeedLimits` | `TrafficRuleDefinitionReader`、`GameDataManager.TrafficDefinitions` | 同步道路几何、通行权限、预制件、标牌和限速调用方。沿用 `ReadNavigation`、`RoadLanePlayerAccess`、`RulePlayerAccess` 和 `ReadSign`。保留公开属性的准备要求，以及内部 `NavigationDefinitions` 的按需初始化。 [定义读取](../../Plugins/LinkEts2Nav/TrafficRules/TrafficRuleDefinitionReader.cs#L12) · [按需初始化](../../Plugins/LinkEts2Nav/MapData/GameDataManager.cs#L251) |
| `SpeedLimitData`、`NearbyMapSnapshot.SpeedLimits` | `RoadTrafficRuleData`、`NearbyMapSnapshot.RoadTrafficRules` | 同步标牌投影、城区提示、窄路预告、限速查询和按 UID 重试。沿用聚合数据及 `RequireProjection` 的就绪要求。 [地图窗口结果](../../Plugins/LinkEts2Nav/TrafficRules/MapWindowScanner.cs#L31) · [道路交通规则数据](../../Plugins/LinkEts2Nav/TrafficRules/RoadTrafficRuleData.cs#L110) |
| `SpeechAnnouncementQueue`、`PlannedSpeechAnnouncer.Queue` | `SpeechPreparationCache`、`PlannedSpeechAnnouncer.PreparationCache` | 同步导航、预警、语音资源更新和工具调用。沿用 `UpdateRequests`、`GetResult`、`StartPlayback`，由 `GuidancePlaybackManager` 维持实时播放次序。保留现有 `TryAnnounce` 调用及直接播放行为。 [语音准备](../../Plugins/LinkEts2Nav/Speech/Playback/SpeechPreparationCache.cs#L28) · [实时播放](../../Plugins/LinkEts2Nav/Speech/Playback/GuidancePlaybackManager.cs#L237) |
| `GameVersionHash`、`GameDataManager.MapVersion` | `GameDatasetIdentity`、`GameDataManager.GameBuild` | 同步区块索引、标牌和测速探头关联缓存、随机路线缓存和挂载会话。`GameBuild` 继续来自 `ReadGameVersion` 读取的游戏可执行文件 `FileVersion`。沿用 `NavigationIndex`、`Associations`、`Strict` 和 `MountSignature` 的输入及编码。 [数据集标识](../../Plugins/LinkEts2Nav/MapData/GameDatasetIdentity.cs#L54) · [游戏构建读取](../../Plugins/LinkEts2Nav/MapData/GameDataManager.cs#L199) |

## 局部命名

| 当前名称 | 改为 | 含义 |
| --- | --- | --- |
| `NavigationRuntime.cameraOrigin` | `referenceOriginAlongMeters` | 共用参考路线的沿程原点，供测速预警换算距离和恢复导航语音使用。 [语音恢复](../../Plugins/LinkEts2Nav/Runtime/NavigationRuntime.cs#L245) |
| `RoadPathSource.CurrentRoad` | `FindLocalPassages` | 按车辆位置和朝向查找无导航路线时可确定的通路，可能经过道路或预制件。同步信号灯、路线定位和现有测试的调用。 [无导航路线查询](../../Plugins/LinkEts2Nav/Navigation/RouteGeometry/RoadPathSource.cs#L614) |
| `RouteComponent.roads` 及同名构造参数 | `edges` | 保存稳定导航路线上的 `RouteEdge`，包含道路和预制件通路。 [路线通路](../../Plugins/LinkEts2Nav/Navigation/RouteGeometry/RouteComponent.cs#L8) |

## 边界与验收

- 同步受影响的源码文件名、调用方、测试及现行文档中的符号引用。公共类型和共用函数按完整标识符搜索旧名，局部变量按声明作用域核对。以后将功能专用代码用于共用流程时，在同一次变更中核对调用链及共享入口的名称。环岛和收费站的改名沿用导航动作 V2.4.0。
- 沿用现有缓存文件名、标记、载荷及版本号，保留回放 `ResourceId`、CLI 参数和 JSON 字段名。用已有 `MapReadDeduplicationTests`、`RandomRouteCacheTests` 和 `ReplayCommandTests` 验证关联读取和重建、旧缓存核对、已有回放读取。 [地图读取用例](../../tests/LinkEts2Nav.UnitTests/MapData/MapReadDeduplicationTests.cs) · [随机路线缓存用例](../../tests/LinkEts2Nav.UnitTests/Replay/RandomRouteCacheTests.cs) · [回放用例](../../tests/LinkEts2Nav.UnitTests/Tools/Probe/ReplayCommandTests.cs)
- 复用受影响的地图窗口、路线几何、交通规则和语音用例，验证道路及预制件通路匹配、标牌及测速探头投影、限速类别和通行权限、语音准备及播放结果。这些组通过后，验证现有导航与测速预警合用参考路线的跨模块用例。按[选择性测试](selective-testing.md)先运行相关组。 [无导航路线查询用例](../../tests/LinkEts2Nav.UnitTests/Navigation/RouteGeometry/RoadPathSourceTests.cs) · [道路定义用例](../../tests/LinkEts2Nav.UnitTests/TrafficRules/TrafficRuleDefinitionTests.cs) · [播放用例](../../tests/LinkEts2Nav.UnitTests/Speech/Playback/GuidancePlaybackManagerTests.cs) · [跨模块用例](../../tests/LinkEts2Nav.UnitTests/CrossModule/WarningPlanningPipelineTests.cs)
