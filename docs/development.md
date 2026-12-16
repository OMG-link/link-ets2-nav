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

## 插件工程

十个模块各自编译。[主逻辑](../Plugins/LinkEts2Nav/Main/LinkEts2Nav.csproj)生成 `LinkEts2Nav.dll`。新增入口类暂为 `internal`，按实际需求审批对外接口。

工程只引用[引用图](project-references.md)中直接使用的模块。例如规划模块引用了导航路线与定位，仍然无法通过它引用游戏输入与会话。

运行 `dotnet test tests/ModuleAccess.Tests` 验证工程边界。测试核对工程清单、直接引用和编译器实际收到的引用，再逐对验证模块内部入口的访问权限。调整引用关系时一并更新引用图和[测试清单](../tests/ModuleAccess.Tests/ModuleGraph.cs)。

### 调用方限制范例

[语音触发](../Plugins/LinkEts2Nav/SpeechTrigger/SpeechTrigger.cs)可以调用 `SpeechPlayback.Prepare`。两个规划模块可以用模板创建语音实例，直接请求预备会报编译错误 `NAV001`。语音功能尚未实现。

`Plugins/LinkEts2Nav/` 下的工程自动加载[编译检查](../tools/ModuleAccess/ModuleCallAnalyzer.cs)。`NAV001` 会列出调用工程、目标工程、方法签名和返回类型。经人工审批后，将对应条目写入[调用清单](../Plugins/LinkEts2Nav/ApprovedCalls.txt)。

`NAV001` 检查 `LinkEts2Nav` 和 `LinkEts2Nav.*` 各程序集间的静态可解析方法调用、方法引用和构造函数调用。

### 为什么禁止对外公开无参构造函数（NAV002）

语音触发没有创建语音模板的权限。如果 `SpeechTemplate` 有公开无参构造函数，语音触发就能用下面的写法绕过审批。

```csharp
static T Create<T>() where T : new() => new T();
var template = Create<SpeechTemplate>();
```

`new T()` 里的 `T` 是类型参数，`NAV001` 看不到具体调用了哪个构造函数。因此 `NAV002` 在类声明处检查，禁止对外可见的类提供公开无参构造函数，包括编译器自动生成的构造函数。

- 仅在模块内部使用的类可声明为 `internal`。
- 其他模块需要无参创建对象时，将构造函数设为 `private` 或 `internal`，提供经审批的工厂方法，如两个规划模块使用的 [`SpeechTemplate.Create()`](../Plugins/LinkEts2Nav/SpeechPlayback/SpeechPlayback.cs)。
- 带参构造函数仍可按调用方审批。

## 开发宿主

`Directory.Build.targets` 和 `dev-host/` 负责本地适配。覆盖源码生成在 `artifacts/host-overrides/`，子模块保留上游源码。

宿主只识别 `Plugins/LinkEts2Nav.dll`，关闭远程插件安装和车辆控制。宿主测试覆盖插件发现、页面渲染、控制限制和地图读取。

## 回放与验收

已有样本保存在 `tests/LinkEts2Nav.UnitTests/Fixtures/` 和 `tools/LinkEts2Nav.Probe/fixtures/`。旧版回放工具及配套测试在 `pre-rewrite` 标签对应的工作树中运行，使用方法见该版本的开发指南。
