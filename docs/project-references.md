# 工程引用图

图按[模块边界](rules-manual/module-boundaries.md)绘制。实线 `A → B` 表示 A 直接使用 B 定义的类型，虚线表示跨进程消息的发送方向。两个规划模块共用一组箭头。

```mermaid
flowchart TB
    subgraph Nav["导航程序 · LinkEts2Nav.exe"]
        subgraph Plan["两个规划模块"]
            Actions["导航动作规划"]
            Warnings["交通规则与预警"]
        end
        Playback["语音播放"] -->|获取音频| Synthesis["语音合成（待拆分）"]

        Plan -->|查询、登记回调| Map["GDM"]
        Plan -->|路线节点、变化回调| Route["导航路线与定位"]
        Plan -->|提交播放计划| Trigger["语音触发"]
        Plan -->|申请系列ID| Playback
        Plan -->|模板、实例| Synthesis

        Trigger -->|行进状态、变化回调| Route
        Trigger -->|玩家状态| Input["游戏输入与会话"]
        Trigger -->|预备语音| Synthesis
        Trigger -->|播放、取消| Playback
        Route -->|查询、请求加载| Map
        Route ---->|位置、SDK 路线快照| Input

        Main["主逻辑"] -->|初始化、帧同步、存档加载、重新连接游戏| Input
        Main -->|启动、停止录制| Log["诊断与录制"]
        UI["UI"] -->|订阅诊断、保存回放| Log
        UI -->|管理语音包| Synthesis
    end
    Game["游戏侧插件<br/>LinkEts2Nav.Game.dll"] -.->|消息型命名管道| Input
    style Nav fill:transparent,stroke:#94a3b8
    style Plan fill:transparent,stroke:#94a3b8,stroke-dasharray:4 3
```

图中省略两组重复连线。主逻辑直接引用其余模块，负责启动和停止各模块。导航程序中除「诊断与录制」外的模块都直接引用它，可按[已批准的调用范围](tasks/diagnostics/v1.0.0.md#已批准的对外接口)提交诊断和状态记录。

按[当前工程清单](../tests/ModuleAccess.Tests/ModuleGraph.cs)，语音合成和语音播放仍共用 [SpeechPlayback](../src/SpeechPlayback/SpeechPlayback.cs) 工程。

- **游戏侧通信。** 游戏侧插件的 [C++ 发送端](../dependencies/ets2la-plugin/src/game_pipe_sender.cpp)创建管道。游戏输入与会话的 [C# 接收端](../src/GameInput/GamePipeReceiver.cs)主动连接，按发送顺序接收消息。
- **会话重启。** 仅主逻辑可调用 [`GameInputSession.Start`](../src/GameInput/GameInputSession.cs)，通过 `SubscribeSaveLoads()` 和 `SubscribeReconnects()` 分别订阅存档加载、重新连接游戏事件。[每个插件帧](../src/Main/NavigationSession.cs)先调用 `SynchronizeFrame()`，再读取两份回执。即使尚在等待重连首包，收到任一事件也要重启会话。
- **诊断与录制。** 仅主逻辑可启动和停止录制。仅 UI 可订阅最新诊断、响应用户请求保存回放。
- **地图读取。** GDM 使用 TruckLib 读取地图文件。
- **跨帧比较。** 需要比较前后两个插件帧的模块自行保存所需状态。交通规则与预警比较导航路线行进状态，按实际驶过的道路维护国家和限速类别。
- **语音计划。** 语音触发定义四元组和两种条件，语音合成定义模板和实例。两个规划模块向语音播放申请系列ID，同系列共用一个ID。提交计划时传入序列标识符和四元组。

## 验收场景

- **游戏侧通信。** [v1.0.0 联调](tasks/game-communication/v1.0.0.md#自动验收)用两个独立测试进程运行正式收发代码，仅传测试数据。消息读到一半断线，重连后收到的首条消息只包含新连接的数据。
- **恢复规划。** 同一插件帧内，GDM 加载回调先恢复规划，随后规划模块再次检查进度。同一条计划只提交一次。
- **切换路线。** 三个模块的路线变化回调按任意顺序执行完，再进行新路线规划。四个序列只保留新计划，指针从头开始。旧路线的加载回调此后失效。
- **语音预备。** 语音触发收到计划时，先追加到指定序列，再将语音实例和权重送交语音合成。四个序列都走这条路径。
- **访问权限。** 两个规划模块可以查询地图、登记加载回调、使用语音模板、申请系列ID。未经额外审批，直接请求加载区块、预备语音、获取音频、播放或取消语音均应编译失败。
