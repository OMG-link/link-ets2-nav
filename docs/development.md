# 开发指南

[重构路线图](roadmap.md) · [模块边界](rules-manual/module-boundaries.md)

## 开发环境

Windows x64、Git、.NET 10 SDK。仅安装运行时的环境还需要 ASP.NET Core 10 Runtime 来启动导航程序。推荐使用 VS Code 和 C# Dev Kit。

在仓库根目录执行以下命令。

```powershell
git submodule update --init --recursive
.\scripts\dev.ps1 -Action Check
.\scripts\dev.ps1 -Action Restore
.\scripts\dev.ps1 -Action Build
.\scripts\dev.ps1 -Action Test -NoBuild
.\scripts\dev.ps1 -Action Run -SelfTest
```

用 `.\scripts\dev.ps1 -Action Run` 启动，或在 VS Code 中按 F5 调试。按 Ctrl+C 退出。`%LOCALAPPDATA%\LinkEts2Nav` 下的 `Diagnostics` 保存日志，`Replay` 按容量滚动保留各次会话的回放分片。导出只包含本次会话。`-SelfTest` 在临时目录中验证启动、诊断和录制后退出。

## 工程结构

[程序入口](../src/Main/Program.cs)编译为 `LinkEts2Nav.exe`，只引用[驱动模块](../src/Driver/NavigationDriver.cs) `LinkEts2Nav.Driver.dll`。驱动负责初始化各模块和调度插件帧。[基础设施工程](../src/Infrastructure/)提供诊断日志和 `IModuleContext`。共用源码放在 `src/Shared/`，由使用它的工程显式引入。导航资源放在 `assets/navigation/`。

工程只引用[引用图](project-references.md)中直接使用的模块。例如规划模块引用了导航路线与定位，仍然无法通过它引用游戏输入与会话。

运行 `dotnet test tests/ModuleAccess.Tests` 验证工程边界。测试核对工程清单、直接引用和编译器实际收到的引用，再逐对验证模块内部入口的访问权限。调整引用关系时一并更新引用图和[测试清单](../tests/ModuleAccess.Tests/ModuleGraph.cs)。

### 调用方限制范例

按[模块接口约定](rules-manual/module-boundaries.md#通用约定)，功能模块只接收对方提供的 [C# 接口类型](patches/module-interfaces.md)。驱动模块可直接使用实现类。模块边界测试还会检查编译产物中的类型引用，包括只用作字段或参数的实现类。

例如[导航动作规划](../tests/ModuleAccess.Tests/BuildProbe/Planner.cs)可以通过 `IReplayAppender.AppendData` 追加自己的输入。即使取得了 `IReplayExporter`，调用 `SaveReplay` 也会报编译错误 `NAV001`，只有 UI 获准导出。

`src/` 下的工程自动加载[编译检查](../tools/ModuleAccess/ModuleCallAnalyzer.cs)。`NAV001` 会列出调用工程、目标工程、方法签名和返回类型。经人工审批后，将对应条目写入[调用清单](../src/ApprovedCalls.txt)。功能模块之间登记 `interface` 上的方法。驱动调用实现类的方法也须逐项审批。

`NAV001` 检查 `LinkEts2Nav` 和 `LinkEts2Nav.*` 各程序集间的静态可解析方法调用、方法引用和构造函数调用。

### 为什么禁止对外公开无参构造函数（NAV002）

假设 `ReplayRecorder` 有公开无参构造函数，其他模块就能用下面的写法绕过创建权限。

```csharp
static T Create<T>() where T : new() => new T();
var recorder = Create<ReplayRecorder>();
```

`new T()` 里的 `T` 是类型参数，`NAV001` 看不到具体调用了哪个构造函数。因此 `NAV002` 在类声明处检查，禁止对外可见的类提供公开无参构造函数，包括编译器自动生成的构造函数。

- 仅在模块内部使用的类可声明为 `internal`。
- 驱动需要无参创建对象时，将构造函数设为 `private` 或 `internal`，提供经审批的工厂方法，如主逻辑使用的 [`ReplayRecorder.StartBlackHole()`](../src/Replay/ReplayRecorder.cs)。
- 驱动调用带参构造函数仍须审批。

### 外部依赖（NAV003）

只有游戏输入与会话可以用 `MemoryMappedFile.OpenExisting` 或 `CreateOrOpen` 打开命名共享内存。TruckLib、SoundFlow、ASP.NET Core 分别限 GDM、语音播放、UI 直接使用。编译器将 Serilog 限于基础设施工程，审查时确认工程内只有诊断日志使用它。各模块均禁止引用 ETS2LA 宿主程序集。

### 模块名（NAV004）

[注册日志](../src/Infrastructure/Diagnostics/DiagnosticLog.cs)和[追加回放输入](../src/Replay/ReplayRecorder.cs)时，直接调用 `Register` 和 `AppendData`，传入本模块的名称常量。模块名取工程名后缀，如 `"GameInput"`，驱动模块使用 `"Driver"`。方法引用和运行时计算的模块名均会报错。

这两个调用必须在编译时确定目标方法。接收对象为 `dynamic` 时，`NAV004` 会拦截非泛型的 `Register(x)` 和 `AppendData(x, y)`。调用其他库的同名方法前，将对象转为对应的类型或接口。

## 维护依赖

The repository pins the four forks as Git submodules. Run `git submodule update --init --recursive` after switching branches. A development branch pins its matching local submodule development commit. When merging, first merge the dependency branch into the fork's `link-ets2-nav` branch, then merge the superproject changes with a pin to the fork's mainline commit. Publish only the fork's mainline branch.

- **地图解析。** [工程引用配置](../dependencies/Directory.Build.targets)将 TruckLib 接到同目录的 TruckLib.HashFs 和 TruckLib.Sii。主程序用 `LinkEts2Nav.NavigationOnly` 开启按需建立节点空间索引和精简归档条目。运行 `dotnet test tests/MapIO.Tests` 验证两种模式。
- **游戏侧 DLL。** 安装 Visual Studio 的 C++ 桌面开发工具和 CMake。运行 `.\scripts\dev.ps1 -Action BuildNative -Configuration Release` 单独生成 `artifacts/native/Release/LinkEts2Nav.Game.dll`。此操作只编译，安装到游戏前需核对游戏版本。

The native build checks the x64 DLL and its two SCS telemetry exports. Run `.\scripts\dev.ps1 -Action TestGameCommunication` to build the Windows probes and test framing and game state communication without launching the game.

## 回放与验收

已有样本保存在 `tests/LinkEts2Nav.UnitTests/Fixtures/` 和 `tools/LinkEts2Nav.Probe/fixtures/`。旧版回放工具及配套测试在 `pre-rewrite` 标签对应的工作树中运行，使用方法见该版本的开发指南。

新录制和重录将驱动条目写为 `Driver`。[回放解析](../src/Replay/ReplayReader.cs)读取旧文件时会将 `Main` 转为 `Driver`。同一条记录同时包含这两个名称时，按模块名重复报错。
