# 回放关键帧校验与全量恢复

**各模块只校验自己的状态，回放驱动统一决定是否重建。** 其他模块可能仍持有校正前的对象引用，因此取消[局部校正](../game-data-manager/v1.0.0.md#局部校正)。从第 N 帧末起播和中途重建共用同一套恢复流程，从第 N+1 帧继续。

本轮只保证当前版本录制的回放可用。沿用[回放记录格式](../../patches/split-diagnostics-replay.md#文件格式)和 [GameInput 普通帧输入格式](../../../src/GameInput/GameReplayData.cs)，重录驱动另行实现。

## 接口变更

由[录制与回放](../../../src/Replay/)定义以下两个 C# `interface`。需要从关键帧恢复的模块实现 `IReplayState`，接收外部输入的模块另实现 `IReplayInput`。本轮[游戏输入与会话](../../../src/GameInput/GameInputSession.cs)和 [GDM](../../../src/GameDataManager/GameDataManager.cs) 均实现两者。

```csharp
public interface IReplayState
{
    ReadOnlyMemory<byte> CaptureKeyframe();
    bool CheckReplayKeyframe(ReadOnlyMemory<byte> data);
    void RestoreReplayKeyframe(ReadOnlyMemory<byte> data);
}

public interface IReplayInput
{
    void AcceptReplayInput(ReadOnlyMemory<byte> data);
}
```

仅驱动模块可跨模块调用这四个方法。在 [ApprovedCalls.txt](../../../src/ApprovedCalls.txt) 中用接口方法替换两个实现类的对应登记。移除 GameInput 带帧号的恢复签名、GDM 的 `KeyframeCheckResult`、`CorrectReplayKeyframe` 及局部校正逻辑。启动方法、模块名和插件帧入口保持原样。

## 驱动模块

沿用 [SessionRecording.SaveKeyframe](../../../src/Main/SessionRecording.cs) 的保存时机，按模块名收齐 `CaptureKeyframe()` 结果，与驱动模块的帧号一次写入。各模块仍自行追加输入。录制、校验、恢复共用当前版本的模块清单，本轮完整关键帧包含 `Main`、`GameInput` 和 `GameDataManager`。

在 [Program.Run](../../../src/Main/Program.cs) 和 [ReplayPlayback.Run](../../../src/Main/ReplayPlayback.cs) 接入两个模块。沿用 [ReplayReader.Read](../../../src/Replay/ReplayReader.cs) 顺序读取，默认从首个完整关键帧起播，`--from-frame` 指定起播关键帧。

1. **起播。** 设定当前帧号，直接执行下述完整恢复。
2. **普通帧。** 按模块名将输入交给当前实例的 `AcceptReplayInput`。GameInput 暂存本帧输入。GDM 沿用[回放时的区块读取](../../rules-manual/game-data-manager.md#回放时的区块读取)，在返回前同步读取、解析区块并通过 `Submit` 入队。收到帧末记录后才调用一次 [NavigationSession.RunGameFrame](../../../src/Main/NavigationSession.cs)。先同步 GameInput，通过重启和游戏可用性检查后再同步 GDM。收到 `PluginRestart` 结束回放。
3. **连续回放遇到关键帧。** 保持当前帧号为 N，对所有模块逐一调用 `CheckReplayKeyframe`，只读比较。一致返回 `true`，有差异时通过 [IModuleLogger.Write](../../../src/Diagnostics/DiagnosticLog.cs) 记录一条差异警告并返回 `false`。全部检查完再决定。全部一致时保留所有实例、订阅和回调，任一不一致时全量重建一次。

**全量重建。** 保留文件读取进度、当前帧号、诊断日志和本轮 [ReplayRecorder.StartReplay()](../replay/v1.1.0.md#会话初始化) 创建的录制器。释放旧订阅，沿用 `NavigationSession.OnStop` 的逆序清理规则停止所有参与回放的业务模块。等旧回调结束并释放旧实例及其清理委托，再完整恢复。

**完整恢复。** 用 `StartReplay` 创建空白实例，按依赖顺序调用 `RestoreReplayKeyframe`，先恢复 GameInput，再恢复 GDM。恢复期间不执行第 N 帧、不重发历史事件、不触发加载回调。恢复完成后，回放驱动向新实例订阅存档加载、重新连接游戏事件，使用方按需重新登记业务回调。

**异常处理。** 解析记录、分发输入、执行插件帧、校验或恢复关键帧失败时，按[驱动模块约定](../../rules-manual/driver.md)保留原始原因，指出已知的帧号和模块名，结束回放。分发输入时以该条记录的帧号为准。关键帧缺少应有的模块状态也按错误处理。正常结束、取消和异常退出均清理当前已创建的实例。

## 各模块的状态

- **游戏输入与会话。** 沿用 [GameInputKeyframe](../../../src/GameInput/GameInputKeyframe.cs) 的当前格式和[按内容比较的规则](../game-input/v1.2.0.md#关键帧恢复与校验)。将连接、游戏状态、日志资料和日志解析进度的比较从恢复方法移到校验方法。订阅回执及事件缓冲区随旧实例释放。
- **GDM。** 在区块坐标列表前保存 [DeliverMapSource](../../../src/GameDataManager/GameDataManager.cs) 实际交付的首份[地图来源](../game-input/v1.3.0.md#官方地图来源查询)，包括主地图路径、额外区块目录和按挂载顺序排列的官方归档路径。即使区块列表为空也保存。来源按内容和顺序比较，坐标按接收顺序保存、按集合比较。捕获和校验均不查询 GameInput、不读盘。
- **GDM 恢复。** 先把保存的来源交给 [ReplaySectorReadDriver.SetMapSource](../../../src/GameDataManager/SectorReadDriver.cs)，再按原序同步读取并一次性公开区块。即使 GameInput 此时断线或已切换地图，仍用保存的来源。尚未取得来源时存 `null`，只允许空区块列表，恢复后留待正常插件帧查询。普通帧仍只记录新增坐标。

## 自动验收

1. 扩展 [GdmReplayTests](../../../tests/CrossModule/MainReplay/GdmReplayTests.cs)，在临时目录生成一份当前版本的录制，用正式驱动分别从头连续播放、从第 50 帧起播、在第 50 帧重建。逐帧对照第 51 帧起的游戏状态、事件、已加载区块和回调。第 50 帧的事件只在实际执行该帧时出现一次。
2. 分别制造仅车速不同、仅缺区块、存在多余区块、两模块同时不同。核对所有模块都完成校验，差异警告带正确帧号，两个实例均只重建一次。旧回调失效，新订阅正常。无差异时保留原实例和回执。校验期间地图读取次数增量为零。
3. 覆盖断线时已有区块、来源相异但坐标一致、已有来源但区块为空、来源尚未就绪。用两份同坐标不同内容的地图验证恢复实际读取的来源。另测缺少模块状态、关键帧损坏和恢复中途失败。
4. 移除 [GameReplayAcceptance](../../../tests/GameInput/GameReplayAcceptance.cs) 和 [OfficialMapReplay](../../../tests/GameInput/GameMapReplayAcceptance.cs) 中构造、比对 `LegacyKeyframe` 的兼容用例。用当前格式验证日志解析进度的差异能被检出，重建后官方地图来源与录制时一致。
5. 沿用 GameReplayAcceptance 和 [GameLoopAcceptance](../../../tests/CrossModule/MainGameInput/GameLoopAcceptance.cs) 验证帧末才生效、重启结束回放、取消及回放期间零录制写入。用 [ModuleCallTests](../../../tests/ModuleAccess.Tests/ModuleCallTests.cs) 验证四个方法的调用及方法引用权限，保留 `NAV004` 检查。

### 回归检查

- **读取时机。** 在 [SectorSessionTests](../../../tests/GameDataManager.Tests/SectorSessionTests.cs) 中核对 `AcceptReplayInput` 返回时区块已读完并入队，加载状态尚未公开。随后的 `SynchronizeFrame` 公开结果并执行回调，地图读取次数增量为零。
- **锁范围。** 按[区块接收与回调](../../rules-manual/game-data-manager.md#区块接收与回调)核对查询和交付地图来源、普通回放读取、关键帧恢复读取时均未持有待接收队列的锁。
- **实际调度。** 直接记录执行帧号和次数，禁止按执行条件推算。
  - GameLoopAcceptance 核对正常帧执行一次 GDM 插件帧事件，重启帧和游戏不可用帧均为零次。
  - GdmReplayTests 核对第 50 帧正常加载区块时，事先登记的回调执行一次。恢复该帧关键帧本身不触发回调。恢复后为已加载区块新登记的回调当场执行，单独计数。
- **异常定位。** 损坏第 50 帧首次加载的区块文件，分别从头播放和从第 50 帧起播。两次均须报告第 50 帧和 `GameDataManager`，保留原始读取异常。另测 [ReplayReader.Read](../../../src/Replay/ReplayReader.cs) 解析关键帧条目长度失败时，仍报告可识别的帧号和模块名。

用 [scripts/dev.ps1](../../../scripts/dev.ps1) 在 Debug 和 Release 下执行 `Test`、`TestGameCommunication` 和 `Run -SelfTest`，无需启动游戏。
