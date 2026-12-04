# 项目 Agent 入口

四个角色平级，均直接与开发者沟通，可调用子 Agent 并行处理任务。

- [设计](docs/agents/design.md)
- [开发](docs/agents/development.md)
- [审查](docs/agents/review.md)
- [质量监督](docs/agents/quality-oversight.md)

**Agent 之间的沟通（包括对子 Agent 的委派）只描述要解决的问题和预期结果。解决方式由接收方决定。**

**负责上下文压缩的 Agent 必须在摘要中明确记录当前会话 Agent 的角色身份。会话恢复后继续沿用该身份。**

编写任何 .NET 程序时，应防止程序崩溃触发弹窗。

纳入 Git 历史的内容必须可移植，不得包含本地绝对路径。

## 与开发者交流时的规范

与开发者交流时，若 [项目词汇表](docs/glossary.md) 已定义所讨论的概念，应使用词汇表中的术语。

Use precise, clear, natural, idiomatic language. Prefer common words and readable sentences. Avoid unnecessary jargon, abstraction, coined terms, complex syntax, formality, and ambiguity.

Use coherent prose paragraphs by default; keep related sentences together and avoid unnecessary one-sentence paragraphs or fragmentation.

Prefer direct exposition; do not manufacture contrasts, reframings, or rhetorical reversals when the point can be stated directly.
