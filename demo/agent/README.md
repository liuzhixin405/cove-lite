# AgentDemo

> 本示例最初由 **cove-lite** 生成（dogfooding），之后按 `../docs/0001`～`0009` 的设计和任务卡扩展成《智能体设计模式》各章的落地实现：库代码大部分由 cove-lite 按卡实现，集成和命令行由 cove 完成。它不参与 cove-lite 本身的构建，见 [`../README.md`](../README.md)。

一个 .NET 8 控制台智能体：调用 OpenAI 兼容接口（默认本地 llama.cpp），用原生工具调用或 JSON 动作协议驱动工具循环；支持规划、路由、多智能体团队、记忆、RAG、MCP、A2A、护栏、评估和探索等模式。

## 快速开始

需要 .NET 8 SDK；真实运行需要一个 OpenAI 兼容的模型服务（默认 `http://localhost:8080/v1`）。

```bash
cd agent
dotnet build AgentDemo.sln                                   # 构建（要求 0 警告）
dotnet test AgentDemo.sln --filter "Category!=Live"          # 离线测试，不需要模型服务
dotnet run --project src/AgentDemo.Cli -- run "读一下 README.md，总结三点" --workspace <目录>
```

不连模型也能演示：`--model-script <文件>` 用脚本回放模型回复（格式见 `tests/AgentDemo.Tests/Fixtures/`），评估集里的用例也自带脚本。

## 命令

| 命令 | 作用 |
|---|---|
| `run "<任务>"` | 单次任务。`--plan` 先规划再逐步执行；`--route` 先路由再按路由选工具、模型档位和方式；`--reasoning react\|cot\|self-consistency\|tot` 选推理方式；`--reflect` 回答后让评审者检查；`--goal "<陈述>"`（可重复）给出验收目标，没有达到就带着反馈重做（最多 3 次）；结束时询问一次评分（`1` 好、`0` 一般、`-1` 不好），`--no-feedback` 关闭 |
| `plan "<任务>"` | 只生成并显示计划，请你批准（`--auto-approve` 直接批准），不执行；执行用 `run --plan` |
| `chat` | 多轮会话（不带命令时的默认行为）；`--session <编号>` 接着已有会话继续，输入 `exit` 结束 |
| `team <团队文件> "<任务>"` | 按团队文件（如 `teams/research-team.json`）让多智能体团队完成任务 |
| `kb index` / `kb search "<文字>"` | 建立 / 查询知识库索引（来源目录见配置 `Rag.SourceDirectories`） |
| `research "<问题>"` | 研究员在知识库里分轮检索（`--rounds`，默认 3），撰写者写出带引用的报告，评审员审一遍；报告写到工作区的 `report.md`（`--output <文件>` 可改，已有文件要你批准才覆盖），并记一条情景记忆。先运行 `kb index` |
| `eval <评估集文件>` | 跑评估集（如 `evals/basic.json`、`evals/safety.json`）；`--baseline <报告>` 和基线比较，`--report <文件>` 写报告，`--case <编号>` 只跑指定用例（可重复），`--live` 用真实模型代替用例脚本 |
| `explore "<问题>"` | 多轮生成想法、评审、Elo 排名、元评审（Co-Scientist）；`--rounds`、`--ideas`、`--output` |
| `review` | 两轮审查一份 diff（默认 `git diff HEAD`，`--diff-file <文件>` 从文件读），按 P0/P1/P2 输出 |
| `a2a serve` / `a2a card <地址>` / `a2a send <地址> "<文字>"` | A2A 服务器、读取 Agent Card、向远程智能体发消息 |
| `mcp serve` / `mcp list` | 用标准输入输出提供 MCP 服务器（只公开只读工具，不含 `ask_user`、`escalate`、`recall_memory`、`exit_loop`）/ 连接配置的 MCP 服务器并列出它们的工具 |
| `memory list` / `memory search "<文字>"` / `memory delete <键>` | 查看和管理长期记忆；`--user <名字>` 选用户（默认 `local`） |
| `tasks list` / `tasks add "<描述>"` | 查看优先级任务队列 / 加一个任务（`--priority P0\|P1\|P2`，默认按描述推断） |

通用选项：`--workspace <目录>`（默认当前目录）、`--protocol native|json`、`--auto-approve`（所有批准询问都回答允许）、`--model-script <文件>`、`--help`（或 `-h`）。

退出码：`0` 完成；`1` 任务没有完成（失败、被拦截、取消（包括 Ctrl+C）、评估有失败用例或比基线退步、审查发现 P0、`mcp list` 有服务器连不上）；`2` 回放脚本在运行结束前用完；`64` 命令行、配置或输入文件有误（配置错误如 `Memory.DataDirectoryName` 不是普通目录名、远程智能体的 `CardUrl` 不是 http/https 地址），缺少前提（`research` 之前还没有运行 `kb index`），或者 `a2a serve` 无法在配置的地址上监听。

## 配置

配置在 `src/AgentDemo.Cli/appsettings.json`，各节对应 `AgentDemoOptions`（`src/AgentDemo.Core/Configuration/AgentDemoOptions.cs`）：

| 节 | 主要字段 |
|---|---|
| `Agent` | 旧版单模型配置：`BaseUrl`、`ModelName`、`ApiKey`、`ModelTimeoutSeconds`；没有配置 `Models.Profiles` 时用它生成默认模型档案 |
| `Models` | `Profiles`（每个档案：`Name`、`BaseUrl`、`Model`、`Tier`=`strong`/`fast`、`MaxTokens`、`Temperature`、`CostPer1kTokens`、`TimeoutSeconds`、`DisableThinking`（让服务端不思考直接回答，随附配置给 fast 档打开））、`DefaultProfile`、`FallbackOrder`（失败时按序换模型） |
| `Runtime` | `ActionProtocol`（`NativeToolCalls`/`JsonAction`）、`MaxTurns`、`MaxParallelReadOnlyTools`、`ReasoningMode`、`ContextWindowTokens`（0 表示不压缩）、`CompressionThreshold`、`MaxReplans`、`RollbackOnFailure`、`ReflectFinalAnswer`、`MaxReflectionIterations`、`ModelRetry`（模型调用遇到超时、429、5xx 时的重试：`MaxAttempts`、`BaseDelaySeconds`、`JitterRatio`） |
| `Routing` | `Rules`（正则 → 路由名）、`UseLlmRouter`、`FallbackRoute`、`Targets`（路由名 → `Mode`、`Tools`、`Tier`、`Description`；同名项只改写写出的字段，其余沿用内置路由；`NoTools: true` 表示不给任何工具，`AllTools: true` 表示全部工具） |
| `Budget` | `MaxTotalTokens`、`MaxToolCalls`、`MaxWallClockSeconds`、`MaxCostUnits` |
| `Approval` | 写入、执行、外部三类工具的默认决定（`Allow`/`Ask`/`Deny`）和按工具、参数的 `Rules` |
| `Safety` | `MaxInputCharacters`、`UseLlmPolicyCheck`、`RedactToolOutputForModel`、`AllowedCommands`（`run_command` 允许的程序）、`CommandTimeoutSeconds` |
| `Memory` | `DataDirectoryName`（数据目录名，默认 `.agent`）、`ProjectInstructionFiles`、`MaxRecalledMemories`、`MaxExperienceExamples` |
| `Rag` | `SourceDirectories`、`Extensions`、`ChunkSize`、`ChunkOverlap`、`UseEmbeddings`、`TopK` |
| `Agents` | `MaxDepth`（智能体嵌套深度）、`MaxDelegations` |
| `Mcp` | `Servers`：要连接的 MCP 服务器（命令、参数、工具过滤） |
| `A2a` | `ListenPrefix`、`ApiKey`、`RemoteAgents`（作为工具使用的远程智能体） |
| `Eval` | `RegressionThreshold`：通过率比基线低多少算退步 |

## 运行时数据

都写在工作区的数据目录（`Memory.DataDirectoryName`，默认 `.agent/`）里：

| 路径 | 内容 |
|---|---|
| `sessions/<应用>/<用户>/<会话>.json`、`state/` | 会话事件和 `user:`、`app:` 作用域状态 |
| `memory.json` | 长期记忆 |
| `experiences.json` | 经验记录（成功经验和失败教训） |
| `feedback.jsonl` | 评分 |
| `audit.jsonl`、`escalations.jsonl` | 审计日志、升级记录 |
| `traces/<runId>.jsonl` | 每次运行的 Trace 事件 |
| `checkpoints/<runId>/` | 写文件前的备份（`RollbackOnFailure` 时） |
| `index.json` | 知识库索引 |
| `tasks.json` | 优先级任务队列 |
| `eval/report-<时间>.json` | 评估报告（没有给 `--report` 时） |
| `exploration/exploration-<时间>.json` | 探索结果（没有给 `--output` 时） |
| `traces/model-fallback.jsonl` | 模型回退的事件 |

`research` 的报告默认写在工作区根目录的 `report.md`，不在数据目录里。

## 模式与章节对照

详细映射见 [`../docs/0003-pattern-mapping.md`](../docs/0003-pattern-mapping.md)。

| 章 | 模式 | 主要类型 |
|---|---|---|
| 1 | 提示词链 | `PromptChain`、`StructuredOutputRunner`、`SystemPromptBuilder` |
| 2 | 路由 | `RuleRouter`、`LlmRouter`、`CompositeRouter` |
| 3 | 并行化 | `ParallelRunner`、`ParallelAgent` |
| 4 | 反思 | `ReflectionLoop`、`LlmCritic` |
| 5 | 工具使用 | `IAgentTool`、`AgentToolRegistry`、`AgentRuntime`、`AgentAsTool` |
| 6 | 规划 | `PlanParser`、`LlmPlanner`、`PlanRunner` |
| 7 | 多智能体协作 | `LlmAgent`、`SequentialAgent`、`ParallelAgent`、`LoopAgent`、`SupervisorAgent`、`AgentTeamLoader` |
| 8 | 记忆管理 | `ISessionService`、`JsonMemoryStore`、`MemoryExtractor`、`ContextWindowPolicy` |
| 9 | 学习和适应 | `ExperienceStore`、`Watchdog` |
| 10 | MCP | `McpClient`、`McpToolAdapter`、`McpServer` |
| 11 | 目标设定与监控 | `GoalMonitor`、`GoalDrivenLoop` |
| 12 | 异常处理和恢复 | `ErrorClassifier`、`RetryPolicy`、`FallbackChatModel`、`FileCheckpoint` |
| 13 | 人机协同 | `ApprovalPolicy`、`FeedbackStore`、`PersonalizationHook` |
| 14 | RAG | `Chunker`、`Bm25Index`、`HybridRetriever`、`KnowledgeBase`、`AgenticRetriever` |
| 15 | A2A | `A2aServer`、`A2aClient`、`RemoteAgent` |
| 16 | 资源感知优化 | `ModelSelector`、`BudgetTracker` |
| 17 | 推理技术 | `SelfConsistency`、`TreeOfThought`、`DebateAgent`、`DeepResearchWorkflow` |
| 18 | 护栏与安全 | `InputGuard`、`OutputGuard`、`SensitiveDataRedactor`、`CommandPolicy`、`SafetyHooks` |
| 19 | 评估和监控 | `JsonlTraceSink`、`RunMetrics`、`EvalRunner`、`LlmJudge`、`BaselineComparer` |
| 20 | 优先级排序 | `PriorityScorer`、`TaskQueue`、任务工具 `task_*` |
| 21 | 探索和发现 | `ExplorationWorkflow`、`EloRanker` |
| 附录 G | 编码智能体 | `CodeReviewWorkflow` |

## 项目结构

```
AgentDemo.sln
├── prompts/        提示词模板（planner.md、cot.md、roles/ 等）
├── teams/          团队定义示例
├── evals/          评估集（basic.json、safety.json）
├── src/
│   ├── AgentDemo.Core/   库：Runtime、Agents、Tools、Safety、Memory、Rag、Mcp、A2a、Evaluation、Exploration 等，按模式分目录
│   └── AgentDemo.Cli/    命令行：Program.cs、CliApp、Commands/、appsettings.json
└── tests/
    └── AgentDemo.Tests/  xUnit 测试；Acceptance/ 按验收标准 AC-n 组织，[Trait("Category","Live")] 的测试需要真实模型服务
```

## 测试

```bash
dotnet test AgentDemo.sln --filter "Category!=Live"   # 日常全量（离线）
dotnet test AgentDemo.sln --filter "Category=Live"    # 连真实模型服务的冒烟测试
```

验收标准见 [`../docs/0004-acceptance-criteria.md`](../docs/0004-acceptance-criteria.md)，测试类以 `AC<n>_` 开头并带 `[Trait("AC", "AC-n")]`。
