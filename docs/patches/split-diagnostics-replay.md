# 拆分诊断日志与录制回放

按[模块边界](../rules-manual/module-boundaries.md)，两个模块各自拥有文件和写入顺序。删除原来的 `DiagnosticRecorder` 和 UI 诊断订阅。

## 诊断日志

由 `LinkEts2Nav.Diagnostics` 提供。仅主逻辑可调用 1、2。主逻辑和各业务模块初始化时各自注册一个日志记录器，此后直接使用自己的记录器。

```csharp
public enum DiagnosticLevel { Debug, Information, Warning, Error }

public sealed class DiagnosticLog
{
    // 1
    public static DiagnosticLog Start(string directory, Guid sessionId, Func<long> currentFrame);
    // 2
    public void Stop();
    // 3a
    public ModuleLogger Register(string module);
}

public sealed class ModuleLogger
{
    // 3b
    public void Write(DiagnosticLevel level, string messageTemplate, params object?[] values);
}
```

```csharp
var log = diagnostics.Register("GDM");
log.Write(DiagnosticLevel.Warning, "Sector {SectorId} took {ElapsedMs} ms", id, elapsedMs);
```

仅诊断日志模块引用 Serilog。按天滚动，单个文件达到 10 MB 后另开文件，保留最近 7 个文件。

## 录制与回放

由 `LinkEts2Nav.Replay` 提供。仅主逻辑可调用 4、5、6a。各业务模块和主逻辑可调用 6b。仅 UI 可调用 7。

```csharp
public sealed class ReplayRecorder
{
    // 4
    public static ReplayRecorder Start(string directory, Guid sessionId, Func<long> currentFrame);
    // 5
    public void Stop();
    // 6a
    public bool SaveKeyframe(IReadOnlyList<(string Module, ReadOnlyMemory<byte> Data)> states);
    // 6b
    public bool AppendData(string module, ReadOnlySpan<byte> data);
    // 7
    public void SaveReplay(string directory, string? comment);
}
```

**6a 保存全局关键帧。** 各模块编码自己的恢复状态。主逻辑收齐各模块和自身的状态后，一次提交整个列表。整条写入成功后才可用于恢复。初始关键帧对应第 0 帧。第 N 帧结束后保存的关键帧从第 N+1 帧开始回放。

**6b 追加普通数据。** 各模块在插件帧内自行追加实际消费的输入，录制与回放按调用顺序逐条写入。主逻辑最后用同一接口追加帧末记录，携带帧开始时间。空帧和提前结束的帧也要写帧末记录。回放时只在收到同一帧号的帧末记录后执行该帧。

第 50 帧的调用示例。假设本帧只有游戏输入与会话提供外部输入，帧末保存全局关键帧。

```csharp
// GameInput
recorder.AppendData("GameInput", inputBytes);

// Main
recorder.AppendData("Main", frameEndBytes);
recorder.SaveKeyframe([("Main", mainState), ("GameInput", inputState)]);
```

[编译检查 NAV004](../../tools/ModuleAccess/ModuleCallAnalyzer.cs) 要求直接调用 6b，模块名为调用工程的后缀常量，如 `GameInput`、`GameDataManager`。主逻辑使用 `Main`，专用于帧末记录。

两接口同步写入原始字节，成功返回 `true`，文件写入失败返回 `false`。本帧任一追加失败时，录制与回放拒绝该帧的帧末记录并返回 `false`。主逻辑在下一帧开始前补录全局关键帧，录制与回放在关键帧写入成功后恢复追加。

7 沿用[原有导出规则](../tasks/diagnostics/v1.0.0.md#文件与导出)中 `SaveReplay` 的目录和备注约定。只导出本次会话，按录制顺序合并仍保留的完整记录。本次会话无可用记录或保存失败时向 UI 抛出 `ReplaySaveException`。

### 滚动存储

所有会话在同一目录下共用一份保存预算。新会话从新的分片开始，编号接续目录中的最大编号，旧分片留在原处。总保存预算至少为单组最大编码字节数的 5 倍。初值沿用 [`ReplayRecorder.ReplayCapacity`](../../src/Replay/ReplayRecorder.cs) 的 100 MB，各模块确定录制内容后核算。

- 每组从一个全局关键帧开始，到下一个全局关键帧之前结束。整组保存在同一分片。
- 写入全局关键帧或追加每条数据前检查所属组的累计大小。恰好占总预算的 1/5 时允许写入。超过时在写入前抛出异常，报告帧号、预计组大小和上限。由开发者核查预算和录制内容。
- 写入全局关键帧前，若当前分片已超过总预算的 1/5，则新建分片。恰好等于 1/5 时继续追加。
- 新分片的首个全局关键帧写入成功后，按编号从小到大整片删除，直到所有会话的旧分片合计不超过总预算。删除失败时停止清理，继续录制，下次新建分片时重试。

按文件实际字节数验收，包含记录头尾。若已有 4 个 25 MB 的旧分片，当前分片可连续写入两组各 20 MB 的数据，总计 140 MB。下次新建分片时删掉最早的两片，旧分片剩 90 MB。

验收覆盖全局关键帧自身超限和追加数据后超限两种情况。超过上限 1 字节即抛出异常，保留此前的完整帧，不走漏记补帧流程。

### 文件格式

[`ReplayRecord`](../../src/Replay/ReplayRecord.cs) 按小端序写入。分片和导出的 `replay.log` 都是二进制记录序列。每条依次包含以下内容。

- `LNR1`、总字节数（含头尾，Int32）、会话 ID（Guid）、写入序号和插件帧序号（均为 Int64）、种类（1 字节，1 全局关键帧、2 普通数据、3 帧末）、条目数（Int32）。
- 每个条目依次写模块名和内容的字节数（均为 Int32）、UTF-8 模块名、原始内容。帧末内容为帧开始时的 Unix 毫秒数（Int64）。
- 末尾重复总字节数。中途退出后用 `ReplayRecord.RecoverLength` 找到最后一个完整关键帧或帧末记录的末尾。

## 会话

主逻辑每轮会话创建一个新 ID，并维护插件帧序号。初始化为第 0 帧，进入每个插件帧时加一。

主逻辑提供 [`NavigationSession.CurrentFrame`](../../src/Main/NavigationSession.cs) 作为 `currentFrame`。诊断日志在 `Write` 入口、等待日志锁前读取并固定插件帧序号。6a 和 6b 在调用时读取帧号。同一帧的普通数据、帧末记录及随后的全局关键帧都在进入下一帧前提交，共用帧号。

启动或写入遇到文件故障时，受影响的模块报告故障，导航和另一模块继续运行。`Stop()` 等待已接纳的请求结束，释放文件。

[`SessionRecording`](../../src/Main/SessionRecording.cs) 在首帧前和每 50 帧结束后保存全局关键帧。当前主程序在关键帧中保存主逻辑的帧序号，在帧末记录中保存帧开始时间。各模块的业务数据、UI 保存按钮和回放驱动由后续任务接入。
