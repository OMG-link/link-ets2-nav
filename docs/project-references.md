# 工程引用图

图按[模块边界](rules-manual/module-boundaries.md)绘制。实线 `A → B` 表示 A 直接使用 B 定义的类型，虚线表示跨进程消息的发送方向。两个规划模块共用一组箭头。

```mermaid
flowchart TB
    subgraph Nav["导航程序 · LinkEts2Nav.exe"]
        subgraph Plan["两个规划模块"]
            Actions["导航动作规划"]
            Warnings["交通规则与预警"]
        end
        Playback["语音播放"] -->|获取音频| Synthesis["语音合成（待实现）"]

        Plan -->|查询、登记回调| Map["GDM"]
        Plan -->|路线节点、变化回调| Route["导航路线与定位"]
        Plan -->|提交播放计划| Trigger["语音触发"]
        Plan -->|申请系列ID| Playback
        Plan -->|模板、实例| Synthesis

        Trigger -->|行进状态、变化回调| Route
        Trigger -->|玩家状态| Input["游戏输入与会话"]
        Trigger -->|预备语音| Synthesis
        Trigger -->|播放、取消| Playback
        Map -->|官方地图来源| Input
        Route -->|查询、请求加载| Map
        Route ---->|位置、SDK 路线快照| Input

        Main["程序入口 · Main"] -->|主驱动、回放、重录、自检| Driver["驱动模块 · Driver"]
        Driver -->|初始化、帧同步、存档加载、重新连接游戏| Input
        Driver -->|实现 IModuleContext、启停日志| Infra["基础设施<br/>IModuleContext、诊断日志"]
        Driver -->|启停、帧末、全局关键帧| Replay["录制与回放"]
        Replay -->|清理失败、完整录制超预算警告| Infra
        UI["UI"] -->|保存回放| Replay
        UI -->|查询游戏可用性| Input
    end
    Game["游戏侧插件<br/>LinkEts2Nav.Game.dll"] -.->|消息型命名管道| Input
    style Nav fill:transparent,stroke:#94a3b8
    style Plan fill:transparent,stroke:#94a3b8,stroke-dasharray:4 3
```

[程序入口](../src/Main/Program.cs)只引用[驱动模块](../src/Driver/NavigationDriver.cs)。图中省略重复连线，驱动模块直接引用基础设施、录制与回放和各业务模块，各业务模块均引用基础设施和录制与回放。

驱动模块向游戏输入与会话、GDM 和 UI 提供 [`IModuleContext`](patches/module-context.md)，用于获取停止信号、上报异常、登记清理动作和注册日志。录制和导出能力按需单独传入。

功能模块通过提供方定义的 C# `interface` 相互调用。图中的语音调用关系为后续设计目标。[语音播放](../src/SpeechPlayback/SpeechPlayback.cs)和[语音触发](../src/SpeechTrigger/SpeechTrigger.cs)当前只保留空类。

- **游戏侧通信。** 游戏侧插件的 [C++ 发送端](../dependencies/ets2la-plugin/src/game_pipe_sender.cpp)创建管道。游戏输入与会话的 [C# 接收端](../src/GameInput/GamePipeReceiver.cs)主动连接，按发送顺序接收消息。
- **会话重启。** 主驱动调用 [`GameInputSession.Start`](../src/GameInput/GameInputSession.cs)，通过 `SubscribeSaveLoads()` 和 `SubscribeReconnects()` 分别订阅存档加载、重新连接游戏事件。[每个插件帧](../src/Driver/NavigationSession.cs)先调用 `SynchronizeFrame()`，再读取两份回执。即使尚在等待重连首包，收到任一事件也要重启会话。
- **诊断日志。** 仅驱动模块可启停日志。各模块写入时自动附上会话 ID 和插件帧序号。
- **录制与回放。** 各模块自行调用 `AppendData`。驱动模块追加帧末记录，收齐各模块状态后一次调用 `SaveKeyframe`。仅 UI 可调用 `SaveReplay`。
- **地图读取。** GDM 使用 TruckLib 读取地图文件。
- **跨帧比较。** 需要比较前后两个插件帧的模块自行保存所需状态。交通规则与预警比较导航路线行进状态，按实际驶过的道路维护国家和限速类别。
- **语音计划。** 语音触发定义四元组和两种条件，语音合成定义模板和实例。两个规划模块向语音播放申请系列ID，同系列共用一个ID。提交计划时传入序列标识符和四元组。

## 验收场景

- **游戏侧通信。** [v1.0.0 联调](tasks/game-communication/v1.0.0.md#自动验收)用两个独立测试进程运行正式收发代码，仅传测试数据。消息读到一半断线，重连后收到的首条消息只包含新连接的数据。
- **恢复规划。** 同一插件帧内，GDM 加载回调先恢复规划，随后规划模块再次检查进度。同一条计划只提交一次。
- **切换路线。** 三个模块的路线变化回调按任意顺序执行完，再进行新路线规划。四个序列只保留新计划，指针从头开始。旧路线的加载回调此后失效。
- **语音预备。** 语音触发收到计划时，先追加到指定序列，再将语音实例和权重送交语音合成。四个序列都走这条路径。
- **访问权限。** 导航动作规划可追加自己的回放输入，冒用其他模块名或直接导出回放均应编译失败。
- **后续规划模块的访问权限。** 两个规划模块可以查询地图、登记加载回调、使用语音模板、申请系列ID。未经额外审批，直接请求加载区块、预备语音、获取音频、播放或取消语音均应编译失败。
