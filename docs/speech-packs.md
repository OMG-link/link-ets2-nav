# 自制预生成语音包

预生成语音包不绑定语音服务商。可以使用本地模型、云端 API 或录音，只要为清单中的文本提供对应音频，再导入即可。插件运行时读取本地文件，不调用云端 API。

仓库保存文本和工具，不保存生成的 WAV、模型或 API 密钥。默认中文清单位于 `tools/LinkEts2Nav.Speech/Texts/zh-CN.txt`，它同时是工具嵌入的默认清单；修改后需要重新构建工具。

## 语音预合成 V2

进入游戏并等待地图和位置就绪后，在「生成语音包」中检查保存目录，再选择生成。设置页用种子 432917 从当前挂载的整张地图采样。命令行使用同一采样规则，可指定种子并仅输出路线和预算报告。

```powershell
dotnet run --project tools/LinkEts2Nav.Probe -- --game-path GAME_DIR --seed 432917 --speech-v2-budget 10000 --output artifacts/speech/v2/routes.json
```

追加 `--speech-v2-pack default` 或指定保存目录即可制包。`--speech-v2-config`、`--speech-v2-host`、`--speech-v2-keys`、`--speech-v2-confirm`、`--speech-v2-existing` 和 `--speech-v2-overwrite-unknown` 的用法与下文对应的参数相同。需要生成新的裁切片段时，选择提供可验证字级时间戳的 Qwen。Kokoro 或返回 WAV 的自定义 API 可生成整句和独立片段，也可复用目标包中已校验的裁切片段。

设置页与命令行按同一模板目录准备录音。单段固定模板保存整句。其余模板中的不可变片段使用所在模板的示例原句录制并裁切。用于裁切的完整原句在本次任务内使用。语音包保存校验后的切片及其在 `context-provenance.json` 中的记录。设置的预算按实际送去合成的汉字、单词和完整阿拉伯数字计量。回放从空包开始，依次新增 100、200、400、800 条路线。采样递归统计整句、各层子句和可查询片段。同一个录音键出现多次时按出现次数累计。分配预算时先安排固定全文和固定切片，再按累计热度安排动态候选，并复用已有有效录音。下一项超预算时结束分配。

播放先查当前模板的完整录音，再按顺序递归查找各个子模板的录音。缺少固定段时，将该模板的完整文案交给本地合成。词语缺录音时按整词合成，句内逗号提供停顿。导航在创建含名的货场和入城提示前查询名称录音和本地模型发音能力，按结果选择含名或通用模板。通用模板保留距离和其他数值。

旧清单中的 `ExactOnly` 会作为未知字段忽略，通过校验的录音按现有索引播放和复用。已知字段仍按其定义校验类型。例如数字形式的 `Model` 会使清单无效，数字形式的 `VoiceProfile` 会进入条目错误处理。拼接专用切片按模板槽位查询。

以下章节也保留旧语音包和 V1 命令的用法。

## 语音资源预生成 V1.2

正式导航按全文预录、完整预录拼接、登记的预录降级句、本地动态合成、提示音依次选择。降级只用于带地点名称的少量无数值提示，例如缺少入城名称片段时可播放“即将进入城区，请注意减速慢行”。带距离、限速或时长的提示继续保留原文和数值。

### 采样、预算与生成

在仓库根目录运行以下命令。命令从本次挂载的整张地图采样并列出清单。

```powershell
dotnet run --project tools/LinkEts2Nav.Probe -- --game-path GAME_DIR --seed 432917 --speech-v1-budget 10000 --output artifacts/speech/v1/routes.json
```

同一次采样依次增加 100、200、400、800 条路线。每次回放沿已抽到的路线连续行驶，行程估算使用该路线和模拟车速。改线与行程开始共用的距离和时长片段由行程开始提示采样。只有完成播放的提示才纳入采样。热度使用实际选中提示的原始结构，保留地名、数值和原文。当播放的是降级句，回执另记实际播出文字和音频来源。已登记的固定全文跳过热度统计。可拼接文案的每个动态片段和完整句各计一次。报告记录种子、每批新增和累计路线数、动态清单最低热度、生成顺序及输入成本。

随机路线与 `--check-routes` 共用全图采样。起终点各自按 90% 货场节点和 10% 普通节点抽取，类别内按原生节点 UID 等概率抽取。同点和不可达的组合会重新抽取。路线按合法有向车道连接的物理长度取最短，报告记录挂载范围、随机种子、抽取计数、拒绝原因和实际路线里程。

预算先覆盖固定全文，再覆盖固定拼接片段，最后按累计热度覆盖动态片段和全文。预算在首个无法生成的项目处截断。动态清单最低热度达到 3 时停止采样。榜首也无法生成时，保留前两阶段的清单。切分前登记原句、真实填词、目标片段和字符范围。本次任务对同一原句的多个缺失片段只合成一次，完整原句音频只在内存中临时使用。预算规划和制包均逐条验证成品片段的来源、切点、WAV 格式及校验和。可用成品直接复用，后续任务仍缺片段时重新合成该原句并计费。选定目录内已校验的普通整句可直接播放和复用。生成后仍无法验证切点时，报告会标明片段和字符范围，当前已应用的包继续使用。

`--speech-v1-budget` 只填写本次最多生成的字／单词数。每个汉字、其他语言的每个单词和每个完整阿拉伯数字各计 1。空格和标点本身不计数。其他语言按连续字母识别单词，保留组合重音和词内撇号。像 `500`、`1.5` 这样的数字各计 1。“五百米后，左转”和“进入 New York 城区”均计 6。

采样停止、生成清单和发送前检查采用同一计数规则，按实际送去合成的完整文案计量。选定目录内校验通过的音频不占用预算。发送合成请求时扣减用量，下一项放不下时停止并放弃余量。报告以字／单词列出上限 `Budget`、计划用量 `PlannedUnits`、已发起请求的用量 `IssuedUnits`，以及逐条请求的完整文案和用量。

追加 `--speech-v1-pack default` 可用 Qwen 生成，也可以传入指定目录。两种入口默认保存到宿主目录下的 `SpeechPacks/LinkEts2Nav/<预生成配置哈希>`。命令行以当前目录为宿主，也可用 `--speech-v1-host HOST_DIR` 指定。相对包目录从宿主目录解析。命令行先显示最终路径并等待确认。脚本用 `--speech-v1-confirm yes` 确认保存路径，目标已有语音包时还需 `--speech-v1-existing reuse` 或 `--speech-v1-existing replace`。复用时遇到无法识别的数据，还需 `--speech-v1-overwrite-unknown yes`。非交互运行缺少所需确认时，合成请求发出前退出。

命令行默认使用 Qwen，可用 `--speech-v1-keys FILE` 指定现有密钥文件。也可用 `--speech-v1-config FILE` 读取 JSON，例如 `{"source":"local"}` 使用宿主的 Kokoro 设置，或指定 `source: "api"` 和 `endpoint`、`model`、`voice`、`requestTemplate`、`authHeader`、`authPrefix`、`apiKey` 等自定义 API 字段。配置哈希和语音包不含 API 密钥。采样结果和计划报告保存在目标语音包之外，分别为 `routes.json` 和 `routes.speech-v1.json`。包内的 `context-provenance.json` 记录成品片段的原句、目标范围、切点、模型、音色和校验和。

### 回放与试听

```powershell
dotnet run --project tools/LinkEts2Nav.Speech -- --replay-speech-v1 --routes artifacts/speech/v1/routes.json --output artifacts/speech/v1/replay.json --pack-dir artifacts/speech/v1/pack --cache-dir artifacts/speech/v1/replay-cache --model-dir MODEL_DIR
```

回放逐条用路线报告里的原始文案和结构化参数准备音频，沿用正式导航的音频校验，无须通过声卡播放。每条记录包含原始播报 `original`、是否可播 `playable`、结果类别 `category` 和失败原因 `failureReason`。同一文案出现多次时，每条记录各计一次。报告汇总四类数量及占比。

- 预合成 `recording`。命中原始播报的整句录音。
- 拼接 `assembly`。命中已有拼接成品，或由片段拼出完整播报，含 TTS 片段的拼接也归入此类。
- TTS `tts`。本地 TTS 生成完整播报，已有整句合成缓存也归入此类。
- 失败 `failure`。原始播报的音频无法准备或未通过校验。货场名播报使用和正式导航相同的可用性判断，名称不可用时记为失败。通用文案、替代播报和提示音均不参与回放。

用另一采样种子生成回放输入，在 `--output` 参数之后追加 `--listening-dir DIR`，可导出未作为原句录制过、完全由录音片段拼出的 WAV。试听时，逐条对照原句清单，选择录制中未用过的名称、数值和组合，确认读音完整且接缝自然。片段应取自完整真实句子，并区分句中和句末等语法位置。调整原句和切点后须重新试听。

## 设置页的常用语音生成 V1.3.2

1. 完整版在导航页点击“打开导航设置”，设置页会在系统默认浏览器中打开。若浏览器未能打开，可复制导航页给出的链接到浏览器地址栏。轻量版启动时会自动打开同一个设置页。
2. 在“生成语音包”选择来源。Kokoro 使用本机模型、音色和线程设置。自定义语音 API 需要填写地址、模型、音色和服务要求的密钥。使用 Qwen 切分时，填写 Qwen API 密钥，模型和音色沿用 V1 命令行的配置。
3. 填写字／单词上限和保存目录，点击“检查保存目录”。目录留空时使用当前合成配置的默认目录。核对显示的最终路径。已有语音包时选择“复用已有音频”或“重新生成并替换”，然后点击“生成并应用”。
4. 复用仅从目标目录读取经过校验的整句和成品片段。当前应用的包也只有选作目标时才参与复用。发现损坏或无法识别的语音包数据时，确认覆盖后保留可识别的部分。取消确认会保留原目录。重新生成会按本次候选和预算录制。
5. 进度及完成结果会显示用量，例如“已用 6 / 10000 字／单词”，并列出计划用量及整句和拼接条数。生成工具在临时目录验证整个包，通过后保存，并保留目标中的其他文件。设置页在保存成功后应用新包。生成失败或提交前取消时，原包和当前播放仍可用。

设置页和命令行使用同一口径。每个汉字、每个其他语言的单词和每个完整阿拉伯数字各计 1，空格和标点本身不计。“五百米后，左转”和“进入 New York 城区”都计 6。按每次实际送去合成的完整文案计量。同一专用原句一次合成切出多个片段时，只计一次原句。校验通过的已有录音直接复用，用量为 0。

设置页按实际播报次数和准备耗时排列提示。选定的文案交给与 V1 命令行相同的制包流程，播报记录里的地名、距离和其他结构化信息用于登记原句和片段。Qwen 提供可核验的字级时间戳。Kokoro 和返回 WAV 的自定义 API 可复用已校验且匹配来源的片段，其余提示生成整句。发起合成请求时扣减预算，下一项放不下时结束本次生成并放弃余量。实际收费以语音服务商账单为准，密钥仅供本次生成使用。

API 接收 HTTP POST 的 JSON，并直接返回 24 kHz 单声道 PCM16 WAV。服务使用不同请求格式时，可展开“高级请求设置”编辑请求 JSON、认证请求头和密钥前缀。把 JSON 字段值写成 `{{text}}`、`{{model}}` 或 `{{voice}}`，生成时分别替换成播报句子、模型和音色。默认请求使用 `input`、`model`、`voice` 和 `response_format` 字段。

## 导航语音播放顺序

导航默认优先播放整句录音，其次用片段拼出完整指令。缺少可用录音时，使用本地语音模型合成。语音包可在 `Navigation` 子目录保存转向、车道、距离和预警的常用短语，清单与固定包使用相同格式。该目录可复用同模型、同音色及同来源的 `Journey` 数词录音。

语音包清单中的 `Composed: true` 表示该 WAV 是拼接成品。按完整文案命中时，正式播放统计和离线回放均记为拼接。普通整句录音记为全文。

完整预录拼接可以保留原语言地点名称。仅登记的无数值提示可使用通用录音，带数值的提示按完整文案继续准备。设置页的常用语音生成仍可使用本机模型或自定义 API。

宿主手动启用 `preparedSpeechOnly` 时，缺少可用录音的提示会播放提示音。

## 出发与重新规划提示

导航优先播放与当前行程文字完全匹配的整句录音。距离或分钟数换成新组合时，播放器读取所选语音包的 `Journey/manifest.json`，将同一音色的录音拼成一份完整 WAV。例如“准备出发，全程一点二公里，大约需要两分钟。”可使用“准备出发，”“全程一点二公里，”“大约需要两分钟。”三条录音。常见分句可以整段录制，其他距离和时长由预录数词、单位和固定词组组成。允许实时合成的宿主可在缺少录音时用本地 TTS 播放原句。

维护者可用现有本地 Kokoro 模型生成这组片段。以下命令在仓库根目录运行。

```powershell
dotnet run --project tools/LinkEts2Nav.Speech -- --generate-journey-pack --model-dir MODEL_DIR --cache-dir CACHE_DIR --output artifacts/speech/my-pack/Journey
```

使用自己的配音时，先运行 `--export-journey-jobs --output artifacts/speech/journey-jobs.json` 导出文本，再用下文的 `--import-pack` 将同一模型、同一音色的 24 kHz 单声道 PCM16 录音导入包内的 `Journey` 目录。导出和本地生成都接受 `--texts journey-lines.txt`，文件采用 UTF-8，每行一条真实的出发或重新规划提示，可将该行的距离与时长额外录成自然分句。生成常用语音包时，当前所选包的行程录音会一并沿用。

## 导出待生成任务

在仓库根目录执行：

```powershell
dotnet run --project tools/LinkEts2Nav.Speech -- --export-jobs --output artifacts/speech/jobs.json
```

生成 JSON 的格式为：

```json
{
  "Schema": 1,
  "Kind": "fixed",
  "Items": [
    { "Text": "五百米后，左转。", "File": "<文本的SHA256大写十六进制>.wav" }
  ]
}
```

将 `Items` 交给所选语音库或脚本：逐条合成 `Text`，把 WAV 写到输入目录下的 `File`。也可以修改 `File`，对应已经生成的文件，例如 `recordings/turn-left.wav`。它必须是相对输入目录的路径，不能越出输入目录。

自定义文本可存为 UTF-8 文件，每行一个完整句子，导出时加 `--texts your-texts.txt`。空行忽略，重复文本（含 Unicode 规范化后重复）会报错。固定包支持任意条数，运行时仍可为未匹配的动态文本合成语音。

## 生成音频与导入

音频必须是 **WAV、24,000 Hz、单声道、16 位有符号整数 PCM**。MP3、浮点 WAV、其他采样率或立体声不会隐式转换。已有音频可用自行安装的 FFmpeg 转换，例如：

```powershell
ffmpeg -i source.mp3 -ar 24000 -ac 1 -c:a pcm_s16le artifacts/speech/input/converted.wav
```

让对应任务的 `File` 指向 `converted.wav`，然后导入：

```powershell
dotnet run --project tools/LinkEts2Nav.Speech -- --import-pack --jobs artifacts/speech/jobs.json --input artifacts/speech/input --output artifacts/speech/my-pack --model my-provider-model --voice my-voice
```

`model` 和 `voice` 是自定义来源标识，不需要使用 Qwen 名称。工具先检查清单和全部输入文件，再通过同一打包器写出内容命名的 WAV 与含 SHA256 校验和的 `manifest.json`。缺失文件、非规范音频、重复文本或非法路径会报错；输入目录内没有被清单引用的文件忽略。重复导入时复用校验通过且来源标识一致的产物。输出包只包含本次清单，改变清单后不自动保留已移除的条目。

输入和输出目录必须相互独立，不能相同或嵌套，防止导入过程覆盖尚未读取的输入。保留原始输入直到导入完成。插件和工具按同一规则核对文件名、SHA256、RIFF 区块边界及 24 kHz 单声道 PCM16 采样格式，支持带有合法元数据区块的 WAV。更换模型或音色时修改对应标识，避免把旧缓存当作新音色。

旧包的必填清单字段、文件校验和及 WAV 均有效时，仍可按原文整句播放。模型、音色等附加信息的类型有误时，相关录音仅用于整句。设置页会分别提示格式错误、文件被占用和生成任务正在写入目录。

## 城市名片段

城市名使用独立清单和 `CityNames` 子包。这个历史目录名也用于码头等地点的独立名称片段，不限制名称必须属于城市。可从自己的游戏安装导出城市定义原名，不需要全图解析：

```powershell
dotnet run --project tools/LinkEts2Nav.Probe -- --game-path "<ETS2安装目录>" --export-city-names artifacts/speech/city-names.txt
```

仅导出冰岛时加 `--country iceland`。默认读取本机安装的官方归档；如需按当前配置读取，使用 Probe 已有的 `--game-log` 选项。结果来自 `city_data.city_name`，不代表所有城市在当前存档中均已启用或可达，也不包含所有入城牌的简称。牌面使用别名时可手动补入相应名称。

```powershell
dotnet run --project tools/LinkEts2Nav.Speech -- --export-jobs --kind city-names --texts artifacts/speech/city-names.txt --output artifacts/speech/city-jobs.json
# 用自己的语音库生成 city-jobs.json 中的音频到 city-input 后：
dotnet run --project tools/LinkEts2Nav.Speech -- --import-pack --jobs artifacts/speech/city-jobs.json --input artifacts/speech/city-input --output artifacts/speech/my-pack/CityNames --model my-provider-model --voice my-voice
```

名称导入工具按原有格式校验独立的城市包，每包最多 4096 项、清单最多 2 MiB，每个名称最多 128 个字符。名称保留原始 Unicode 拼写。入城提示所需的名称及中文前后段均有兼容预录片段时，可以拼接并缓存。仅无数值的登记入城提示可以回退到通用录音。

### 选择名称并检查缺失音频

优先准备运行时会使用的名称：城市定义原名、入城牌的唯一可读名称、货场显示名和轮渡港口显示名。牌面简称与全名、大小写不同的拼写分别保留，因为运行时按原文查找片段。不要直接合成所有指路牌文字：其中还包括道路编号、海拔、距离和设施说明。里程牌目标名可留作后续导航功能的名称来源，不必提前全部生成。

全图名称导出中的 `names.txt` 同样需要检查：一块入城牌有多个文本对象时，导出器会保留全部文字，而运行时只有唯一可读名称才会使用城市名。未解析的本地化标记、排版标记或 `\\xNN` 转义文本应先修复来源，不能当成待朗读名称。

将检查后的名称分别存为 UTF-8 文本清单，可合并清单并检查已安装的名称包：

```powershell
dotnet run --project tools/LinkEts2Nav.Speech -- --prepare-name-jobs --texts reviewed-cities.txt --texts reviewed-companies.txt --texts reviewed-ports.txt --pack artifacts/speech/my-pack/CityNames --output artifacts/speech/missing-name-jobs.json
```

重复的名称按 Unicode NFC 合并，输出旁的 `.coverage.json` 保留输入文件名及每个名称的 `ready`、`missing` 或 `invalid` 状态。只有文件名、校验和及 WAV 格式都正确的已有片段才算就绪；命令不调用语音服务，也不修改现有音频包。未指定 `--pack` 时导出全部名称任务。已有名称与新名称合计不能超过 4096 项；超出时应缩小安装包范围，不能将多批任务直接合并成超限包。

任务清单只包含缺失或损坏的片段。没有缺项时 `Items` 为空，无需生成。用任意服务生成后，导入此任务会创建只含这些片段的新包；更新原包前，应将其与原包中需要保留的有效片段一起整理为完整导入清单。Qwen 的追加命令则继续使用完整名称文本清单，已校验通过且来源相同的片段会复用。

近距离码头提示可按航行顺序拼接出发港、目的港和中文句段。拼接不完整且包内有“进入码头，按导航方向乘坐轮渡。”的整句录音时可降级播放。远距离预告只报“进入码头”。码头名称可以作为自定义 UTF-8 名称清单导出、生成和导入。城市定义导出命令不包含所有码头。

## 可选 Qwen 适配器

### 从完整句中提取模板片段

模板的固定部分应放在完整句中生成，再按字级时间戳提取，以保留上下文语调。默认方案位于 `tools/LinkEts2Nav.Speech/Texts/contextual-fragments.json`：每项给出片段文本、完整原句、填入的真实词汇及原文范围。例如“米处，有测速照相，限速”从“五百米处，有测速照相，限速八十。”中提取。

先导出直接生成的完整文案，以及模板使用的完整原句：

```powershell
dotnet run --project tools/LinkEts2Nav.Speech -- --export-context-jobs --output artifacts/speech/context-plan
dotnet run --project tools/LinkEts2Nav.Speech -- --generate-pack --keys .api-keys --texts artifacts/speech/context-plan/direct-texts.txt --output artifacts/speech/direct
dotnet run --project tools/LinkEts2Nav.Speech -- --generate-context-pack --keys .api-keys --output artifacts/speech/context
```

后两条命令会调用云端服务并可能计费，应顺序运行，避免触发并发限流。上下文生成开启 Qwen 的 `word_timestamp_enabled`。完整原句音频仅在本次任务内使用。工具按返回的实际文字和时间戳验证字边界并换算为 24 kHz 样本范围，持久化经校验的成品片段及来源。可通过 `--cache DIR` 指定片段缓存，默认使用输出目录旁的 `.fragment-cache` 目录。

输出的 `context-provenance.json` 保存原句、填词、文字范围、源 PCM 校验和、样本切点和模型音色。时间戳缺失、文字不能逐字对应、切点跨越一个时间戳词，或服务把原句分成多个独立句子时，工具会报告具体片段。提供方的索引可能按朗读字计数并将标点附在相邻字上，因此实际原文位置通过返回文字的严格顺序匹配确定。

已有外部专用录音时，可以从带有相同切分登记的输入目录导入切分。输入文件由调用者管理，工具仍只保存校验通过的片段：

```powershell
dotnet run --project tools/LinkEts2Nav.Speech -- --slice-context-pack --carriers REGISTERED_CARRIER_INPUT --output artifacts/speech/context
```

三个上下文命令都支持 `--plan FILE` 使用自定义方案。离线裁切总会更新片段及校验和，不能让旧半句音频或旧切点命中缓存。直接生成包与片段包分别只包含各自的文本，安装前使用默认完整任务清单与已有导入命令，将两者整理为一个完整固定包。

时间戳协议见 [Qwen 客户端事件](https://help.aliyun.com/zh/model-studio/qwen-audio-tts-client-events)及[服务端事件](https://help.aliyun.com/zh/model-studio/qwen-audio-tts-server-events)。

原有 Qwen 命令继续可用，仅显式执行时联网并可能计费。密钥放在被忽略的 `.api-keys` 中：

```powershell
dotnet run --project tools/LinkEts2Nav.Speech -- --generate-pack --keys .api-keys --output artifacts/speech/my-pack
dotnet run --project tools/LinkEts2Nav.Speech -- --generate-city-names --keys .api-keys --output artifacts/speech/my-pack/CityNames --texts artifacts/speech/city-names.txt
```

`--generate-pack` 也支持 `--texts UTF8_FILE`。Qwen 的城市生成命令会合并保留已有名称以支持追加；通用导入则严格采用本次任务清单。

## 收集常用语音

插件启用后自动在本机累计实际使用的语音。完整版的“开发诊断”仍可查看统计和导出 JSON / CSV。页面预览前 100 条，导出包含全部记录。收集不会调用云端服务、保存音频或复制车辆轨迹。

统计按原文精确分组，不把“二百”和“两百”等不同文本合并。入队仅计真正接受的新触发，重复规划和刷新不增加次数；后级覆盖、撤销、文字细化、播放失败和提示音另计。成功播报次数以统一播放器返回完成为准，表示软件播放完成，不保证玩家实际听见；回退提示音不算已朗读正文。首次和最近时间覆盖准备、入队、撤销与播放等活动。

实际工作进程准备请求会记录次数、总耗时、最高耗时和其返回的缓存命中信息；缓存未命中可能包含本地合成或片段拼接，不能视为纯模型推理耗时。来源与触发阶段来自事件本身；未确定的信息保留未知，不根据句子样子推测语音来源。完整句不在固定包里仍可能由预生成名称和模板组合，候选列表仅辅助选句，不表示一定需要整句预生成。

累计结果位于宿主 `Cache/LinkEts2Nav/SpeechUsage/summary.json`，包含统计口径版本及收集会话标识。每30秒后台原子保存一次，正常停用时刷新，并保留一份上次有效文件；无法读取的原文件另存留查，不直接丢弃。重启读取累计值后只添加新活动，重复保存不会重复累加。崩溃可能丢失上次成功保存后的内存记录，磁盘错误会显示在页面和日志，且不阻断播放。导出保存在该目录的 `Exports` 子目录，每次生成独立文件夹，不覆盖旧导出。JSON保存原始文字，CSV为电子表格公式起始字符添加安全前缀；没有历史日志回填或模拟驾驶数据混入统计。

## 使用语音包

在导航设置的“使用已有语音包”填入本机语音包目录，点击“校验并应用”。页面验证清单、文件校验和和音频格式，成功后保存到现有语音设置。相对路径以宿主目录为基准，页面同时显示实际生效的目录。

运行中的插件会切换语音工作进程、固定音频缓存及名称片段。正在播放的片段允许播完，后续使用新包。插件或语音尚未启用时，设置在下次启用后生效。成功应用时保存一份已校验的本地快照。启动时优先恢复与配置目录相符的已应用快照，源目录暂时不可用时仍可播放该快照。手动改配到新目录后，从新目录校验并恢复。快照和当前源包都不可用时，按现有规则使用已配置的本地合成或提示音。

开发宿主可选择任意来源包：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/dev.ps1 -Action Run -SpeechPackPath artifacts/speech/my-pack
```

也可以在宿主的 `Settings/LinkEts2Nav.Speech.json` 中将 `packDirectory` 指向自制包目录。路径相对宿主目录解析；本地动态合成仍需要原有模型配置。只安装城市子包也可使用。`dev.ps1` 未指定参数时保留原有本地 Qwen 目录作为兼容默认值，并不限制语音包来源。

缓存文件中的历史 `qwen-` 前缀只是旧命名，不影响其他服务商生成的包。请按所用语音库的许可自行决定音频能否分发。


## 运行时准备和热切换

导航动作、测速和环境预警、行程及状态提醒共用一个串行准备服务。等待播放的请求按播放器使用的优先级和入队次序准备。未触发请求按触发点或窗口起点离车辆的距离准备。相同文案和拼接所需内容可以共用音频。提示身份、当前文案和资源版本都须匹配，准备结果才可交给播放器。

业务端提交地名及通用文案、行程自然分句、测速限速值和数字片段。组合动作和普通动作均按当前完整文案准备音频并判断就绪。组合句只记录自身的播放结果。后续直行辅助提示按自己的条件入队，由自身的动作终点清理。播放回执记录实际文字、已用源音频类型与提示音原因。使用统计导出包含等待时长、准备时长及实际播出的通用文案。

选包时一起校验整句、`CityNames`、`Navigation` 和 `Journey` 清单。经校验的内容按清单摘要存入宿主的 `Cache/LinkEts2Nav/SpeechResources`。插件用内存中的名称录音、本地缓存和 Kokoro 词典判断地名能否播报，工作进程负责准备音频。仅预合成模式使用已校验的名称录音。

新包准备就绪后，在导航循环下一次读取车辆状态前应用。名称查询和音频使用同一个资源版本。已经起播的提示可以播完，等待播放的提示按新资源重新选择文案并准备音频。路线和触发账本由导航调度持有。制包失败或取消时，当前资源仍可播放。
