# 清理已被替代的方法

## 接口变更申请

申请将 `GameInputSession.Start` 从三参数签名统一替换为 [v1.2.0 已批准的五参数签名](../tasks/game-input/v1.2.0.md#主逻辑获批的接口)。

- 移除 `Start(CancellationToken stopping, Action<Exception> reportException, Action<Action> onStop)` 及其在 [`ApprovedCalls.txt`](../../src/ApprovedCalls.txt) 中的调用登记。
- 保留 `Start(CancellationToken stopping, Action<Exception> reportException, Action<Action> onStop, ReplayRecorder recorder, DiagnosticLog diagnostics)`，调用方仍仅限主逻辑。新增的两个参数传递本轮共用的录制器和诊断日志。

主程序已通过五参数签名启动实时会话。本次变更移除闲置的三参数签名，并迁移模块访问测试中的旧调用。回放入口沿用 `StartReplay`。

## 清理记录

按[代码质量约定](../rules-manual/module-boundaries.md#通用约定)核对各模块的生产调用、测试调用、接口审批和设计。测试调用不计入生产使用。

- **主逻辑。** 移除 `NavigationSession.StartRecording`。主程序已改用 [`StartRecorder` 和 `ConfigureRecording`](../../src/Main/NavigationSession.cs)，将录制器创建和关键帧配置分开。帧末写入失败的回归测试也改走这两个方法。
- **游戏输入与会话。** 移除旧三参数 `Start`，并删除早期 `EventBufferExample` 示例。事件回执用法参见正式实现 [`GameInputSession.EventStream<TEvent>`](../../src/GameInput/GameInputSession.cs)。
- **设计中已有用途的方法。** 保留 UI 导出用的 `ReplayRecorder.SaveReplay`、设计用于确定中断分片完整记录范围的 [`ReplayRecord.RecoverLength`](split-diagnostics-replay.md#文件格式)，以及游戏输入查询和语音模块的预留入口。

## 验收

- `dotnet build src/Main/LinkEts2Nav.csproj -c Release` 通过。
- `scripts/dev.ps1 Test -Configuration Release` 的 136 项测试全部通过。`OnlyMainCanRunGameInputAndSubscribeToSessionEvents` 使用五参数签名，核对主逻辑调用成功、其他模块的调用仍由 `NAV001` 拒绝。
- `scripts/dev.ps1 TestGameCommunication -Configuration Release` 通过。两组 C++ 原生样本均完成帧查询和事件订阅验收。
