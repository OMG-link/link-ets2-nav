# 统一模块启动参数和模块名

## 人工审批

已确认使用一个 `IModuleContext`，包含停止信号、异常上报、清理登记和诊断日志注册。录制与导出能力按需单传。模块名使用编译期常量，无需模块基类。

### 1. 将诊断日志工程改为基础设施工程

已批准复用现有工程及以下迁移范围。

将 `LinkEts2Nav.Diagnostics` 工程更名为 `LinkEts2Nav.Infrastructure`，同步更新解决方案和引用路径。

```text
src/Infrastructure/
├── LinkEts2Nav.Infrastructure.csproj
├── IModuleContext.cs
└── Diagnostics/
    └── DiagnosticLog.cs
```

- `IModuleContext` 定义在 `LinkEts2Nav.Infrastructure` 命名空间，由驱动模块实现。停止信号、异常上报和清理顺序仍由驱动管理。
- 诊断日志仍是独立模块，保留 `LinkEts2Nav.Diagnostics` 命名空间、原有签名和调用权限。[调用清单](../../src/ApprovedCalls.txt)中的日志接口仅变更所属程序集。
- [编译检查](../../tools/ModuleAccess/ModuleCallAnalyzer.cs)按程序集区分调用方。工程内由人工审查确认只有诊断日志使用 Serilog，诊断日志仍独立于 `IModuleContext`。
- `src/Shared` 继续存放由各使用方独立编译的源码。`EventBuffer` 和 `StorageWarning` 保持原样。

### 2. 新增 IModuleContext

已批准以下四个方法，仅向游戏输入与会话、GDM 和 UI 开放。

```csharp
public interface IModuleContext
{
    CancellationToken GetStoppingToken();
    void ReportException(Exception error);
    void OnStop(Action cleanup);
    IModuleLoggerRegistry GetDiagnostics();
}
```

### 3–7. 替换启动方法

第 3、5、7 项按原参数合并获批。第 4、6 项已单独批准使用同一个 `IModuleContext`，保持同步回放。五项均仅限驱动模块调用。

用 `context` 替换 `stopping`、`reportException`、`onStop` 和 `diagnostics`。两个 `StartReplay` 原来只接收其中的 `onStop` 和 `diagnostics`，改后也能取得停止信号和上报异常。保留其余参数和返回类型，移除旧签名。

```text
3. GameInputSession.Start(IModuleContext context, IReplayAppender recorder,
       string pipeName) → GameInputSession
4. GameInputSession.StartReplay(IModuleContext context, IReplayAppender recorder)
       → GameInputSession
5. GameDataManager.Start(IModuleContext context, IReplayAppender recorder,
       IOfficialMapSourceProvider maps) → GameDataManager
6. GameDataManager.StartReplay(IModuleContext context, IReplayAppender recorder,
       IOfficialMapSourceProvider maps) → GameDataManager
7. PluginUi.Start(IModuleContext context, IReplayExporter recorder,
       IGameAvailability input, int port, Action<Uri> openBrowser) → void
```

### 8. 扩展模块名编译检查（已批准）

将 [NAV004](../development.md#模块名nav004) 扩展到 `IModuleLoggerRegistry.Register` 和 `DiagnosticLog.Register`。日志注册和追加回放输入时，仅当编译器已绑定目标方法，且模块名的常量值与调用方不符时，才报 `NAV004`。

### 9. 分离程序入口和驱动模块

已确认拆分职责及[驱动改名和回放兼容](#模块名)。`Main` 保留命令行解析、帮助、单实例检查和 Ctrl+C 处理。主驱动、回放驱动、重录驱动及共用的会话管理、模块初始化和插件帧调度移入 `src/Driver`。自检也由驱动执行。

`LinkEts2Nav.Driver` 工程接替 `Main` 对各模块的引用和调用权限。原可执行工程只引用驱动工程。

已批准将 `NavigationDriver` 的以下四个内部方法改为公开静态方法，签名不变，仅限 `Main` 调用。

```csharp
int Run(string dataDirectory, string pipeName, int port, Action<Uri> openBrowser, CancellationToken exit);
int Replay(string dataDirectory, string path, long? startFrame, CancellationToken exit);
int Rerecord(string dataDirectory, string source, string output, CancellationToken exit);
int SelfTest(string dataDirectory, CancellationToken exit);
```

## 运行环境

主驱动的初始化代码应能直接看出各模块的业务依赖。

```csharp
var input = GameInputSession.Start(context, recorder, pipeName);
var gdm = GameDataManager.Start(context, recorder, input);
PluginUi.Start(context, recorder, input, port, openBrowser);
```

- 模块初始化时用 `context.OnStop` 登记清理动作，通过 `context.GetDiagnostics().Register(ModuleName)` 自行注册日志。诊断日志和录制与回放自身的启动入口保持不变。
- **停止信号和清理动作归属于同一批模块实例。** 主驱动和重录驱动按会话清理。[回放驱动全量重建](../tasks/driver/replay-v1.1.0.md#驱动模块)时，先取消旧实例的停止令牌，按登记的逆序清理旧订阅和旧实例，再为新实例提供新的运行环境。沿用本轮日志和录制器。
- 异步入口沿用[异常传递约定](../rules-manual/module-boundaries.md#通用约定)，以 `context.ReportException` 作为异常上报回调。保留[重录驱动](../../src/Driver/RerecordSession.cs)对 GDM 后台异常的帧号标注。
- 沿用[回放参与条件](../tasks/driver/replay-v1.1.0.md#接口变更)。本轮参与回放的业务模块仍为游戏输入与会话和 GDM，回放记录的二进制结构不变。

## 模块名

各模块用 `const string ModuleName` 标识自己。日志注册、追加输入、关键帧登记和回放分发复用同一常量。

沿用 `GameInputSession.ModuleName` 和 `GameDataManager.ModuleName`。驱动、UI 和录制与回放的常量仅在工程内可见，取值依次为 `Driver`、`Ui` 和 `Replay`。

新录制和重录的全局关键帧、帧末记录和重启记录统一写入 `Driver`。仅在[解析回放](../../src/Replay/ReplayReader.cs)时将旧条目名 `Main` 转为 `Driver`。同一条记录里两者同时出现，按模块名重复处理。

## 自动验收

- 主解决方案和原有测试工程均可构建。[工程引用图](../project-references.md)和[工程引用检查](../../tests/ModuleAccess.Tests/ModuleGraph.cs)与实际引用一致。
- `Main` 只通过驱动运行业务。除驱动名称外，命令行用法、输出和退出码保持不变。`Main` 直接调用业务模块或其他模块调用驱动入口均应编译失败。
- 旧启动签名已移除。已引用基础设施工程但未获批的模块调用 `IModuleContext` 仍报 `NAV001`。
- 基础设施工程可以使用 Serilog，其他模块直接使用 Serilog 仍报 `NAV003`。
- 旧回放能从头和从关键帧起播。重录后检查文件中的驱动条目名均为 `Driver`，新回放仍能正常播放。
- 驱动日志使用 `Driver`，其他模块的名称保持不变。传错名称常量报 `NAV004`。目标或名称无法确定时跳过名称检查。能确定越权的调用和方法引用仍报 `NAV001`。
- 初始化中途失败、会话重启和回放全量重建时，已登记的清理动作均逆序执行一次。重建后旧令牌已取消，旧订阅和回调已失效，新实例能继续工作。
- 保留[异常报告](driver-exception-reporting.md#自动验收)和[测试资源隔离](noninvasive-tests.md)的验收能力。主驱动、回放驱动、重录驱动及 UI 导出行为不变。
