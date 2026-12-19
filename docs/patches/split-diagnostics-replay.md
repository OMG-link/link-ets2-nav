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

## 录制与回放（待讨论）

由 `LinkEts2Nav.Replay` 提供。仅主逻辑可调用 4、5，所有业务模块和主逻辑可调用 6，仅 UI 可调用 7。

```csharp
public sealed class ReplayRecorder
{
    // 4
    public static ReplayRecorder Start(string directory, Guid sessionId, Func<long> currentFrame);
    // 5
    public void Stop();
    // 6 见下文
    // 7
    public void SaveReplay(string directory, string? comment);
}
```

6 建议以一整个插件帧或全局关键帧为写入单位，具体接口待定。

- 主逻辑确定帧号和帧的种类。普通帧保存本帧实际消费的输入，空帧也保留。第 N 帧结束后的全局关键帧用来从第 N+1 帧开始回放。
- 各模块编解码自己的内容。录制与回放按模块和长度保存原始字节。管道消息可直接写入，省去 Base64 转换。
- 主逻辑确认各模块提交完毕后整帧生效。文件写入失败导致漏记时，通知主逻辑补录全局关键帧。滚动覆盖或中途退出后，从完整的全局关键帧恢复。

7 沿用[原有导出规则](../tasks/diagnostics/v1.0.0.md#文件与导出)中 `SaveReplay` 的目录和备注约定。按录制顺序合并各分片中的完整记录。无可用记录或保存失败时向 UI 抛出 `ReplaySaveException`。

### 滚动存储

每个分片是一个顺序追加的文件。总保存预算至少为单组最大编码字节数的 5 倍。初值沿用 [`ReplayRecorder.ReplayCapacity`](../../src/Replay/ReplayRecorder.cs) 的 100 MB，各模块确定录制内容后核算。

- 每组从一个全局关键帧开始，到下一个全局关键帧之前结束。整组保存在同一分片，插件帧逐帧写入。
- 写入全局关键帧或插件帧前检查本组累计大小。恰好占总预算的 1/5 时允许写入。超过时在写入前抛出异常，报告帧号、预计组大小和上限。由开发者核查预算和录制内容。
- 写入全局关键帧前，若当前分片已超过总预算的 1/5，则新建分片。恰好等于 1/5 时继续追加。
- 仅在新建分片时清理旧分片。按从旧到新的顺序整片删除，直到本轮会话的旧分片合计不超过总预算。

按文件实际字节数验收，建议将分片头计入首组。若已有 4 个 25 MB 的旧分片，当前分片可连续写入两组各 20 MB 的数据，总计 140 MB。下次新建分片时删掉最早的两片，旧分片剩 90 MB。

验收覆盖全局关键帧自身超限和追加插件帧后超限两种情况。超过上限 1 字节即抛出异常，保留此前的完整帧，不走漏记补帧流程。

## 会话

主逻辑每轮会话创建一个新 ID，并维护插件帧序号。初始化为第 0 帧，进入每个插件帧时加一。

`Func<long> currentFrame` 是主逻辑提供的只读函数。第 40 帧发起的异步任务在第 42 帧提交日志，日志标记为第 42 帧。回放以主逻辑确定的帧号为准，若逐帧显式传入，4 号启动接口可省去这个参数。

启动或写入遇到文件故障时，受影响的模块报告故障，导航和另一模块继续运行。`Stop()` 等待已接纳的请求结束，释放文件。

目前主逻辑已接入诊断日志。录制与回放保留原有状态记录和导出能力供模块内验证，4 至 7 暂未对外开放。
