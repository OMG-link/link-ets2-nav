# 测试分组与按改动选测

日常开发先运行最可能受到改动影响的测试。现有测试入口能按测试名筛选，但选择范围需要调用方逐次判断，省略参数又会运行全量测试。补丁让源码和测试按相同的功能目录组织，并让默认入口根据这些目录选测。

## 源码和测试目录

插件里同一个功能的文件目前散在 `Core`、`Map` 和 `Runtime` 中。将同一功能的文件逐个移入对应目录，单元测试在测试项目中使用相同的相对路径。表格列的是各功能目录及一对代表文件。原有文件粒度随迁移保留。

| 插件源码相对目录 | 单元测试相对目录 | 首批对应文件 |
| --- | --- | --- |
| `MapData/` | `MapData/` | `GameDataManager.cs` ↔ `GameDataManagerTests.cs` |
| `Navigation/RouteGeometry/` | `Navigation/RouteGeometry/` | `RoadPathSource.cs` ↔ `RoadPathSourceTests.cs` |
| `Navigation/Lanes/` | `Navigation/Lanes/` | `NativeLaneSeamIndex.cs` ↔ `NativeLaneSeamTests.cs` |
| `Navigation/Maneuvers/` | `Navigation/Maneuvers/` | `NavigationManeuvers.cs` ↔ `NavigationManeuverTests.cs` |
| `TrafficRules/` | `TrafficRules/` | `CameraWarningEngine.cs` ↔ `CameraWarningEngineTests.cs` |
| `Speech/Playback/` | `Speech/Playback/` | `SpeechAnnouncementQueue.cs` ↔ `SpeechAnnouncementQueueTests.cs` |
| `Speech/Assets/` | `Speech/Assets/` | `SpeechPackFormat.cs` ↔ `SpeechPackFormatTests.cs` |
| `Runtime/` | `Runtime/` | `NavigationRuntime.cs` ↔ `NavigationRuntimeTests.cs` |
| `Ui/` | `Ui/` | 插件的设置和诊断页面 ↔ 界面行为测试 |
| `Replay/` | `Replay/` | 回放录制和加载 ↔ 回放格式与回归测试 |

功能目录内有几块职责清楚、经常分别改动的代码时，再设子目录，测试跟随同一层级。例如 `Navigation/Lanes/Interfaces/` 放预制件接口及车道槽位的源码和测试，`Navigation/Lanes/Merges/` 放车道汇入判定的源码和测试。其余直接属于车道模块的文件放在 `Navigation/Lanes/`。这两个子目录默认仍归入 `Lanes` 测试组，后续有独立选测的需要时再单独配置。

工具和宿主以各自项目为目录根。单元测试用 `Tools/Probe/`、`Tools/Speech/` 对应两个工具项目，宿主自身的测试用 `Host/` 对应 `dev-host/`。两个现有测试项目各自在根目录开设 `CrossModule/`，集中存放跨模块测试。项目级公共测试夹具可集中存放。

先将车道源码和测试迁入各自项目的 `Navigation/Lanes/`，用一次真实改动验证选测入口，再按功能分批迁移其他文件。每批以文件移动和路径引用调整为主，保留命名空间、测试全名、资源名称和对外入口。迁移语音文件时同步更新语音工具的链接编译路径，迁移界面时核对 Razor 页面路由和资源打包。临时保留旧目录的显式映射，迁移完成后删除对应条目。

## 测试分组

Group each test by the failure it is intended to catch. Fixed inputs, test doubles, and incidental production calls can support a test in its own module group. Put tests whose assertions verify an actual handoff between production modules in `CrossModule/` and tag the verified interfaces. Split mixed classes by method so each test has the group that matches its purpose and directory. [VSTest xUnit trait filters](https://learn.microsoft.com/en-us/dotnet/core/testing/selective-unit-tests?pivots=xunit#xunit-examples)

| 组名 | 覆盖的行为 | 代表测试 |
| --- | --- | --- |
| `MapData` | GDM、归档与模组、地图区块读写、原生地图对象与资源解析 | `GameDataManagerTests`、`NavigationSectorIndexTests` |
| `RouteGeometry` | 路线拼接、位置匹配、采样、路线进度、里程与用时 | `RoadPathSourceTests`、`DirectedPathMatcherTests` |
| `Lanes` | 预制件接口及车道通路、车道接续、分流和汇入判定 | `NativeLaneSeamTests`、`LaneMergeDetectorTests` |
| `Maneuvers` | 导航动作、环岛、到达、沿途事件及导航提示规划 | `NavigationManeuverTests`、`RoundaboutNavigationTests` |
| `TrafficRules` | 限速、国家规则、标牌、测速探头、红绿灯和预警判定 | `RouteSpeedLimitTests`、`CameraWarningEngineTests` |
| `GuidancePlayback` | 提示时间、语音触发、入队、取消和播放 | `GuidanceTimelineTests`、`SpeechAnnouncementQueueTests` |
| `SpeechAssets` | 文案模板、语音合成、语音包生成与格式 | `SpeechTemplateTests`、`SpeechPackFormatTests` |
| `Runtime` | 导航会话、遥测订阅、地图发布与重试、运行时状态 | `RuntimeSubscriptionTests`、`MainLoopMapPublicationTests` |
| `Host` | 开发宿主、插件加载、诊断和设置页面 | `LocalHostTests`、`DiagnosticsInteractionTests` |
| `Replay` | 回放格式、导入导出及录制 | `ReplayCommandTests`、`NavigationTraceRecorderTests` |
| `CrossModule` | 模块之间的交接及需保留完整链路的场景 | 转向提示和测速预警的播放优先级 |

依赖本机游戏资源的现有离线地图扫描及随机路线检查沿用独立入口，根据对应任务的验收要求运行。

## 收窄跨模块回归

当前源码约有 1,695 个 `[Fact]` 或 `[Theory]` 测试方法。优先检查 13 个路线、运行时、预警和播放流程测试文件中的 95 个方法，以及宿主集成测试项目的 18 个方法。这个清单按入口筛出候选，跨模块的实际数量需要逐方法确认，参数化数据也尚未展开。

- **只断言一个模块的行为。** 将回归缩到该模块的入口。夹具只保留触发问题所需的数据，上游结果可以直接作为输入。例如两条真实回放已经按这个方式验证 SDK 路线节点和瑞典测速点限速，分别归 `RouteGeometry` 和 `TrafficRules`。回放作为数据来源时，无需加标 `Replay`。[SDK 路线节点回归](../../tests/LinkEts2Nav.UnitTests/Navigation/RouteGeometry/ReplayRegressionTests.cs) [瑞典测速点限速回归](../../tests/LinkEts2Nav.UnitTests/TrafficRules/ReplayRegressionTests.cs)
- **断言模块交接。** 放入 `CrossModule/`，保留发生交接的模块和关键断言，使用小夹具提供其余输入。比如验证一次地图发布如何唤醒路线查询，只需构造能触发这次交接的地图对象。
- **断言完整流程。** 放入 `CrossModule/`，保留能发现独有问题的少量流程用例。例如转向与测速预警同时入队时的播放优先级，需要两类提示通过同一个播放协调器。重复的输入变化放到各自的模块测试里。[播放优先级场景](../../tests/LinkEts2Nav.UnitTests/CrossModule/NavigationRuntimeTests.cs)

先盘点每个候选用例的入口、要捕获的故障、所需交接和耗时，优先收窄耗时长或频繁被选中的用例。替换前确认新用例能捕获同一故障，再移除重复的场景覆盖。只有局部测试无法捕获的交接问题才由场景用例承担。

## 按改动选测

- `scripts/dev.ps1 -Action Test` 和 VS Code 的 `Nav: Test` 默认从当前 worktree 相对 `HEAD` 的暂存、未暂存和未跟踪改动选组。验证已经提交的分支改动时，提供明确的比较基准。删除和重命名应考虑旧路径，重命名也考虑新路径。
- 选测默认按源码目录找到同功能的测试目录和对应测试组。仓库中的映射记录目录到主要测试组的对应关系，以及少量跨组依赖、相关场景和迁移中的旧路径。改动范围内的各文件取组并集。只选 `Lanes` 时，运行车道模块用例。改动车道接续对路线拼接公开的契约时，额外选中验证该契约的 `CrossModule/` 用例。允许显式运行 `CrossModule` 组，也允许单独复跑某个交接用例。改动测试本身时，将改动的测试加入选择范围。
- 提供只查看选测计划的入口，可同时手动选一个或多个组，也可沿用 `-TestFilter` 单独复现具体用例。计划输出比较基准、决定选组的路径、选中的测试项目和组。合并组筛选后，每个测试项目最多启动一次，命中多个组的同一用例执行一次。只选单元测试时沿用现有单元测试构建入口。
- 纯文档改动或空改动范围时，明确报告本次未运行测试。遇到缺少映射的代码文件时列出路径，要求补映射或显式选组。指定的组不存在或实际筛出零条测试时报告失败。修改后运行的测试应包含本次构建，`-NoBuild` 继续用于复跑同一工作区、同一配置且仍有效的产物。

## Agent 的执行顺序

1. 修复单个问题时，优先复跑能复现它的用例。修复稳定后，运行选测计划中的功能组。
2. 根据改动的共享契约或测试失败涉及的调用关系扩大范围。增加测试组时记录对应的改动或失败证据。
3. 只有显式使用 `-TestScope All` 才运行全量。用户要求全量，或 SDK、测试框架、全局构建配置等共享基础发生改动时，在改动稳定后执行。对同一批代码和相同测试配置，复用已有验证结果。

## 缩短选测前的构建

测试分组决定编译后执行哪些用例。依赖恢复和宿主覆盖文件生成由[测试构建增量化补丁](incremental-test-build.md)独立处理。

## 验收

- 清点现有两个测试项目的可发现用例。所有用例均有已登记的功能组，所有分组的用例并集与未筛选的发现结果一致。
- 每批纯目录迁移前后对比可发现测试的全名和数量。确认源码与测试的对应目录指向同一个主要功能组，并验证本批涉及的资源、工具或页面仍通过原入口工作。
- Record the failure coverage preserved when narrowing cross-module regressions. Check the directory of each reviewed method against its test objective. Verify the selected cases for a single module group and for a change to a handoff interface.
- 用本地改动验证自动选择。仅修改车道接续、语音包或宿主加载时，分别选中对应的组。跨模块改动同时选中相关组。纯文档、未知路径、无效组名、重复命中和显式全量各有可验证的结果。
- 用一项车道改动和一项语音包改动记录选测与全量的执行用例数、构建次数和耗时，在同一配置下比较。选测应运行明显更少的用例，且每个相关项目每次调用最多构建一次。

[Implementation verification](selective-testing-verification.md)
