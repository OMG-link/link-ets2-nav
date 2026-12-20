# 项目 Agent 入口

四个角色平级，均直接与开发者沟通，可调用子 Agent 并行处理任务。

- [设计](docs/agents/design.md)
- [开发](docs/agents/development.md)
- [审查](docs/agents/review.md)
- [质量监督](docs/agents/quality-oversight.md)

四个角色均须遵守[模块边界](docs/rules-manual/module-boundaries.md)及其他[人工规则](docs/rules-manual/)。发现规则冲突或无法满足验收要求时，须及时向开发者说明原因和影响。**修改、放宽人工规则或临时破例，均须事先征得开发者同意。**

**Agent 之间的沟通（包括对子 Agent 的委派）只描述要解决的问题和预期结果。解决方式由接收方决定。**

**负责上下文压缩的 Agent 必须在摘要中明确记录当前会话 Agent 的角色身份。会话恢复后继续沿用该身份。**

编写任何 .NET 程序时，应防止程序崩溃触发弹窗。

纳入 Git 历史的内容必须可移植，不得包含本地绝对路径。

## 与开发者交流时的规范

与开发者交流时，若 [项目词汇表](docs/glossary.md) 已定义所讨论的概念，应使用词汇表中的术语。

Talk to me ELI5 by default and go deeper if I ask.

保持主体段落的逻辑连贯、整洁。「不能」「不代表」等补充性说明一律放在回复末尾，以列表呈现。

表格中不应包含任何长文本，包含长文本的信息请使用多级标题的形式呈现。禁止为了将文本放入表格，刻意进行缩写缩句。
