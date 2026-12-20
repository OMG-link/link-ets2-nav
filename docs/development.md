# 开发指南

[重构路线图](roadmap.md) · [模块边界](rules-manual/module-boundaries.md)

## 开发环境

Windows x64、Git、.NET 10 SDK。推荐使用 VS Code 和 C# Dev Kit。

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

`src/` 下的[各模块](project-references.md)独立编译。[主逻辑](../src/Main/LinkEts2Nav.csproj)生成 `LinkEts2Nav.exe`。共用源码放在 `src/Shared/`，由使用它的工程显式引入。导航资源放在 `assets/navigation/`。

工程只引用[引用图](project-references.md)中直接使用的模块。例如规划模块引用了导航路线与定位，仍然无法通过它引用游戏输入与会话。

运行 `dotnet test tests/ModuleAccess.Tests` 验证工程边界。测试核对工程清单、直接引用和编译器实际收到的引用，再逐对验证模块内部入口的访问权限。调整引用关系时一并更新引用图和[测试清单](../tests/ModuleAccess.Tests/ModuleGraph.cs)。

### 调用方限制范例

[语音触发](../src/SpeechTrigger/SpeechTrigger.cs)可以调用 `SpeechPlayback.Prepare`。两个规划模块可以用模板创建语音实例，直接请求预备会报编译错误 `NAV001`。语音功能尚未实现。

`src/` 下的工程自动加载[编译检查](../tools/ModuleAccess/ModuleCallAnalyzer.cs)。`NAV001` 会列出调用工程、目标工程、方法签名和返回类型。经人工审批后，将对应条目写入[调用清单](../src/ApprovedCalls.txt)。

`NAV001` 检查 `LinkEts2Nav` 和 `LinkEts2Nav.*` 各程序集间的静态可解析方法调用、方法引用和构造函数调用。

### 为什么禁止对外公开无参构造函数（NAV002）

语音触发没有创建语音模板的权限。如果 `SpeechTemplate` 有公开无参构造函数，语音触发就能用下面的写法绕过审批。

```csharp
static T Create<T>() where T : new() => new T();
var template = Create<SpeechTemplate>();
```

`new T()` 里的 `T` 是类型参数，`NAV001` 看不到具体调用了哪个构造函数。因此 `NAV002` 在类声明处检查，禁止对外可见的类提供公开无参构造函数，包括编译器自动生成的构造函数。

- 仅在模块内部使用的类可声明为 `internal`。
- 其他模块需要无参创建对象时，将构造函数设为 `private` 或 `internal`，提供经审批的工厂方法，如两个规划模块使用的 [`SpeechTemplate.Create()`](../src/SpeechPlayback/SpeechPlayback.cs)。
- 带参构造函数仍可按调用方审批。

### 外部依赖（NAV003）

只有游戏输入与会话可以用 `MemoryMappedFile.OpenExisting` 或 `CreateOrOpen` 打开命名共享内存。TruckLib、SoundFlow、ASP.NET Core、Serilog 分别限 GDM、语音播放、UI、诊断日志直接使用。各模块均禁止引用 ETS2LA 宿主程序集。

### 回放来源（NAV004）

直接调用 [`ReplayRecorder.AppendData`](patches/split-diagnostics-replay.md#录制与回放)，以调用工程后缀作为模块名常量，如 `"GameInput"`。只有主逻辑可用 `"Main"` 结束一帧。方法引用和运行时计算的模块名会被拒绝。

## 维护依赖

The repository pins the four forks as Git submodules. Run `git submodule update --init --recursive` after switching branches. A development branch pins its matching local submodule development commit. When merging, first merge the dependency branch into the fork's `link-ets2-nav` branch, then merge the superproject changes with a pin to the fork's mainline commit. Publish only the fork's mainline branch.

- **地图解析。** [工程引用配置](../dependencies/Directory.Build.targets)将 TruckLib 接到同目录的 TruckLib.HashFs 和 TruckLib.Sii。主程序用 `LinkEts2Nav.NavigationOnly` 开启按需建立节点空间索引和精简归档条目。运行 `dotnet test tests/MapIO.Tests` 验证两种模式。
- **游戏侧 DLL。** 安装 Visual Studio 的 C++ 桌面开发工具和 CMake。运行 `.\scripts\dev.ps1 -Action BuildNative -Configuration Release` 单独生成 `artifacts/native/Release/LinkEts2Nav.Game.dll`。此操作只编译，安装到游戏前需核对游戏版本。

The native build checks the x64 DLL and its two SCS telemetry exports. Run `.\scripts\dev.ps1 -Action TestGameCommunication` to build the Windows probes and test framing and game state communication without launching the game.

## 实机录制

先用 `BuildNative` 和 `Build` 构建 Release 版。退出游戏后运行 `.\scripts\Install-GamePlugin.ps1` 安装或更新 `LinkEts2Nav.Game.dll`。每次录制时运行 `.\scripts\Start-Recording.ps1`，再自行启动欧卡 2。两个脚本默认从游戏日志定位游戏，也可用 `-GameExe` 指定 `eurotrucks2.exe` 的完整路径。

行驶结束后按 Ctrl+C 停止导航程序，及时从 `%LOCALAPPDATA%\LinkEts2Nav\Replay` 复制本次的全部 `part-*.lnr` 分片。每个正常关闭的分片都能单独用 `LinkEts2Nav.exe --replay <分片路径>` 回放。

## 回放与验收

已有样本保存在 `tests/LinkEts2Nav.UnitTests/Fixtures/` 和 `tools/LinkEts2Nav.Probe/fixtures/`。旧版回放工具及配套测试在 `pre-rewrite` 标签对应的工作树中运行，使用方法见该版本的开发指南。
