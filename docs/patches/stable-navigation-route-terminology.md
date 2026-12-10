# 稳定导航路线术语统一补丁

正常行驶时，插件保留同一条稳定导航路线中的已驶过节点，只推进当前位置指针。本补丁的修改范围限于长期维护的文档和代码注释，开发记录、核对报告及测试名称保留原文。

## 用词规则

| 术语 | 适用情形 |
| --- | --- |
| SDK 路线快照 | SDK 一次上报的节点序列，对应 `NavigationRouteState.CurrentSnapshot`。描述包装的输入和回放记录时使用。测试输入从更靠后的节点开始时，写「收到从后一节点开始的 SDK 路线快照」。 |
| 稳定导航路线 | `NavigationRouteState.FullRoute`，供导航动作、标牌和测速预警共用。正常行驶时用「当前位置指针推进」说明变化，对应 `CurrentNodeIndex`。 |
| 地图窗口 | 当前加载的地图几何范围。道路和预制件资料发布、退出覆盖范围等情况用「地图窗口变化」。 |

修改每处表述前，沿调用链核对该处实际读取的路线，按实际输入选词。沿用 `NavigationRouteState.Accept` 和 `RouteContinuity.Compare` 处理 SDK 路线快照，`RouteChangeKind.PrefixTrimmed` 属于原始输入的比较结果。描述稳定导航路线上的正常行驶时，用「推进当前位置指针」。SDK 路线快照出现超出已知路线末尾的新节点时，按路线重算描述。地图窗口变化仍指加载的地图几何范围变化。`RoadPathSource.GetRouteComponents` 跳过当前位置指针之前缺少地图资料的通路时，描述为「跳过已驶过的通路」，稳定导航路线仍保留相关节点。 [术语表](../glossary.md) · [路线包装](../../Plugins/LinkEts2Nav/Navigation/RouteGeometry/NavigationRouteState.cs)

## 更新范围

- 将 README、架构和开发指南中有关正常行驶、行程估算、轮渡、路线结构和播报状态的旧说法逐处替换。轮渡旧说明若描述的是 `FerryNavigationProgress.Observe` 读取的 `data.Route`，明确写成「SDK 路线快照」。 [README](../../README.md) · [架构](../architecture.md) · [开发指南](../development.md)
- 同步仍在使用的导航动作、参考几何、测速与标牌关联、共用路线规划和语音队列规则及验收说明。 [模块设计](../tasks/) · [共用路线规划](unify-camera-navigation-planning.md) · [语音队列](speech-queue-lifecycle.md)
- 核对 `RoadPathSource.BuildRouteComponents`、`RouteProgressTracker`、`FerryNavigationProgress.Observe`、`NavigationActionVisits.Align`、`CityEntryEventBuilder.Build` 和 `NarrowRoadEventBuilder.Build` 的注释。环岛、行程、标牌和播报队列测试的注释按实际测试输入描述。

## 验收

搜索范围内的文档和注释，逐处核对「前缀裁剪」「路线缩短」「旧节点被删除」及对应英文说法。复用 `ExactSuffixMovesPointerWithoutReplacingFullRouteOrBroadcasting` 验证从靠后节点开始的原始快照只推进指针，保留 `FullRoute`、旧节点和路线代次。 [现有包装测试](../../tests/LinkEts2Nav.UnitTests/Navigation/RouteGeometry/NavigationRouteStateTests.cs#L13)

最终交付逐处列出仍读取 SDK 路线快照的位置，写明文件、方法和用途。由 `GameDataSnapshot.Route` 和 `NavigationRouteState.CurrentSnapshot` 追踪到实际消费方，覆盖导航、行程估算、地图预读、预警、回放和诊断。标明各处是用原始节点作业务判断，还是只记录原始输入、检查新鲜度或读取版本号。发现业务仍依赖原始路线时，如实上报，作为后续实现改动的依据。 [SDK 路线快照读取清单](stable-navigation-route-snapshot-consumers.md)
