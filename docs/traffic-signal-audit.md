# 地图信号灯离线验收

从仓库根目录运行。PowerShell 脚本使用本机的游戏档案，并在报告中写入游戏版本、档案顺序及逐实例结果。传入 `-GameLog` 可复现当次游戏挂载的官方档案。已关闭游戏的日志使用最后一条 `quit` 之前的挂载状态。省略 `-GameLog` 时扫描安装目录里的全部官方档案。

```powershell
$gameLog = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Euro Truck Simulator 2\game.log.txt'
.\scripts\audit-traffic-signals.ps1 -GamePath '<ETS2 安装目录>' -GameLog $gameLog -Output .tmp\traffic-signal-audit.json
dotnet test tests/LinkEts2Nav.UnitTests/LinkEts2Nav.UnitTests.csproj
```

扫描先从地图实例和原始 PPD 制作清单，再按灯位索引和曲线索引逐条比对生产解析结果。报告中的 `Native` 保留原始灯组、配置、模型和变体。`Resolved` 记录国家及其地图节点、配置来源、实际类型槽、同步目标、灯位状态和控制曲线。曲线的 `NativeLocators` 列出原始灯组的所有灯位，`ControllerLocators` 列出生效的控制器。对于无有效控制的曲线，原始灯组可以没有灯位，也可以只匹配其他变体或被移除的灯位。读取扇区、PPD 或解析实例失败都会使脚本退出码为 1，并在报告中留下失败记录和已知的原生引用。

## ETS2 1.62.3.3 实测

可执行文件版本为 `1.62.3.3 (7173c707daa083ad5e30a8dda5d5c1a4791a36ca)`。本次从游戏日志还原 116 个官方档案的挂载顺序。基础地图和地图 DLC 共扫描 1,148 个扇区，检查 74,580 个预制件实例、3,165 份 PPD 和 83 个移除区域。168,628 个原生灯位及 97,672 条有向曲线引用全部对账。未读实例、未解析实例、契约异常和清单异常均为零。全部 2,313 项单元测试通过。

| 实例 UID | 验收点 | 报告结果 |
| --- | --- | --- |
| `4A12BCD03BC6C630` | 克罗地亚 `cr_2x1_v2` 只有其他国家的定义 | 灯位 0、1、2 使用各自的 PPD 配置 `cr_1x1`，经通用 `tr_sem_prof.cr_1x1` 得到次路、主路、主路信号灯，控制曲线 12、11、16。同一 PPD 中组 20、17、19 的灯位使用类型数组末项 4，均为纯模型。 |
| `3D2DC20C365C0000` | 俄罗斯 `cr_1x1_mod1` 在挂载资源中缺失 | 灯位的 PPD 配置均为 `cr_1x1`，命中 `tr_sem_prof.cr_1x1.russia`，类型继承自 `tr_sem_prof.cr_1x1.latvia`。曲线 9、14 为主路信号灯，曲线 19、24 为次路信号灯。 |
| `2F10B46494830001` | 西班牙实例覆盖优先 | 灯位 0 的 PPD 配置是 `cr_2x2`，实例覆盖命中 `tr_sem_prof.cr_2x2_v1.spain`，槽 1 为主路信号灯，控制曲线 2、16。 |
| `329C219864D60001` | 铁路道口的 `id_map` | `tr_sem_prof.crossing` 的组 1 在灯位 1、2 解析为纯模型，并同步组 0 的距离触发栏杆。曲线 0、6 保留原生组 1，实际控制器为灯位 0。 |
| `5AB6C8061E270001` | 仅时序配置与混合灯组 | 灯位 13 的 `2ph` 使用交通信号灯模型，与灯位 0、1 的栏杆同属原生组 0。曲线 27、65 同时关联两种控制。 |
| `49CDB580A54F002B` | 显式选择灯位变体 | 实例选择值 `824F6BC59F4F9C71` 选中灯位 4–7。曲线 20、35 绑定灯位 4 的显式次路信号灯。 |
| `251478AC6D060001` | 地图声明移除 | 区域 `420ECAF06F8E0001` 移除灯位 0，原生组 1 的曲线 10、24 均无有效控制。 |
| `002935DE4D00A8D0` | 独立灯位 | 港口 PPD 的九个灯位使用原生组 `0xFFFFFFFF`。它们保留显式次路信号灯类型，实例没有曲线控制引用。 |

可用以下命令核对两种缺失和对应的逐灯位结果。

```powershell
$report = Get-Content .tmp\traffic-signal-audit.json -Raw | ConvertFrom-Json
$report.ProfileCatalog | Where-Object Unit -Match '^tr_sem_prof\.(cr_2x1_v2|cr_1x1_mod1)(\.|$)'
$report.Findings | Where-Object PrefabUid -In '4A12BCD03BC6C630','3D2DC20C365C0000' | ConvertTo-Json -Depth 14
```

## 格式依据

- SCS 说明了灯位和导航曲线的 ID 关联、国家后缀、继承和配置数组末项。生产解析按本国、通用的顺序查询实例覆盖，再以同样顺序查询该灯位的原生配置。显式继承使用定义中提供的完整单元名。现有配置的断链、非法槽位和未知类型视为契约异常，错误会附上实例、资源、灯位、国家、灯组及曲线引用。[SCS 灯位说明](https://modding.scssoft.com/wiki/Documentation/Tools/SCS_Blender_Tools/Locators/Prefab_Locators#Traffic_Semaphore) · [SCS 配置说明](https://modding.scssoft.com/wiki/Games/ETS2/Modding_guides/1.9#Changes_in_semaphores)
- PPD v25 中，`0x3C` 指向灯位表，每条记录占 84 字节。`0x40` 为灯位模型 token，`0x48` 为变体选择 token。Windows x64 游戏可执行文件在 `0x14046D1E0–0x14046D215` 读取灯位表并比较去除最高位后的变体 token。实例设有 `CustomSemaphores` 时，地图的 `RemoveSemaphores` 区域可以移除选中灯位。
- 同版本可执行文件的 `0x1407093E0` 按组号读取类型数组，越界取末项。 `0x1407096E0` 使用 `id_offset` 后的原槽读取 `id_map`，该槽越界时在继承定义中继续查找，最终保留原组号。验收可用 `llvm-objdump -d -M intel --start-address=0x1407093e0 --stop-address=0x140709792 <eurotrucks2.exe>` 复核。该可执行文件的 SHA-256 为 `055EC5343D53BD427DE54B06ECA74937F0D348DBB0C5D71862EDDDCF45E2DB66`。
- 收费站 `5AB6C8061E270001` 使用 `/prefab2/tollgate/tollgate_storebaeltsbroen_poc.ppd`。灯位 13 的原生模型 token 为 `col_l_toll`，在 `/def/world/semaphore_model.mod_polar_circle.sii` 解析为 `tr_sem_mdl.col_l_toll`，模型资源为 `/model/traffic_light/semaphore_tollgate_01_left_poc.pmd`。相同灯位的 `tr_sem_prof.2ph` 来自 `/def/world/semaphore_profile.sii`，提供 `interval` 和 `cycle` 两个时序属性。类型由该模型证据确定。报告记录 `TimingModel`，便于直接核对同一灯位的 PPD token、SII 单元和模型资源。
