# 测试构建增量化补丁

本补丁优先让 MSBuild 在普通构建和测试构建中复用仍然有效的宿主覆盖文件。另将开发脚本测试入口的依赖恢复交给 `dotnet test`，简化脚本调用。测试目录和选测规则由独立的[选测补丁](selective-testing.md)处理。

## 测试入口

`scripts/dev.ps1 -Action Test` 默认只调用一次 `dotnet test`，由它按需恢复依赖、编译和运行选中的测试。首次运行或依赖输入有变化时，由 NuGet 正常检查和恢复。显式指定 `-NoRestore` 时只跳过恢复。`-NoBuild` 继续用于复跑同一配置的现有产物。现有测试范围、筛选参数和构建配置继续传给这次调用。[测试入口](../../scripts/dev.ps1) · [.NET 隐式恢复说明](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-test-vstest#implicit-restore)

将单次调用作为脚本简化验收。直接调用 `dotnet test` 已使用 .NET 的恢复流程，显式跳过恢复的脚本调用也已复用恢复结果。

## 宿主覆盖文件

让 `PrepareNavLocalHost` 使用 MSBuild 的 `Inputs` 和 `Outputs`，按项目记录生成脚本、实际读取的上游源码和生成配置，以及预期的覆盖文件。输入未变、输出齐全时，直接使用现有文件，跳过 PowerShell 调用。输入变化或任一输出缺失时，调用现有脚本重新生成该项目的覆盖文件，并执行现有兼容检查。[构建目标](../../Directory.Build.targets) · [MSBuild 增量构建](https://learn.microsoft.com/en-us/visualstudio/msbuild/incremental-builds)

输入改动后，即使生成内容相同，本次成功生成也应被记录，下一轮可跳过。生成失败时保留原错误，下一次构建仍须尝试生成。生成文件和增量记录随当前工作区管理。

## 验收

- 从没有恢复结果的工作区运行一个测试筛选，确认一次 `dotnet test` 能完成恢复、构建和测试。分别检查 `-NoRestore` 和 `-NoBuild` 的行为。
- 在已有产物的工作区修改一个普通插件源码文件，直接用 `dotnet test` 重跑少量相关测试。确认插件重新编译，覆盖文件有效的上游项目跳过生成。普通 `dotnet build` 也应跳过相同的生成步骤。
- 分别修改覆盖脚本、修改某项目的上游输入，以及移除一个生成文件。确认该重新生成的项目会运行现有兼容检查，随后无改动重跑会跳过。也要验证生成内容相同和生成失败的情况。

验收以实际触发的恢复、编译和生成步骤为准。记时可作为参考。
