# 自动验收与正式运行隔离

## 人工审批

已获准在补丁分支先行实现。以下两项均替换原有的 `Start`。

1. 游戏输入与会话在末尾增加管道名。回放入口不变。

   签名已批准。调用权限已批准，仅限驱动模块。

   ```csharp
   public static GameInputSession Start(CancellationToken stopping, Action<Exception> reportException,
       Action<Action> onStop, IReplayAppender recorder, IModuleLoggerRegistry diagnostics, string pipeName)
   ```

2. UI 在末尾增加监听端口和打开浏览器的回调。UI 在本次运行首次监听成功时调用一次，宿主负责打开实际的管理页地址。

   签名待审批。调用权限待审批，申请仅限驱动模块。

   ```csharp
   public static void Start(CancellationToken stopping, Action<Exception> reportException,
       Action<Action> onStop, IReplayExporter recorder, IModuleLoggerRegistry diagnostics,
       IGameAvailability input, int port, Action<Uri> openBrowser)
   ```

沿用[调用方限制](../development.md#调用方限制范例)。[UI 原验收](../tasks/ui/v1.0.0.md#验收)中的固定地址由正式驱动指定，监听及端口冲突验收改用独立端口。

另有一项[地图文件解析](../rules-manual/game-data-manager.md#地图文件解析)待人工复核。[MapReader.ParseSector](../../src/GameDataManager/MapReader.cs) 删除了测试包装，`map.Read` 的调用点、参数和重读条件不变。

## 运行约定

- 主驱动固定连接 `LinkEts2Nav.Game`，管理页固定监听 `127.0.0.1:28571`。UI 按实际监听端口核对请求的主机和来源。
- 测试独立使用管道、端口、单实例互斥量和数据目录。测试期间不打开浏览器，不占用玩家资源。
- 按[测试质量约定](../rules-manual/module-boundaries.md#通用约定)，观察执行过程、控制并发时机和模拟故障的额外逻辑归测试工程。协议中的 `00` 仅供管道测试使用。

## 验收如何观察

- [命令测试宿主](../../tests/Main.Tests/TestHost.cs)与正式入口共用 `RunCommand`。测试宿主提供独立资源，主驱动仍启动真实的管道接收线程和管理页。
- [游戏输入](../../tests/GameInput/ObservationGenerator/ObservationGenerator.cs)和[游戏侧编码](../../dependencies/ets2la-plugin/tests/measured_transport.cpp)只在测试工程编译带观察点的副本。观察位置失效时应报告错误。采集耗时按路线和信号灯两个数据源的调用时间合计。
- GDM 和录制与回放的测试在测试进程内观察真实对象，保留实际的读取、写入、调度和清理流程。仍在使用的 `InternalsVisibleTo` 只授予访问权限。

## 自动验收

- 正式源码中声明的 C# 分部方法不由测试工程提供实现。
- 主驱动验收和 UI 保存验收同时运行时均能完成。更换端口后仍只接受本机管理页的保存请求，重启会话只打开一次页面。
- 端口被占用时，管理页启动失败，主驱动继续执行插件帧并完成录制。解除占用后，新会话可以在同一地址打开管理页。
- 主驱动和重录驱动进入同一个插件帧事件函数。重录命令保持原有的参数、退出码和文件处置。
- 游戏侧插件保留离线、重连和增量发送的采集与编码统计。消息中途断线后，首次接收的新消息完整独立。
- 游戏输入在原有批次边界取走输入并统一公开帧副本和事件，保留解码次数与停止时序的检查。
- GDM 保留[区块读取、队列锁范围和实际调度](../tasks/driver/replay-v1.1.0.md)的检查。无新增区块的帧也要核对实际执行次数。
- 录制与回放保留并发保存、分片清理和各阶段失败时的异常与文件处置。诊断日志达到正式轮转上限时保留最近七份文件。
