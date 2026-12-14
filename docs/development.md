# 开发指南

## 环境

Windows x64、Git、.NET 10 SDK、Bun。推荐使用 VS Code 和 C# Dev Kit。

```powershell
winget install --id Microsoft.DotNet.SDK.10 --exact --source winget
code --install-extension ms-dotnettools.csdevkit
```

安装后重新打开终端，使用 `git --version`、`dotnet --list-sdks` 和 `bun --version` 检查命令是否可用。

## 构建和运行

在仓库根目录执行：

```powershell
git submodule update --init --recursive --depth 1
.\scripts\dev.ps1 -Action Check
.\scripts\dev.ps1 -Action Restore
.\scripts\dev.ps1 -Action Build
.\scripts\dev.ps1 -Action Run
```

`Deploy` 构建并复制插件到开发宿主的 `Plugins/`；`Run` 在此基础上启动宿主。VS Code 的 `Nav:` 任务提供相同入口，F5 构建部署后启动调试。重新部署前卸载正在运行的插件，避免文件被锁定。

在仓库根目录运行 `.\scripts\package.ps1`，在 `artifacts/packages/` 生成 Windows x64 的原版插件和轻量宿主安装包。两份 ZIP 均包含语音模型和独立的合成程序。解压后的使用步骤见 [安装与使用](../README.md#安装与使用)。

日常开车只听导航时，运行 `.\scripts\dev.ps1 -Action Run -NavigationOnly`。这个入口默认使用 Release 构建并启动 `dev-host/LinkEts2Nav.Host`，只需 .NET 10 SDK 和 Git。启动后浏览器会打开导航设置。按 Ctrl+C 停止并保存日志。普通的 `Run` 可打开开发诊断页面和录制行车回放。

轻量宿主使用游戏 `bin/win_x64/plugins` 中已安装的 `scs-telemetry.dll` 和与当前游戏版本对应的 `ets2la_plugin.dll`。Steam 安装和默认存档目录自动识别。手动指定目录时，可在构建后运行 `LinkEts2Nav.Host.exe --game-path "游戏安装目录" --documents-path "ETS2 存档目录"`。轻量宿主的产物、设置和日志位于 `dev-host/LinkEts2Nav.Host/bin/<配置>/net10.0`。脚本会从开发宿主补齐缺失的插件设置，优先使用同一构建配置。手动配置的相对路径以当前宿主目录为基准。

轻量宿主先读取车辆附近。首次收到路线时，在后台逐区创建磁盘索引，保存在宿主的 `Cache/LinkEts2Nav/NavigationIndex/` 中。建索引期间附近导航可用，随后补上前方路线和全程里程、用时。重启可复用索引，官方归档或 DLC 变化后按新地图建索引。换路线时按实际节点编号寻找区块，只为当前路线保留所需道路和路口连接。仅导航模式的空间范围索引由首次范围查询建立。

## 工程结构

- `Plugins/LinkEts2Nav/`：插件源码，ID 为 `link.ets2.nav`。
- `ETS2LA/`：固定提交的框架子模块，包含 TruckLib 子模块。
- `scripts/dev.ps1`：环境检查、恢复依赖、构建部署与运行。
- `Directory.Build.targets`、`dev-host/prepare-local-host.ps1`、`dev-host/ui/`：本地开发宿主覆盖层。
- `dev-host/TruckLib.Sii/`：SII／MAT 解析器 fork 子模块，固定到已优化的 Sprache 解析器提交。
- `dev-host/TruckLib.HashFs/`：HashFS 归档读取库 fork 子模块。

两个库均由 `Directory.Build.targets` 接为项目引用，替代同名 NuGet 依赖，宿主、插件和离线工具共用源码构建的程序集。使用 `git submodule update --init --recursive` 获取主仓库固定的版本；更新依赖时在子模块内提交，再在主仓库提交对应的 gitlink。不要复制源码快照或修改 NuGet 缓存。各库的许可证和独立测试保留在其子模块内。
- `tests/LinkEts2Nav.UnitTests/`：xUnit 单元测试项目，为导航算法与预警规则预留。
- `tests/DevHost.IntegrationTests/`：xUnit 宿主集成测试，检查插件白名单、安装限制和页面渲染。

## 开发宿主

本地覆盖层屏蔽远程插件目录及安装，仅加载 `LinkEts2Nav.dll`，并替换首页、启动页和插件目录页。辅助驾驶的快捷键注册、状态操作和游戏控制输出已禁用；地图、遥测、路线和预警音频仍可使用。不删除玩家已有插件或设置；它不是安全沙箱，也不代表禁用了宿主的全部联网功能。

覆盖源码生成在忽略提交的 `artifacts/host-overrides/`，不直接修改子模块实现。更新上游后如源码锚点检查失败，应核对接口再适配。只发布插件 DLL 时不携带这些宿主限制。

```powershell
# The VS Code Nav: Test task runs the same selection.
.\scripts\dev.ps1 -Action Test
```

开发宿主输出目录为 `ETS2LA/ETS2LA/bin/Debug/net10.0`。子模块的浅克隆可能使开发版本号与官方发行号不同；需要完整历史时可在对应子模块运行 `git fetch --unshallow`。

## 文档约定

README 面向玩家，保留功能、安装、使用和限制说明。开发指南只记录可复用的操作方法，不包含个人环境状态或执行历史。地图和导航术语见 [项目词汇表](glossary.md)。

## 测试约定

使用 xUnit.net v3 3.2.2，通过 VSTest 适配器运行，可使用 `dotnet test` 与 VS Code 测试面板；依赖由 NuGet 恢复，无需系统级安装。测试项目不随插件部署。

`dotnet test tests/Tests.slnx` and `scripts/dev.ps1 -Action Test` build translations from the existing upstream `.po` files. The script and VS Code's `Nav: Test` task select tests from staged, unstaged, and untracked paths in the current worktree. Pass an explicit base to include changes already committed on a branch. Selection checks commit pointers and local edits in the source submodules listed in the selection map, including their initialized nested submodules. Generated Tailwind CSS and Gettext templates are excluded by their exact paths in the map.

```powershell
# Review selection without building or running tests.
.\scripts\dev.ps1 -Action Test -TestPlan
.\scripts\dev.ps1 -Action Test -TestBase main -TestPlan
# Run the lane and speech asset groups.
.\scripts\dev.ps1 -Action Test -TestGroup Lanes,SpeechAssets
# Run all tests in a single project.
.\scripts\dev.ps1 -Action Test -TestScope Unit
.\scripts\dev.ps1 -Action Test -TestScope Integration
# Rebuild and run a specific test after restore.
.\scripts\dev.ps1 -Action Test -TestScope Unit -NoRestore -TestFilter 'FullyQualifiedName~JunctionNavigationTests|FullyQualifiedName~NavigationInstructionPolicyTests'
# Rerun the same configuration after a successful build.
.\scripts\dev.ps1 -Action Test -TestScope Unit -NoBuild -TestFilter 'FullyQualifiedName~NavigationInstructionPolicyTests'
# Run both projects without a group or case filter.
.\scripts\dev.ps1 -Action Test -TestScope All
```

`TestGroup` accepts the names in [the selection map](../scripts/test-selection.json). A plain `TestFilter` uses VSTest syntax and searches both projects. Specify a scope to restrict it to one project, or combine it with a group filter. To rerun a specific handoff, use `-TestGroup CrossModule -TestFilter 'Interface=LaneRouteSeam'`.

Keep the build when source files change. Use `NoBuild` for matching, current artifacts in the same worktree and configuration. Restore after dependency or SDK changes. The unit test project builds without Bun. The integration test project needs Bun when building the host UI.

Assign each test one `Group` based on the failure it is meant to catch and put it in the matching directory. Treat helpers, fixtures, and incidental calls to other modules as setup. Use `CrossModule/` when the assertions verify a handoff between production modules. Add `Interface` traits for the handoffs the test verifies and select them on changes to the files that define those handoffs.

宿主集成测试禁止并行执行，诱饵文件仅创建于测试输出目录并在结束时清理。插件测试产物由 MSBuild 自动复制，不需要手工指定宿主路径。页面测试使用 Blazor HtmlRenderer。

单元测试覆盖预警状态机、路线与道路匹配、遥测时效、真实资源格式的合成样本以及官方归档选择。测试不依赖本机安装游戏，不播放真实音频。

## 上游诊断

根目录 `Directory.Build.targets` 默认屏蔽 ETS2LA 子模块项目中已确认的编译警告，以及四条已知上游依赖漏洞公告的诊断。插件和测试源码的编译诊断、新增漏洞公告仍然保留。屏蔽不会修复漏洞，也不改变实际依赖版本。

需要审查完整诊断时，执行以下命令；恢复依赖和构建都必须传入开关，避免使用此前缓存的审计结果：

```powershell
dotnet restore LinkEts2Nav.slnx -p:NavShowUpstreamWarnings=true
dotnet build LinkEts2Nav.slnx --no-restore --no-incremental -p:NavShowUpstreamWarnings=true
```

恢复默认显示策略后，运行 `dotnet restore LinkEts2Nav.slnx` 刷新依赖诊断。上游更新时应重新审查并移除不再需要的屏蔽项。
## 地图资源检查

`tools/LinkEts2Nav.Probe/` 是开发用只读工具，不随插件发布。它读取本机游戏归档，不启动游戏，不修改存档；JSON 输出可重定向到忽略的 `artifacts/`。普通扫描必须提供世界坐标。

Windows 上，临时探针、冻结的旧 DLL、跨语言脚本和批量回放使用同一个启动入口。启动器让普通子进程继承 Windows 崩溃弹窗抑制设置，保留调用目录、标准流和原退出码。标准地图探针和继承仓库构建规则的 `.tmp/` 控制台探针（.NET 5+、C# 9+）也可以直接运行。并行批量回放先构建一次启动器，然后直接运行其 DLL。

```powershell
dotnet run --project scripts/ProbeRunner -- dotnet ".tmp/旧版本/Check.dll" "带空格的参数"
dotnet build scripts/ProbeRunner
dotnet scripts/ProbeRunner/bin/Debug/net10.0/ProbeRunner.dll python "<批量回放脚本.py>" --help
```

```powershell
dotnet run --project tools/LinkEts2Nav.Probe -- --game-path "<game-directory>" --x -39000 --z -30000 --radius 1000
# 检查指定模型的真实测速挂点
dotnet run --project tools/LinkEts2Nav.Probe -- --game-path "<game-directory>" --inspect-model /model/speedcamera/speedcamera_hw_au.pmg
```

默认扫描已安装官方归档，输出的 `profileResolved` 为 false，不代表当前存档。传入 `--game-log "<game.log.txt>"` 后才按实际挂载日志解析当前地图；会拒绝无法确认兼容的地图或探头资源覆盖。模组以最近一次显式活动列表为准；模组管理界面的临时预览挂载不算启用，也不会重置地图缓存。用 `--help` 查看完整参数。

启用插件后，打开导航页 `/link-ets2-nav`，点击“开发诊断”进入 `/link-ets2-nav/diagnostics`。两个页面随插件 DLL 提供，在标准宿主中也可通过对应路由访问。架构及预警规则见 [预警设计](architecture.md)。

### 随机合法路线回归

以下命令从挂载的整张地图采样 160 条路线。固定地图归档及其顺序、代码版本和种子即可复跑。

```powershell
dotnet run --project tools/LinkEts2Nav.Probe -- --game-path "<ETS2安装目录>" --seed 17001 --check-routes 160 --output artifacts/random-routes.json
```

起点和终点各自以 90% 的概率选货场节点、10% 的概率选普通节点。每类按原生 UID 等概率抽取。候选节点两侧都须有不同且 GPS 可见的原生道路或预制件。货场按地图 `Company` 的预制件归属识别，显示名只用于播报。抽到同一点或单向不可达时，重抽两个端点。抽取比例统计包含被拒绝的组合。

寻路使用原生方向、玩家通行权限和 GPS 避让，按物理长度选最短路线。两个预制件直接相接时按原生车道配对续接。涉及普通道路时按共享地图节点接续，允许两侧槽数或车道顺序不同。普通道路的回放位置使用该方向首条允许玩家通行的参考车道。报告记录挂载范围、种子、候选规模、各类端点的抽取次数、拒绝原因和实际路线里程。路线检查与语音热度采样使用同一个采样器。

回放在每个路段内部的 20%、50%、80% 采集合成遥测，最后一个路段在距离终点不超过 1 米时再取一帧。每一帧运行行程通知、导航规划、测速预警、信号灯提醒和语音事件调度。报告分别记录完成的路线、实际建立结构规划的路线、获得位置匹配的路线和帧数。

报告的 `unmatchedSamples` 按路线节点序列和路段访问序号记录未定位的采样比例及对应的原生道路或车道曲线，可直接对照相同种子的两次回放。

`speechRoutes` 为每条已采样路线保留完整节点序列、原始路段和长度。回放结果以 `replayStatus` 标为 `completed` 或 `failed`，并记录实际已回放的路段和 `played` 播报清单。语音覆盖统计使用完成的回放。探针用静音播放器立即完成播放，在正式调度器处理连续动作与撤回后记录实际派发的原文、事件、触发阶段和车位。全程静默的路线保留空清单。按地区评估预录覆盖时，可用实际经过的路段 UID 核对分组，因为读取的是完整地图区块。回放按 12 米/秒恒速行驶，播报频次对应这组采样条件。停车等灯、定位信号弱和轮渡另有专项测试。

退出码 `0` 表示所有请求的路线完成回放并至少匹配了一次位置。退出码 `1` 表示发现异常、样本数不足或有路线完全没有进入结构规划。退出码 `2` 表示所有路线均完成规划及回放，但有路线在全部采样位置都未匹配，可从报告的 `unmatched` 查看。

## 离线地图契约

离线地图契约是算法设计所依赖的地图结构前提，例如某种特殊结构在当前版本的地图中不会出现。地图数据通常保持稳定，同一份地图可以复用已有的验证结论，因此检查可以在插件运行之外完成。

当前版本由开发者手动运行离线地图扫描脚本。脚本随相关改动提交，供地图更新后复查。将脚本随插件发布，并在首次加载一份地图时运行检查，是待实现的改进。

只有 [设计 Agent](agents/design.md) 可以提出离线地图契约。[开发 Agent](agents/development.md) 如果发现算法需要依赖新的地图结构前提，必须停止该项实现，并反馈所需的前提。运行时发现违约时，必须抛出契约异常。

## 运行日志

插件日志统一带 `[LinkEts2Nav]` 前缀。在插件管理器中启用插件后，会看到 `Plugin enabled; starting the background scanner.`。两种模式都会用 `Background scanning started; reporting unchanged status every 30 seconds.` 标记后台扫描任务已启动。日志包含等待遥测、暂停、数据过期、地图挂载、扫描结果、校准配置、发现目标、判定变化及预警播放请求。

扫描与归档读取在独立后台任务中执行，不阻塞已准备地图上的预警判定；刷新期间，开发诊断显示 `Background refresh in progress; using the prepared snapshot.`。首次扫描仍需等待完成，未加载区域中的目标不会凭空推断。刷新失败保留已有快照并间隔重试，传送或地图来源变化则立即清除旧快照。

相同状态和扫描结果每 30 秒汇总一次；探头距离变化不会逐帧刷屏，方向或判定改变则立即记录。目标离开诊断列表不等于已经过测速位置。日志中的播放请求也不等于音频设备已实际发声，音频失败会另有警告。直线距离回退时，目标判定日志附带 `route length lower bound=`；这是缺失几何情况下的保守下限，不是完整沿路距离，预警不会早于该下限允许的阶段。

从仓库根目录观察日志：

```powershell
Get-Content .\ETS2LA\ETS2LA\bin\Debug\net10.0\ets2la.log -Tail 30 -Wait
```

插件运行日志附带 UTC 时间；宿主控制台另有本地时间。上游文件日志约每 5 秒刷新一次，因此文件输出可能比控制台稍晚。重新启动宿主会重新创建日志文件，需要保留时请先复制到本地忽略的 `artifacts/`。

## 模组兼容性检查

兼容性检查按实际资源文件判断：车流生成规则、AI 车道规则和信号灯时序允许共存；收费站配置仅在解析确认全部单位为收费站或非测速模型挂点、且没有外部包含时放行。真正覆盖道路、模型、标志或测速挂点的文件仍会暂停扫描，日志会列出完整模组路径和冲突资源。

## 预警音频与试听

测速诊断页的“试听预警音”按钮仅测试声音链路，不计作探头预警，也不需要启用扫描。可先保持游戏暂停，等待对应模式的地图准备日志，再确认首次附近扫描完成。这样可减少开始行驶时的预警延迟。

- 插件模式在插件管理器中启用后，等待 `Global map preparation completed.`。
- 独立宿主模式启动后，等待 `Nearby navigation data is ready.`。

两种模式都以 `The background map snapshot is ready.` 标记首次附近地图快照就绪。看到该日志后即可开始行驶。

在宿主输出目录的 `Settings/LinkEts2Nav.Audio.json` 中选择本地音频：

```json
{
  "filePath": "Assets/LinkEts2Nav/community-radar-preview.wav"
}
```

相对路径以宿主输出目录为基准，也可使用绝对路径。配置在每次播放请求时读取，修改 JSON 无需重启；更新 DLL 仍需重启宿主。支持 WAV、OGG、MP3、FLAC；FMOD `.bank` 须先解码成普通音频。配置缺失时使用内置提示音，配置或文件错误会记录原因并尝试回退。

借用第三方声音进行本地测试时，音频和提取工具应放在忽略目录，不能随插件 DLL 或代码提交分发。试听和实际预警都会记录选用的音频文件；“已提交播放”只表示已排队，设备或异步解码错误需结合宿主音频日志判断。

## 离线语音合成

`tools/LinkEts2Nav.Speech/` 在独立进程中使用 sherpa-onnx 2.0.1 和 Kokoro multi-lang v1.1 INT8，以 CPU 合成语音。当前预设音色为 `zf_067`（该模型 Speaker 36），默认使用 2 个线程。安装包内的模型和合成程序分别位于 `Assets/LinkEts2Nav/SpeechModel/` 和 `Tools/LinkEts2Nav.Speech/`。首次合成动态文案时才加载模型。

运行时播报和设置页生成语音包共用宿主目录里的 `Tools/LinkEts2Nav.Speech/LinkEts2Nav.Speech.dll`。开发部署和发行打包会同时更新插件和语音工具。Windows 自包含包使用同目录的启动器及随包 .NET 运行时。升级时会忽略旧设置里的 `workerPath`，下次保存语音设置会移除该字段。语音工具缺失或启动失败时，导航和地图扫描继续运行，设置页会报告语音包生成失败。

源码部署和打包脚本首次需要模型时会自动下载、校验并解压，之后复用 `artifacts/speech/models/kokoro-int8-multi-lang-v1_1/`。模型与合成程序各自保留原有许可证。来源见 [官方 INT8 模型包](https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-int8-multi-lang-v1_1.tar.bz2)、[Kokoro 模型说明](https://huggingface.co/hexgrad/Kokoro-82M-v1.1-zh)及 [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx)。

正常安装会自动启用语音。要使用自选模型，可在宿主目录的 `Settings/LinkEts2Nav.Speech.json` 写入这些选项。

```json
{
  "enabled": true,
  "modelDirectory": "Models/custom-kokoro",
  "cacheDirectory": "Cache/LinkEts2Nav/Speech",
  "voice": "zf_067",
  "threads": 2
}
```

相对路径均以宿主目录为基准，也可配置绝对路径。设置 `"enabled": false` 可关闭语音并继续使用提示音。语音配置在启动导航时读取。模型需要 `model.onnx`、`voices.bin`、`tokens.txt`、`lexicon-zh.txt` 和 `lexicon-us-en.txt`。模型文件缺失或为空时，已装录音继续播放，需要本地合成的提示使用提示音。

默认文案为“五百米处，有测速照相。”和“两百米处，有测速照相。”；只有本次接近首次确认目标时距离已小于 200 米，才只播放“两百米内，有测速照相。”。正常经过 200 米阈值时，即使采样距离略低于 200 米，仍使用“两百米处”。迟发现但仍超过 200 米时使用“前方有测速照相。”。实验限速解析能确认结果时附加“限速五十”等文案；未知时仍不附加。遥测中的当前位置限速只用于实测核对，不能直接代替前方探头限速。

确认目标在前方后，立即按各语音触发点的预计顺序准备完整短句，包含未来动作和可能因触发时车速而跳过的 100 米档。相同文案共用文件缓存；缓存损坏会重新合成。预生成音频包在启用时预载并校验。运行时触发只将条目交给独立播放管理器，尚未完成合成时继续保留，不立即用提示音替代；合成失败或未启用 TTS 时才回退提示音。待播语音比远期预生成任务优先准备。

播放管理器优先选择执行指示，其余距离预告同级；前一音频真正播放完成后再选择下一条。同一事件后续阶段可以覆盖尚未播放的前一阶段，其余语音不会仅因等待较久被丢弃。暂停保留队列并停止开始下一条，当前音频允许播完；读档、传送和关闭插件清空队列。路线重算只撤销旧路线独有的前方事件，保留共有事件。诊断页的“试听预警音”继续独立试听 `LinkEts2Nav.Audio.json` 指定的音频，不参与导航触发状态。

## 远端预生成与本地拼接

提供商无关的文本任务导出、外部音频导入和城市名清单提取见 [自制预生成语音包](speech-packs.md)。Qwen 仅是可选适配器，运行时的 `packDirectory` 不限制来源。

Qwen 音频包只在开发者主动运行生成命令时联网；插件运行时不会读取 API 密钥，也不会调用远端服务。使用 `qwen-audio-3.1-tts-flash`、`longanhuan_v3.1` 和 [Qwen WebSocket 协议](https://help.aliyun.com/en/model-studio/qwen-audio-tts-websocket-api)。生成会产生服务商计费。

在仓库根目录的 `.api-keys` 中写入 `qwen=你的密钥`。该文件被 Git 忽略，不复制到宿主或发布目录。随后执行：

```powershell
dotnet run --project tools/LinkEts2Nav.Speech -- --generate-pack --keys .api-keys --output artifacts/speech/qwen-longanhuan-v3.1
```

命令生成 127 个音频文件：500 米处、200 米处、200 米内和前方四种整句，各有无限速版本及限速 30、40、50、60、70、80、90、100 的版本，共 36 句，加上未校准探头接近提醒整句及长直路兜底提示和 84 条基础导航指令；另有五个模板片段：“米处，有测速照相。”“米处，有测速照相，限速”“米内，有测速照相。”“米内，有测速照相，限速”“前方有测速照相，限速”。限速播报不带“公里”。每条成功后保存清单和 SHA-256；重复执行复用已验证的文件，不重复调用服务。生成异常时停止，修复后可重新执行。更换模型、音色或合成参数时应生成到新的目录，避免混用不同音频包。

`Deploy`/`Run` 会将上述本地生成目录复制到宿主 `Assets/LinkEts2Nav/SpeechPack/`。也可手动复制整包，并在 `LinkEts2Nav.Speech.json` 中设置 `packDirectory`；默认值即该相对路径。音频和清单存放在忽略的产物目录，不随源码提交。自行分发音频包前须确认生成服务的相关授权。

匹配完整文案时优先使用音频包。遇到特殊数字，例如“五百米处，有测速照相，限速六十五。”，则由本地 Kokoro 分别生成“五百”和“六十五”，再依次拼接远端模板片段，保存完整 WAV。两种来源统一为 24 kHz、单声道、16 位 PCM；拼接的是采样数据，保留原有停顿，音色接缝可能明显。没有可用模板、文案不匹配或音频包损坏时回退本地整句合成。缓存键包含模板及本地数字音频内容，内容变更后不会误用旧拼接音频。

实验解析器提供的探头限速会选择对应文案；无法解析时使用不含限速版本。带限速语音未准备好时保留待播项并优先合成；排队期间限速估算变化会更新对应文本，不回退成另一条距离语句。可通过 worker JSON 输入离线测试特殊限速文案，无需启动游戏：

```powershell
dotnet run --project tools/LinkEts2Nav.Speech -- --model-dir "<model-directory>" --cache-dir "artifacts/speech/cache" --pack-dir "artifacts/speech/qwen-longanhuan-v3.1"
```

输入 `{"id":"special","text":"五百米处，有测速照相，限速六十五。"}`，返回完整缓存 WAV 路径；重复输入复用本地数字和完整拼接缓存。工具不会自动播放音频。


运动判定采样保存在宿主输出目录的 `Cache/LinkEts2Nav/Diagnostics/motion.jsonl`，上一段为 `motion.previous.jsonl`。每段约 8 MiB，最多保留两段；重启宿主也会轮换。采样记录每次预警判定实际使用的位置、朝向、时间、路线状态、资源标识、区块、已校准探头和判定结果。路线节点内容未改变时省略 `Route.Nodes`，回放时沿用同文件上一条显式节点列表，空数组表示没有节点；每段首条记录始终包含节点。`Sequence` 跳号表示异步写入队列满时丢失了采样，不能当作连续轨迹。文件写入失败只关闭采样，不中断预警。它用于重放插件判定输入，不是游戏录像；重建道路几何仍需对应版本的游戏地图资源。这些文件含本机安装路径和行驶位置，位于忽略的产物目录，不随源码提交。

### 从回放生成单组件回归夹具

构建一次探针后，直接运行 DLL 可让脚本从标准输出读取 JSON。输入可为保存的回放目录或单个 JSONL 文件。目录输入先读 `motion.previous.jsonl`，再读 `motion.jsonl`。

```powershell
dotnet build tools/LinkEts2Nav.Probe
$probe = 'tools/LinkEts2Nav.Probe/bin/Debug/net10.0/LinkEts2Nav.Probe.dll'
dotnet $probe replay --help
dotnet $probe replay inspect --input $replay
dotnet $probe replay inspect --input $replay --camera-id '5d31aff1a8070001:0'
dotnet $probe replay guidance --input $replay --from-frame 9500 --to-frame 9520
```

`inspect` 列出每次录制的帧号和时间边界、会话和路线变化、缺失帧号、缺少节点前缀的帧、地图挂载签名、存档版本、区块和探头。指定探头时还会列出它各帧的历史判定，供选择片段。重启录制器后帧号可能重复，用检查结果中的 `recording` 编号选择。范围两端都包含，可用 `--frame`、`--from-frame` 和 `--to-frame`，或带时区的 ISO 8601 `--from-time` 和 `--to-time`。选中的范围若存在缺帧或缺少恢复节点所需的前缀，命令会报告缺项。

`guidance` 按帧返回录制的规划与播报证据。用 `Actions` 中的动作和系列身份追踪入口、动作点、出口、首报规则及档位，再根据 `Upcoming`、`LatestTriggers` 和 `Pending` 核对准备、调度与待播。用 `Playback.Sequence` 合并连续帧重复携带的播放结果。语音正常完成时 `SpokenText` 记录实际文案，失败或只播放替代提示音时该字段为空。旧回放的数据取决于其录制版本。

- `route-ingress` 保存原始 SDK 节点及采集时间。测试入口 `ReplayFixtureDriver.ParseRoutes` 调用实际的 `RouteSnapshot.Parse`，由断言判断哪些节点应保留。
- `speed-limit` 用 `--camera-id` 选择录制时已校准的测速点。生成时按录制区块重建车辆到探头的局部路径，保存几何、标牌投影、道路类别、交通区和限速规则。它默认使用录制时的安装目录及回放旁的 `game-log.txt`，可用 `--game-path` 和 `--game-log` 指定位置。导出需要能核对构建版本和修订号的 ETS2 Windows 安装，以及挂载签名相符的档案和模组。测试入口 `ReplayFixtureDriver.ResolveSpeedLimits` 用夹具重建地图查询数据，调用实际的 `SpeedLimitResolver.ResolveOnPath`。

以下是仓库中两条回归测试的来源和生成命令。将 `$speedReplay` 指向宿主保存的对应回放。输出路径需为新文件。

```powershell
$routeReplay = 'artifacts/navigation/2026-11-08-duplicate-sdk-route-node'
$speedReplay = '<replay root>/2026-11-28-014831-795-00428ac0'
dotnet $probe replay fixture --input $routeReplay --component route-ingress --recording 2 --from-frame 106 --to-frame 107 --output duplicate-sdk-node.json
dotnet $probe replay fixture --input $speedReplay --component speed-limit --camera-id '5d31aff1a8070001:0' --frame 4603 --output swedish-camera-speed-limit.json
dotnet test tests/LinkEts2Nav.UnitTests --no-restore --filter 'FullyQualifiedName~ReplayRegressionTests'
```

把新夹具放在 `tests/LinkEts2Nav.UnitTests/Fixtures/Replay/`，在单测中调用对应的驱动并编写预期行为断言。两条示例分别断言重复记录归一化后路线可用，以及瑞典测速点应采用 80 km/h。夹具随测试嵌入，运行单测只需已有的构建依赖。CLI 成功时退出码为 `0`，参数错误为 `2`，输入或资源缺失为 `3`，数据格式或文件读写错误为 `4`。错误以 JSON 写到标准错误。

未校准且挂点部件有效的探头按挂点位置的直线距离在 500 米内提醒一次，不使用导航方向判定，也不附加限速或 200 米阶段。首次发现已在 500 米内时立即提醒。预生成包包含完整固定文案；扫描刷新或目标临时消失不重置去重状态，经过附近并离开至少 50 米后再次接近可重新提醒。暂停、过期车辆数据及倒车期间不触发。

限速解析按道路／预制件的实际连通关系传播国家信息：普通共享节点连接分量，国界节点将两侧分开，并分别使用对应地图条目的国家 ID；ID 对应名称取自当前挂载的国家定义。城市区域只能给实际位于区域内的道路提供国家依据，不作为整份附近地图的默认国家。多个国家出现在同一批区块时不会影响互不相连的道路。没有可达依据、国家 ID 未知或证据冲突时继续返回未知；该索引在后台扫描已有区块时构建，不额外读取整张地图。

## 导航事件与播放规划

基础导航沿用 SDK 当前路线，以连续道路路径的弧长计算动作距离。路口动作使用 PPD 原生曲线起止旋转提供的世界空间切线，不使用相邻道路采样方向替代。普通角度动作只适用于已确认交叉路口，加减速车道按完整车道段另外识别。环岛使用识别出的环体及接口排序，另有特殊结构定义库。

普通道路分流独立于交叉路口规则：按同一入口可到达的出口接口分组，完整遍历 PPD 原生路线，在分支已确定后的曲线链上收集转向灯指令，忽略共用进路的灯光和末端清灯。所选分支单向打灯时提示向左／右前方行驶；唯一无灯分支作为主路延续静默；多个无灯分支按真实继承的入口车道集合提示选道。车道次序在入口按原生车道端点排序，不将不同接口的车道编号直接视为同一车道。灯光冲突、缺少继承关系或无法用入口车道集合区别出口时记录“道路分流未定”，不以角度猜测。

普通分流默认以实际分流预制件入口为动作锚点，进入该预制件后结束。已证明的减速车道则要求完整的“原生共同前缀分出附加车道—同向车道组并行不超过500米—附加车道走向独立出口”结构。完整原生路径的灯光区分新增侧车道与原保留车道；留在原主路时静默，驶向附加车道时在其开放处到分离接口的从起点向终点行驶10%的沿路位置设置动作。结束点仍为分流接口。真正的多个无灯主路分叉保留入口车道集合提示。分岔类型或车道继承需要缺失地图对象时，登记补读并等待后重新判定。确认主路直行时不产生新的选道语音，已有待播语音仍由物理结束点清理。

加速车道采用这一结构的反向对称判据：一端为真实共享车道，不超过500米的同组并行段另一端必须有独立入口等原生分离依据。仅有几何上的短距离靠拢不足以判成加速车道。对于入口、出口兼用的附加车道，当前导航不采用的出口只在局部导航约束视图中视为不可行驶；若附加车道无法独立到达指定道路，而原主车道仍可达，则确认为必须并线，不改物理地图。独立入口的车道先逐段沿原生继承追踪到最终合并或本次导航分离接口，不能因规划器提前安排合法换道而丢失该动作。动作锚点为完整可执行段的从起点向终点行驶10%的沿路位置，结束点为真实合并点或导航分离接口。距离预告及20米执行提示沿用统一触发规则，相对该10%位置放置。

车道段区间与语音位置分别由 `LaneActionInterval` 和各类动作表示，`ApproachInterval` 在诊断中保留真实起止距离。证明和完整灯光信息在已有地图几何构建中提取，不增加磁盘读取；搜索临时状态随单次构建释放。跨帧沿用稳定导航路线的车道段与起止里程，正常行驶时推进当前位置指针；新地图事实证明旧选道事件其实是主路延续时，使用既有系列结束机制撤销尚未播放的旧提示。

环岛接口只依据成员区域自身的原生边界提取：成员预制件及成员普通道路之间共享的节点属于内部连接，其余有向输入、输出节点分别形成入口、出口，同一接口多车道合为一个端口。每个方向各取真实车道端点，以代表环的统一圆心和通行方向计算极角；不要求端口能连接代表环，不枚举其他车道环，也不依赖外部预制件。普通道路只使用已确认可通行的方向。端口身份与行驶定位分开：原生图为每个出口保存专属驶出分支及真实输出曲线起点，所选导航路径按曲线编号定位实际驶出沿程，再计算到边界的连接距离；途经但未选中的出口沿该路径有序投影。区块仍只进行一次自动闭环构建，搜索缓存随该次构建释放。

生产流程按以下职责分工：

- `NavigationRuntime` 从已确认路径收集有序动作；`WarningPipeline` 确认探头归属、方向、接近轮次与动态限速，二者不直接播放。
- `NavigationEventPlanner` 将全部已确认动作展开为事件及上游触发点。首条简报在规划时安插于前一导航动作的真实结束位置，距离文案由该位置到下一动作的位置计算并固定；后续触发不依赖当前动作选择。直行保留为结构事件，不进入导航动作前驱链，也不参与“然后”拼接；序号直行提示与密集链提示属于独立的动作辅助语系列，仍使用统一触发点和物理结束点。
- `RouteProgressTracker` 根据组件原点或前后共有且唯一的有向通路对齐路线坐标，正常推进当前位置指针时沿用同一套坐标，`GuidanceTimeline` 发布事件和触发点，并保留刚跨过、已经离开动作识别结果的执行点。
- `SpeechTriggerScheduler` 消费到期触发点，记录已入队、静默、车速跳过及被后续阶段覆盖的状态。`GuidanceCoordinator` 统一处理来源发布、会话、重算、准备及入队。
- `SpeechPreparationCache` 负责音频合成和文件缓存，`GuidancePlaybackManager` 负责待播队列及优先级，`Ets2LaGuidanceAudioPlayer` 通过宿主公开音频队列回调等待真实播放完成。

第一层简报与长路段继续行驶提示互斥：可见的下一非直行动作在 2000 米内时给出动作预告，否则只说明继续行驶距离；可见范围内没有非直行动作时使用不带距离的沿当前道路提示，包括只加载前方局部地图、尚不知道后续动作的情况。后来识别出同一连续行驶段的下一动作时，新计划显式接管旧未知简报，取消其尚未播放的音频，不因地图窗口保留机制而复活；若未知简报已播放，可再补一次带距离的提示。连续段按前一物理动作系列识别，环岛使用共同系列而非某个出口子动作。超过 1000 米按 100 米、超过 10 公里按 1 公里向下取整。从一公里起使用公里，中文读法包括“两公里”“两百米”“一点二公里”“二点一公里”。同一动作首次规划时固定首条触发点与文案，不在离开前一路口的某一采样帧重新取整。

固定距离档位为 2000／1000／500／200／100 米，20 米为独立执行档位。首次在两档之间发现动作时，按原始距离与两档中点的关系归属档位：达到中点时把较远档延后，否则把较近档提前，后续保留更近档。例如首次 388 米归 500 米档，报 350 米并保留 200 米；首次 300 米归提前的 200 米档，报 300 米并在此统计路口序号，不再重复 200 米。文案距离单独取整，归属档位的路口计数、近端文案及速度条件仍适用。首次 50～100 米归延后的 100 米档，初次 25 米等待 20 米执行，初次不足 20 米立即执行。100 米档触发当时车速达到 60 km/h 就跳过该档，但仍提前准备其音频；独立执行区间不受档位归属或速度过滤影响。当前动作出口到下一动作入口不足 100 米，且下一动作首次提示时的剩余距离也不足 100 米时，执行提示可附加下一动作。连播文案中的距离从当前动作起点算起，例如“左转，然后六十米左转。”，后一个动作仍有独立执行点。

非直行路口动作在 200 米档的实际触发点统计该点至动作点间的非次要路口，包含目标路口，用第几个路口说明目标；该档提前或延后时，计数起点随之移动。首报归 500 米档时先报距离与动作，归 200 米档时直接附加序号，归 100 米档时不补造已略过的计数语义。计数区间内的直行路口播报“直行通过第x个路口”；500 米档实际触发点至计数点间的直行路口播报“直行通过当前路口”，不参与该动作的序号。两种通过提示都在入口前约两秒或 20 米处（取较早者）触发，首次已不足 20 米则立即提示，并在路口通过后结束。目的地等非路口目标不使用路口序号，但其前方 500 米内真实经过的路口仍可产生无编号辅助提示。转向序号、逐口辅助和密集直行独立判定。符合条件的非次要直行路口（含匝道口）可以同时参与计数与密集链。实际非直行导航动作断开密集链。直行路口按入口间距不足 200 米构成最大链，至少三个时在首口前 200 米产生一次密集辅助提示，结束于倒数第三口末端。已入队的密集直行提示保留本次规划的结束点。密集辅助仅在固定 200 米点播报，首次已错过该点、该点早于前一非直行动作结束点或该结束点未知时不补播。辅助语不进入导航动作前驱链，环境事件也不影响该链。

接口是否有效按其所有原生输入、输出车道端点中最外侧两点的水平间距判断，至少 3 米有效。对于交叉路口，只有本次直行入口、出口有效且没有其他有效接口时，本次通过为次要路口；从无效接口直行到另一无效接口仍按普通路口处理。交叉路口与无交叉的多接口匝道口在代码中区分，在面向玩家的提示中统称路口。匝道口还要求本次行驶入口具有至少两个可达的物理出口接口；对向出口或同一接口的多条车道不增加该数量。只有满足本向选择条件的匝道口参与计数和密集链，单出口汇入不计作路口，但独立的并线动作检测仍保留。

环岛预告为“距离后，进入环岛”，100／20 米附加出口编号；入环后每个出口前约 20 米提示经过出口或驶出环岛。测速事件按同一模型提供 500／200 米普通预告，不包含 100／20 米档位。同类环境事件以先前事件的真实结束位置约束首条预告，不同类环境事件及导航动作互不阻挡；首次可播距离不足 500 米时，按 50 米向下取整即时提示，原始距离达到 350 米则保留 200 米档，否则跳过，低于 50 米时不读出零米。无导航时仍可沿唯一必经路径进行测速预警。

已校准测速和车道变窄分别拥有同类前驱链。未校准探头仍是独立的固定接近提醒，不具已确认的道路顺序或监测边界，不作为后续已校准测速或其他未知提醒的前驱。无可用沿路坐标时，直线距离回退仍保留已知道路长度下限约束；前一测速点的结束位置未知时，后续同类首条预告等待有向通过事实补齐，不能提前构造结束点。

导航动作和环境事件分别规划前驱链；后者不会改变导航首条简报的位置。同次环岛的进入预告、进入执行与环内出口提示共用一个语音系列，后续出口提示可覆盖尚未播放的入环或早出口提示。系列按物理组件、入口接口和本次沿路入口位置识别，同次更改所选出口不拆分系列，再次绕回则建立新的系列。路口系列结束于所选预制件路径末端，环岛系列结束于整个组件的对外出口，测速系列结束于监测点通过事实。结束点与语音点按沿路顺序消费，严格越过结束位置后在同一原子队列批次取消该系列待播项，不使用按年龄淘汰或额外结束墓碑；已开始的片段允许播完。未知结束位置等待数据补充，不将动作开始位置当成结束位置。

诊断页显示完整事件数、触发点、待播内容及最近触发结果。`motion.jsonl` 中的 `Guidance` 字段包含同一诊断。导航事件规划、播报时间线和触发条件分别由 `NavigationEventPlanner`、`GuidanceTimeline` 和 `SpeechTriggerScheduler` 处理。宿主通过 `NavigationRuntime.ProcessFrame` 采集导航和测速结果，由 `GuidanceCoordinator` 发布播报计划，并由 `GuidancePlaybackManager` 选择音频。语音准备测试通过 `SpeechPreparationCache.GetResult` 读取音频，播放测试使用三参数 `ApplyBatch`。启动时由 `SpeechPackSettings.Recover` 恢复已验证的语音包快照，语音包格式测试直接走 `SpeechPackResources`。

## 导航生命周期与城区提醒

`GuidanceNotification` 表达导航开始与路线重算等即时事实，不是空间播报系列，因此不要求人为设置结束点。这是空间系列结束点约束的明确例外；普通导航及环境预告仍必须附带真实结束点。通知复用 `GuidancePlaybackManager` 的优先级、缓存、暂停及会话重置，优先级为 5（执行提示为 0，普通预告为 10），不另开音频播放器，也不打断正在播放的片段。宿主元数据准备后即可提供行程估算，通知不必等待附近区块扫描。

`NavigationJourneyTracker` 仅观察新鲜且正在推进的遥测与有效路线。`NavigationRouteState.Accept` 根据 SDK 路线快照及 `RouteContinuity` 判断路线连续性。收到从后一节点开始的 SDK 路线快照时，若路线几何及终点信息一致，只推进当前位置指针。收到超出此前已知路线末尾的新节点时，按路线替换处理，递增连续性代次。跟踪器根据代次变化识别重算，连续变化在五秒内仅提示一次。数据无偏航原因标志，不根据地图匹配失败声称偏航。行程概览直接累计当前 SDK 路线快照的首个接口至终点的道路长度与预制件校正弦长，不依赖玩家位置、朝向或道路匹配，也不扣除首段已行驶部分。开始和重算通知等完整行程估算就绪后才入队，每个请求成功估算一次；失败记录原因，五秒后重试。路线关闭且 SDK 剩余归零时清理导航及城区系列，不另播到达确认。

`RouteJourneyEstimator` 沿含有确认终点的 SDK 路线快照中的物理节点引用复用宿主 `Road`／`Prefab`。普通道路取已存储的 `Road.Length`；预制件始终取入口、出口控制节点的三维直线距离并乘 `JourneyEstimationCalibration.PrefabDistanceFactor`，不读取全程 PPD 或重新扫描区块。统一系数为 1.028：八区域离线最短时间路由的 4,800 条完整路线、295,026 次预制件通行中，原生曲线累计长度与控制接口直线累计长度之比为 1.0278627098，按累计长度及路线经过频率加权，不取各通行比值的算术平均，也不包含人为参考线接缝。这是粗估校准样本，并非官方全图真实交通分布。SDK 中间未识别 UID 只在首尾同属一个预制件且不跨越其他已知道路边界时合并为一次通行；连接或终端不完整则返回未就绪。SDK 距离只用于校验节点顺序与完整终端，不参与世界距离换算；不做玩家位置匹配或首段投影。同一道路重复经过时按路线中的每次通行分别累计。

估算速度复用已预热 `TrafficRuleDefinitionReader.RoadCategoryLimit` 的国家货车道路类别限速，不加入标牌或区域限速；预制件沿路线借用两侧最近普通道路中较低的类别限速，单侧已知时使用该侧。现实时间为驾驶段 `世界米数 / (类别限速 × 0.8 / 3.6)` 之和，再对每次已确认的轮渡连接增加60秒，轮渡距离为0。`FerryJourneyIndex` 在全局准备阶段复用宿主港口对象及其预制件接口，读取 `/def/ferry/connection/` 中的明确港口连接；每次查询只查该索引，不按空间距离猜测海路。港口陆路仍正常计入，预制件不会跨轮渡借用另一岸道路限速。缺少剩余路段的类别限速时不猜测时间，SDK 的缩放距离和剩余游戏时间都不作为替代值。

`NavigationDestination` 只在稳定导航路线中已确认的零距离终端 UID 与已确认连续世界路径末端一致时生成终点动作，距离采用该路径的世界弧长。终端缺失或处于货场自由行驶区域时不编造距离。终点沿用普通预告／20 米执行及前驱结束规则，不当作第几个路口；预告“到达目的地”，执行提示“到达目的地附近，导航结束”。

`CityEntryEventBuilder` 沿已确认的定向导航连接读取快照 `SignProjections`，以模板、方向和归属明确的 `Urban=true` 标牌生成 `city-entry` 环境事件。不同入口各有提示，同一有向位置的并列牌共用一组提示。优先使用扫描器的现成投影索引。缺少索引时，以 `RoadTrafficRuleData` 与完整 PPD 路径集合的引用为键复用补建结果。标牌缓存点按当前路线重新投影，避免采样密度不同导致触发距离偏移。城区事件使用独立的 `EnvironmentPreviewPlanner` 和同一全局路线坐标，复用 500／200 米及首次短距离规则，并在经过标牌时结束播报系列。

## 导出预制件导航线路 SVG

无需启动游戏即可从本机官方游戏资源读取 PPD，输出真实几何、方向箭头、曲线索引、原始后继表，以及各入口车道可达的出口车道：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/export-prefab-svg.ps1 -GamePath "<ETS2 安装目录>" -Prefab "/prefab2/cross_temp/un/un_cross_2-2_2m_offset_x_1-1.ppd" -Output "artifacts/maps/cross-two-lanes.svg"
```

首次使用或导出工具源码变更后正常执行；后续可添加 `-NoBuild` 复用已有构建产物。可选 `-GameLog "<game.log.txt>"` 按日志选择官方归档与支持的启用模组检查。工具不启动宿主、不安装 DLL。

图中数字是预制件内的原始 `NavCurve` 索引；入口/出口表使用原始控制节点编号和车道槽位，均从 0 开始。颜色表示能到达该曲线的入口节点，多入口共享曲线使用紫色。曲线采用原始位置、旋转和长度重建，整体保持 XZ 比例；控制节点参考点、曲线交叉均不意味着存在车道连接，以 `NextLines` 和可达表为准。可达性表示存在某条内部路径，可能经过环路，不自动代表允许直接横向换道。


## 车道合并与虚拟换道

无冲突汇合由 `RoadJoinTopology.IndependentEntries` 单独识别：至少两个入口，各入口车道一一保留，仅有同一个出口，入口之间的出口车道集合互不相交。只有此类结构使用 `RoadJoinPriorityScorer`；存在共享出口车道的真实并线不使用评分。坡度、方向、车道数各分配 10 分：坡度权重为 `1/max(坡角差绝对值,0.1°)`，方向权重为 `1/max(水平角差绝对值,0.5°)`，车道权重为入口车道数，每项按所有入口权重归一分配，左侧偏好为 0。最高分必须领先每个其他入口至少 5 分（等于 5 接受）才确定主路。任一入口缺少必要数据时，保留全部竞争者且不判定主路；优势不足亦保留未知。

`RoadPathSource` 为当前已加载的预制件快照附加 `RouteEdge.JoinPriority`，由接近及已经进入预制件的两处 `RoadJoinClassifier` 调用共同使用。方向取原生入口／出口切线的水平夹角；纵坡取关联 `Road.InterpolateCurve` 的真实世界曲线，采入口前末 20 米及出口后首 20 米的升高量／水平里程坡角，约每 0.5 米采样。窗口不足时仅沿唯一相连的已加载普通道路延伸；不把预制件控制节点到车道端点的人为连接段计入坡度。道路窗口按节点与方向在本次快照构建中复用，评分随新快照重建，不读取额外地图文件。`无冲突汇合主路评分` 日志保留每项得分、主路领先分或缺失原因；可从 `JoinPriority.Measurements/Scores` 检查完整竞争集合。确定的主路标为 `Continuing`，其他入口仍走既有 `Entering` 处理；未定保留原有未知连接屏障。

车道路线继续使用官方物理节点作为入口、出口约束，预制件内部路径保留原始曲线索引。算路优先减少跨越相邻车道的总次数，再比较路径长度；跨两条车道计两次，不额外计算一个重复的横向切换量。当前位置用于约束当前车道，位置变化导致车道归属变化时重新选路。普通道路上的车道切换、以及直接相接且平行的车道端口之间，可使用明确标记的虚拟换道连接；它不是原始 `NextLines`，也不代表已解析道路标线许可，不用于车辆控制。

`LaneMergeDetector` 先由共享后继曲线确认合并，再由 `MergeBlinkerDirection` 检查共同后缀前的两条竞争曲线：一侧为 `Left/Right`、另一侧为 `NoBlinker/NoBlinkerForced` 时，前者为并入车道，后者为延续路线。`PrefabPathGeometry` 将每段 PPD 原生转向灯指令与 `CurveIndices` 一一保存；读取紧邻本次合流的竞争段，不使用整条链上更早的转向灯或共同下游的灯光。同灯、双灯、缺失及灯光与车道侧向位置矛盾时，诊断保留 `Uncertain`，`MoveLeft` 与主次车道字段为 `null`，不产生带方向的合并动作，也不以曲率兜底。角色判定不依赖上游入口来源。之后沿两条真实车道的几何历史测量平行接近区间：以约 1° 的切向容差和相邻车道间距检查，长度包括末端收敛段，以与汇合点的距离统一。距离按 2 米采样；确认达到 500 米即可分类，无需继续寻找全长。道路上的车道位置由参考曲线及接口横向偏移重建，并非游戏直接导出的车道轨迹。

不足 500 米且已观察到平行段起点时，产生 `Silent` 动作；达到 500 米时产生 `DistancePreview` 环境事件，沿同一系列规划 500／200 米通知，不包含 100／20 米执行提示。数据范围或连接歧义导致上游长度不能确认时，诊断保留 `Uncertain`，使用静默动作防止过早结束等待。已进入本次合并接近的状态保持到驶过实际公共曲线起点，避免规划车道短暂变化导致长距离简报提前出现。已识别环岛继续由环岛导航处理，不插入独立匝道合并动作。车道通知结束位置使用原生共享下游曲线起点的沿路投影，即侧向车道实际合并完成处，不能用提前预告位置或整个预制件出口替代。

`NavigationAnnouncementMode.Silent` 使用正常阶段消耗状态，但规划和执行均不产生音频文本、不调用音频就绪回调，也不触发提示音；`NoticeAt500` 只预热并执行一次固定提醒，首次发现已在 500 米内时立即尝试播报。`NavigationDiagnostic.LaneMerges` 和“车道合并判定”日志保存侧别、长度依据、分类与汇合点距离，可随回放分析。


## 特殊环岛定义库

`Plugins/LinkEts2Nav/Data/special-roundabouts.json` 存放经过人工核对、无法通过原生闭环算法识别的环岛。它作为嵌入资源随插件发布，不需要另装数据库服务。新增或修改定义后重新构建插件。

- `id`：定义的稳定标识，不能重复；`description` 记录资源特征。
- `members`：成员列表。`key` 是定义内的别名；`resource` 为完整 PPD 路径，`curveCount` 和 `controlNodeCount` 为预期结构。单成员可省略 `instanceUid`，匹配此资源的各个地图实例；组合的每个成员都必须填写十六进制地图 UID，防止把使用相同资源的其他路口拼在一起。
- `referenceCircuit`：按行驶方向排列的参考曲线，每项用 `member`、`curve` 定位，并以 `expectedNext` 校验该曲线原生的同对象后继。参考环用于几何中心及通行方向，不决定哪些原生接口存在；不要求参考环的闭合连接实际存在，也不会把该连接加入游戏行驶图。
- 组合可包含普通道路成员：只填 `key` 和 `instanceUid`，省略 `resource`；参考曲线编号 `-1` 表示道路 Node 到 ForwardNode，`-2` 表示反向。道路成员的 `expectedNext` 可以为 `null`，因为后继由地图接口 UID 连接。

所有成员及参考曲线加载完成后才建立特殊环岛，允许组合跨区块延迟完成。明确的特殊定义优先于自动识别结果。资源结构或校验连接变化时跳过旧定义，并在地图诊断中留下记录；地图缺少引用时仍等待补充数据。出口分组、接口匹配及出口编号沿用正常环岛的实现，不按预制件名称猜测出口。

当前包含赫尔辛基港口的 `balt_r1_x_r2_round_tram_helsinki.ppd`。其参考顺序为 `30 → 31 → 26 → 32 → 12 → 34 → 36`；最后回到 30 仅表示参考顺序闭合，不是新增的车道连接。

希腊三岔环岛 `5322C90BB5150001` 也有实例级定义。自动识别走到曲线 `19` 时选中了驶出支路 `15`。已核对的原生闭环为 `27 → 23 → 17 → 13 → 19 → 14 → 21 → 16 → 22 → 27`。运行时和离线扫描都通过环岛索引将该实例排除在 V3 路口选道和正向合流检查之外。


## 交叉路口与角度指引范围

路口选道按实际放置实例的有向进路分析。先应用玩家通行权限，再沿 PPD 原生连接追踪所有可达出口。本进路遇到原生交叉冲突时按平面路口处理。无冲突的独立分流按匝道处理，其余进路无需路口选道。

标志依据 [SCS Blender Tools 的 PIF 定义](https://github.com/SCSSoftware/BlenderTools/blob/master/addon/io_scs_tools/consts.py)：记录组头中的 `0xF0` 表示组大小，`0x10000` 是分流、`0x20000` 是汇合；两类均排除。`0x40000` 的尖角交叉仍属于交叉。组内曲线再按原生 Next 关系追溯入口及出口，排除同入口车道交织和同出口收敛。无有效交叉记录时不猜测。

V3 从同一进路沿程最近的原生冲突入口出发，沿对应曲线向上游搜索。每个截面同时与进路的所有通行路径求正向交点。首个覆盖所有路径、相邻实体车道横向间距至少 3.00 米且最大水平航向夹角至多 10° 的截面，决定车道数量、左右顺序及可达出口。共用的原生车道只计一次，之后按导航出口筛选。信号灯、停止线和让行线资料独立供地图其他功能使用。

入口切向分布超过 10° 时，沿地图节点及原生车道接续向上游合并直连预制件，再在组件的对外进路上搜索。运行时与扫描器都使用 `RoundaboutMapIndex` 的已识别成员名单。正向合流检查限于从截面至冲突入口的实际逆扫区间。违反 [离线地图契约](#离线地图契约) 时，异常记录地图实例、进路、曲线或接口证据及复现脚本。

使用 `./scripts/audit-junction-lanes.ps1 -GamePath <ETS2 安装目录> -Output <报告.json>` 离线扫描基础地图和已挂载的官方 DLC。报告包含独立枚举的原生进路与出口、分类、合并对象、冲突入口、截面、车道顺序、可达出口及契约失败。已识别环岛单列。`hw_2-2_x_road_1_t_large.ppd` 和 `hw_2-2_x_road_1_t_large_uk.ppd` 仍正常分类和计算选道，报告逐个出口列出计算状态、可用车道和提示。无合法截面和逆扫区间内的正向合流记入这两种模型的选道诊断，已找到的合法截面继续用于运行时引导。通用地图连接契约继续执行。完成全部组合且检查均通过时，脚本返回 0。

`NavigationManeuverDetector` 将全部角度分类统一为路口规则 `ClassifyJunctionAngles`：左转、右转、掉头、左右前方及直行均只在已确认交叉路口计算。普通道路节点分岔和未经确认的预制件不调用这组规则。基于车道连接结构的合并、驶出和已识别环岛仍按各自规则处理。`ComponentContinuityIndex` 提供车道接续证据，`ComponentManeuverPlanner` 根据已选通路规划汇入和驶出动作。


## 沿路径模拟临时限速

后台扫描通过 `ProjectedSignBuilder`／`SignProjector` 将标牌投影到有向道路和原生 PPD 连接上，保存标牌 ID、投影点、沿线位置及规则动作。此阶段不向其他道路传播限速，也不为合流点合并临时限速。接口处的平行曲线按共同入口／出口挂载，邻接预制件在同一有向接口上的候选属于连续道路。

`SpeedLimitResolver.ResolveToCamera` 使用当前游戏导航路径；无导航时使用已有的唯一必经路径。以 SDK 当前实际限速初始化一个临时值，只依次执行当前位置之后、探头之前的标牌事件。新数值覆盖旧数值；解除标牌一次清空临时值，不维护叠加栈。路径未连续到探头时不猜测另一支路的限速；相同探头的结果随玩家位置、导航路线和 SDK 种子重新计算，不按探头 ID 缓存。标牌缓存的世界投影点会重投影到实际路径采样线，避免两种采样密度的里程差异。

数值牌和 SDK 初值先受探头所在数值交通区与国家货车最高限速约束。所得值高于道路默认时，沿已经加载的路线核对该数字生效处到探头之间的国家、有向车道类别和城乡区域。环境连续时允许牌示提高乡道或城区默认限速。例如瑞典乡道默认 70，路牌为 100，货车最高 80，探头播报 80。若经过其他道路类别或驶入新城区，则较低的目标默认值仍生效。解除牌清除临时值。若 SDK 种子不可用或未来标牌归属未确认，则保持未知，直到遇到明确的设置或解除标牌。[SCS 限速字段说明](https://modding.scssoft.com/wiki/Games/ETS2/Modding_guides/1.25#Speed_limits)

运行时停止生成、比较和记录当前位置的预估限速；车辆 SDK 实际限速仍作为路径仿真种子与回放原始遥测保存。旧回放的比较诊断字段继续兼容，但不再由预警流程填充。离线验证应选择回放前方目标点、恢复当时导航路径并模拟到该目标，而非重新启用当前位置比较监测。

### 地图名称清单和货场语音

离线导出当前启用官方地图及 DLC 的城镇定义、城镇标牌、所有其他标牌文字候选和货场显示名：

```powershell
dotnet run --project tools/LinkEts2Nav.Probe -- --game-path "<ETS2安装目录>" --game-log "<game.log.txt>" --export-map-names artifacts/map-names
```

此命令逐区块读取全地图，仅用于离线准备，不启动游戏。`inventory.json` 保留名称原文、定义或标牌 UID/区块来源、未分类文字及解析诊断。`names.txt` 是定义及结构化城镇标牌名；`candidates.txt` 还可能含道路编号、设施、距离和不可确认可见性的模板文字，须先审核，不能把它等同于城镇表。静态纹理上没有文本对象的文字无法从本接口读取。完整名和牌面短名分别保存，不自动共用发音。

`names.000.jobs.json`、`company-names.000.jobs.json` 等按每批最多 2000 条导出，与 Speech 工具的 `--import-pack --jobs` 直接兼容。任何语音库按 jobs 中的 `Text` 和 `File` 生成 WAV 后都可导入；也可编辑文本列表，再使用 `--export-jobs --kind city-names --texts <文本文件> --output <jobs.json>` 重新导出。候选词另有 `candidates.NNN.jobs.json`，不要未经审核批量调用付费服务。批次独立导入输出目录，合并名称包前须满足运行时 4096 项及 2 MB 清单限制。

目的地通过终端节点所连接的预制件与唯一 Company 的原生父子关系确认，不使用最近货场猜测。能够确认名称时，仅最终提示或最后转向附带的“然后到达”使用货场名，远距离提示仍称目的地。名称片段放入语音包历史目录 `CityNames`；缺少精确名称片段时保留诊断，音频回退为通用目的地，不把外语货场名交给本地模型。

`NearbyMapSnapshot.RoadNames.Query(itemUid)` 接受道路或预制件 UID，返回 `Found`、`Unnamed` 或 `Unresolved`。当前原生 Road/Prefab 不暴露道路名，旧式牌的 Road token 也不是道路 UID；没有确证绑定时返回 `Unresolved`。接口可接收带来源和可选入口/出口方向的明确绑定；不会把模板名称、附近城市或道路编号误作道路名称，也不会把未解析误报为无名道路。

里程目标定义可单独补导出，无需再次扫描地图区块：

```powershell
dotnet run --project tools/LinkEts2Nav.Probe -- --game-path "<ETS2安装目录>" --game-log "<game.log.txt>" --export-mileage-targets artifacts/mileage-names
```

`mileage-targets.json` 保留 `mileage_target` 的默认名称、短名/语言变体、目标节点 UID 或目标坐标及搜索半径；目标节点表示牌面指向的远处地点，不代表该标牌所属的本地道路/出口。`mileage-names.txt` 和分页 jobs 可补充既有名称语音包。SCS UTF-8 十六进制转义会解码，已知排版标签会从播读文本中移除，原文字面量另行保留；未知转义/标签记录诊断，不擅自转成发音。里程目标也可能是设施等地点，不应把全部目标称为城镇。

完整 `--export-map-names` 同样包含这些定义，并额外采集 `sign_template_mileage` 对象的实际文字覆盖；运行时城区名称提取仍保持原有规则，未因离线扩大采集而改变。

### 条件区间触发

`SpeechTrigger.Window` 可指定轮询起点、回调和起点是否必须越过；`SpeechTrigger.AlongMeters` 仍为强制触发终点。`SpeechTriggerScheduler` 仅对新鲜、启用、未消费且已进入区间的触发器调用回调，传入事件、当前沿路位置、速度和时间；到达或越过终点时直接入队。回调不负责合成或播放，音频在规划后提前准备。区间不排斥其他系列，触发后使用共享播放器的优先级及系列覆盖；系列结束仍会取消待播项。回调本身不写入回放，区间边界会随诊断保存。

导航最终执行提示使用此机制：区间从该动作最早合法播报位置开始，以原20米触发点为终点；回调判断剩余沿路距离是否不超过当前速度对应的两秒车程。因此低速最迟20米触发，高速按两秒车程提前入队，且不会越过上一动作结束边界提前触发。触发后同系列较早的预告被消费，减速不会使已触发的提示重新等待。该规则决定入队时机，不保证播放器立即开口。

### 城市名独立语音片段

`CitySignNameReader` 从入城标牌模板的板面绑定、文本对象 ID 和实例文本覆盖读取原始 Unicode 城市名，多个不同文本无法确定名称时保留普通城区提示。运行时只启用启动时已校验的 `SpeechPack/CityNames` 名称，避免本地模型跳过词典外地名。

准备 UTF-8 文本文件，每行一个城市原名，再显式调用 Qwen 生成独立名称片段（使用 API 额度）：

```powershell
dotnet run --project tools/LinkEts2Nav.Speech -- --generate-city-names --keys .api-keys --output artifacts/speech/qwen-longanhuan-v3.1/CityNames --texts city-names.txt
```

工具保留并复用已有校验通过的名称，只生成缺失音频。`dev.ps1` 的部署步骤会复制该目录；下一次 Run 会加载名称清单。运行时将本地生成的距离与“进入”前缀、预生成名称、“城区，请注意减速慢行”后缀统一为 24 kHz 单声道 PCM 后拼接，并缓存完整句子。片段缺失或校验失败时使用普通城区提示，不将外语名称交给本地模型，也不自动发起云端请求。音频与清单属于本地产物，不提交源码仓库。


### 统一游戏数据查询

每个启用的地图数据集由一个 [GameDataManager（GDM）](rules-manual/game-data-manager.md) 管理。后台启用阶段调用 `Prepare`，准备通用定义、限速定义、标牌目录、货场名、国家及轮渡索引，不依赖玩家位置。区块和模型几何仍按附近区域及导航走廊补读。

功能按对象查询，不选择数据来源：

- `data.Map.GetItem<T>(uid)`、`GetNode(uid)`、`ConnectedItems(uid)` 查询原生对象及连接；`GetItems<T>()` 复用类型索引。
- `data.Map.GetSector(coordinate)` 一起提供区块元数据及关联对象；跨边界道路可关联多个区块。
- `data.GetPrefab(uid)` 一起提供预制件实例、SII 定义及按需读取的 PPD 描述。`World` 提供模型、标牌、预制件定义与资源路径的关联。
- `data.Map.Items`、`Nodes`、`Sectors`、`Header` 保留通用访问能力，未被当前功能使用的原生对象类型也可查询。
- `data.GetSii(path)` 提供完整单元、按类和名称的索引以及 include 信息。`GetResource`、`GetFiles` 和模型描述接口用于尚未建立专用投影的资源，后续功能仍通过管理器访问。

固定资源按规范化路径读取一次，每份 SII 根文档解析一次。include 文件字节、目录清单、读取失败、PPD、PMG 定位点及 PMD 变体均共享缓存。现有文件系统构造接口保留给离线工具，其内部也转入管理器。新增功能优先接收 `GameDataManager`，不要自行打开游戏资源。

数据集对应固定的游戏安装及模组选择，挂载变化时创建新管理器。返回的原生对象和 SII 单元是共享对象，调用方只读，不修改所属地图、节点引用或属性。固定定义可并发查询，区块补读及派生索引由后台扫描工作线程管理。重复请求相同区块集合时，管理器直接返回已解析的窗口。六种原生区块文件和 PMG 模型文件的解压字节共用 32 MiB 缓存，优先保留最近访问的文件。复访已淘汰的原始文件会从当前挂载重新读取。单个文件超过上限时仅供本次读取，已打开的流、先前返回的地图和已解析的 PMG 挂点仍然有效。

为限速查询额外读取相邻区块时，缓存城区和交通区域的坐标及规则。导航需要这些区块时再读取其中的路线连接。退出游戏或切换到其他游戏时，插件释放该次运行使用的地图缓存和归档挂载。

同一地图窗口的路名、环岛标注和测速候选由后续扫描共用。环岛构建时只组装一份连接查询表，各区块分别完成其搜索并发布结果。

宿主已公开的地图对象直接复用。后台从区块补读的道路和预制件在解析后释放用于渲染的地形网格。补读的顶层模型仅在启用 `ModelHookups` 时保留，供测速挂点查询。宿主 SII/PPD/PMD 单例缓存目前没有同步保护或只读快照接口，管理器不在后台修改其全局文件系统，也不反射私有缓存。需要的定义统一由当前数据集解析，避免多个功能各自解析同一文件。`Statistics` 可检查资源读取数、目录扫描数、SII 解析数及原始资源缓存大小。
