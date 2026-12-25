# 文件操作失败时的警告

## 人工审批

清理 `StorageWarning` 的方向已确认。录制器如何取得诊断日志仍在讨论。

- 接口待审批。草案拟在[原四参数入口](../tasks/replay/v1.2.0.md#人工审批)末尾增加 `IModuleLoggerRegistry diagnostics`，替换旧签名。
- 新签名的调用权限待审批。拟仍仅限主驱动（含自检）调用。

```csharp
ReplayRecorder StartRolling(string cacheDirectory, long recordingBudgetBytes,
    Guid sessionId, Func<long> currentFrame, IModuleLoggerRegistry diagnostics)
```

## 职责

- 诊断日志自身的文件故障由 [FileFailures](../../src/Infrastructure/Diagnostics/DiagnosticLog.cs) 直接向标准错误输出。移除共享源码 `StorageWarning`。
- 录制与回放以 `Replay` 注册日志记录器。清理旧分片和清理导出临时目录失败时，分别记录警告。

## 自动验收

- 诊断文件故障每轮只提示一次，控制台仍正常输出。
- 两类清理失败各自每轮只警告一次。旧分片仍在下次新建分片时重试，导出仍报告原有失败原因。
- 保留录制写入失败时的异常传递、完整模式预算停写警告及黑洞模式行为。
