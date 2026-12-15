# 开发指南

[插件重构路线图](roadmap.md) · [模块边界](rules-manual/module-boundaries.md)

## 开发环境

Windows x64、Git、.NET 10 SDK、Bun。推荐使用 VS Code 和 C# Dev Kit。

在仓库根目录执行以下命令。

```powershell
git submodule update --init --recursive
.\scripts\dev.ps1 -Action Check
.\scripts\dev.ps1 -Action Restore
.\scripts\dev.ps1 -Action Build
.\scripts\dev.ps1 -Action Test
```

使用 `.\scripts\dev.ps1 -Action Run` 启动开发宿主，或在 VS Code 中按 F5 调试。当前分支只运行宿主，导航插件待接入。

## 调用方限制范例

[语音触发](../Plugins/LinkEts2Nav/SpeechTrigger/SpeechTrigger.cs)可以调用 `SpeechPlayback.Prepare`。两个规划模块可以用模板创建语音实例，直接请求预备会报编译错误 `NAV001`。语音功能尚未实现。

`Plugins/LinkEts2Nav/` 下的工程自动加载[编译检查](../tools/ModuleAccess/ModuleCallAnalyzer.cs)。错误信息会列出调用工程、目标工程、方法签名和返回类型。经人工审批后，将对应条目写入[调用清单](../Plugins/LinkEts2Nav/ApprovedCalls.txt)。

检查范围为 `LinkEts2Nav.*` 程序集间的静态可解析方法调用、方法引用和构造函数调用。运行 `dotnet test tests/ModuleAccess.Tests` 验证范例。

## 开发宿主

`Directory.Build.targets` 和 `dev-host/` 负责本地适配。覆盖源码生成在 `artifacts/host-overrides/`，子模块保留上游源码。

宿主只识别 `Plugins/LinkEts2Nav.dll`，关闭远程插件安装和车辆控制。宿主测试覆盖插件发现、页面渲染、控制限制和地图读取。

## 回放与验收

已有样本保存在 `tests/LinkEts2Nav.UnitTests/Fixtures/` 和 `tools/LinkEts2Nav.Probe/fixtures/`。旧版回放工具及配套测试在 `pre-rewrite` 标签对应的工作树中运行，使用方法见该版本的开发指南。
