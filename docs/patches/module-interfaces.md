# 功能模块通过 C# `interface` 相互调用

按[模块接口约定](../rules-manual/module-boundaries.md#通用约定)，由提供方在原工程中定义 `interface`。[主逻辑](../../src/Main/Program.cs)和[回放驱动](../../src/Main/ReplayPlayback.cs)仍可直接使用实现类。主逻辑传入本轮已有的实例，功能模块自行决定何时调用。保留原有工程引用、会话时序和文件格式。

## 接口变更申请

以下三组均已批准，按[现有调用清单](../../src/ApprovedCalls.txt)逐项替换。日志注册、写入和回放追加沿用同一批功能模块的权限，包括游戏输入与会话、GDM、导航路线与定位、两个规划模块、语音触发、语音播放和 UI。

### 1. 诊断日志

- `IModuleLoggerRegistry.Register(string module)` 返回 `IModuleLogger`。
- `IModuleLogger.Write(DiagnosticLevel level, string messageTemplate, params object?[] values)` 返回 `void`。

各模块仍自行注册并写入。[DiagnosticLog.Register](../../src/Diagnostics/DiagnosticLog.cs) 的返回类型由 `ModuleLogger` 改为 `IModuleLogger`，实现类 `ModuleLogger` 收回模块内。主逻辑直接注册，使用返回的 `IModuleLogger` 写入。

### 2. 录制与回放

[ReplayRecorder](../../src/Replay/ReplayRecorder.cs) 同时实现以下两组功能。同一会话共用一个录制器。

- `void IReplayAppender.AppendData(string module, ReadOnlySpan<byte> data)` 供上述八个功能模块追加输入。主逻辑仍通过 `ReplayRecorder.AppendData` 写入帧末记录。
- `void IReplayExporter.SaveReplay(string directory, string? comment)` 仅供 UI 导出。

### 3. 游戏输入与会话、UI

[GameInputSession](../../src/GameInput/GameInputSession.cs) 用已有方法实现两个独立的 `interface`。

- `bool IGameAvailability.GetGameAvailability()` 供 UI 查询。主逻辑仍直接调用原方法。
- `MapSource? IOfficialMapSourceProvider.GetOfficialMapSource()` 沿用[原元组和可空语义](../tasks/game-input/v1.3.0.md#官方地图来源查询)。本轮外部调用方仍为零。GDM 接入时另行申请此方法的调用权限。

仅主逻辑可调用以下三个启动方法。替换原签名，参数仍为必填且非空，返回类型不变。

```text
GameInputSession.Start(CancellationToken stopping, Action<Exception> reportException,
    Action<Action> onStop, IReplayAppender recorder, IModuleLoggerRegistry diagnostics)
GameInputSession.StartReplay(Action<Action> onStop,
    IReplayAppender recorder, IModuleLoggerRegistry diagnostics)
PluginUi.Start(CancellationToken stopping, Action<Exception> reportException,
    Action<Action> onStop, IReplayExporter recorder, IModuleLoggerRegistry diagnostics, IGameAvailability input)
```

## 调用限制与自动验收

- **移除旧权限范例（已批准）。** 语音接口留待语音模块设计时讨论。[语音触发](../../src/SpeechTrigger/SpeechTrigger.cs)和[语音播放](../../src/SpeechPlayback/SpeechPlayback.cs)保留工程和各自的 `internal` 空类。移除示例调用、模板和实例占位代码，以及 `Prepare`、`Create`、`CreateInstance` 对应的五条调用登记。
- [调用清单](../../src/ApprovedCalls.txt)删除被替换的旧条目。功能模块之间只登记 `interface` 上的方法，驱动仍须逐项获批。用 [ModuleCallTests](../../tests/ModuleAccess.Tests/ModuleCallTests.cs) 验证直接调用和方法引用。越权仍报 `NAV001`，例如 UI 可通过 `IGameAvailability` 查询，改用 `GameInputSession` 即失败。
- [ModuleCallAnalyzer](../../tools/ModuleAccess/ModuleCallAnalyzer.cs) 的 `NAV004` 同时检查 `IReplayAppender.AppendData` 和 `ReplayRecorder.AppendData`。两条路径均验证本模块名常量可用，冒名、运行时传入名称和方法引用均失败。
- [ModuleGraph.Verify](../../tests/ModuleAccess.Tests/ModuleGraph.cs) 检查功能模块的编译产物。即使只在字段或参数中引用其他模块实现上述 `interface` 的类，也应失败。保留原有工程引用和构造权限检查。
- [真实工程编译测试](../../tests/ModuleAccess.Tests/BuildProbe/Planner.cs)和[开发指南](../development.md#调用方限制范例)改用回放权限举例。普通、隐式构建均验证导航动作规划可追加自身输入，调用 `IReplayExporter.SaveReplay` 时触发 `NAV001`。构造函数和引用读写权限改用测试内声明的类型验证，保留外部依赖检查。

## 简化测试

- **游戏输入。** [GamePipeSession](../../tests/GameInput/GamePipeSession.cs) 在无需验证存储和日志输出时使用会话内的替身。[回放提交检查](../../tests/GameInput/GameReplayAcceptance.cs) 直接在 `IReplayAppender.AppendData` 中记录模块名、插件帧序号和字节副本，逐条与原录制比对。删除 `AfterSubmittingInputs` 和静态的 [SubmittedInputs](../../tests/GameInput/ReceiverObservations.cs)。[验收工程](../../tests/GameInput/GameInputAcceptance.csproj) 只引入 `Game*.cs`，新声明也须随正式源码编入。
- **写入失败。** `GameReplayAcceptance.RecordingFailure` 让追加替身抛出指定的 `IOException`，省去锁定分片。保留主逻辑的真实录制器，验证收到同一异常、文件只有初始关键帧、主循环只执行一帧。
- **UI。** [PluginUi](../../src/Ui/PluginUi.cs) 和 [UiRequests](../../src/Ui/UiRequests.cs) 直接使用上述依赖，去掉转接查询和保存的委托，仍可替换打开浏览器的动作。用替身直接测 `UiRequests.Handle`，验证每次有效查询只读一次可用性、无效请求不会触发保存。[ReplayPageTests](../../tests/Ui.Tests/ReplayPageTests.cs) 保留真实监听、停机时等待导出完成、跨会话导出内容及[诊断输出验收](../tasks/diagnostics/v1.1.0.md#自动验收)。

用 [scripts/dev.ps1](../../scripts/dev.ps1) 在 Debug 和 Release 下执行 `Test`、`TestGameCommunication` 和 `Run -SelfTest`。保留真实录制、回放和会话重启联调，无需启动游戏。
