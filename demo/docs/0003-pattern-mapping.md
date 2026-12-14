# 0003 逐章模式映射：书中要点 → 落地模块 → 任务卡 → 验收

> 迁移说明（2026-12-14）：示例项目已移到独立仓库 [`liuzhixin405/agent-csharp`](https://github.com/liuzhixin405/agent-csharp)。下文中的 `agent/...` 指该仓库中的对应路径（`agent/X` → `X`），历史命令和记录按当时的位置保留。

- 状态：已实施（2026-12-13）
- 日期：2026-12-11（创建）
- 来源：`D:/pdf/agent/jsonl/智能体设计模式.sections.jsonl` 全文通读（页码为原书页码）
- 关联：0001（目录与契约）、0004（AC）、0005~0007（卡）、0008（暂缓项）

阅读顺序与覆盖说明：本文件按书的章节顺序逐章列出。“要点”只摘对实现有约束力的内容；“落地”写清楚由哪个类型实现、关键细节是什么；书中只针对 Google ADK、LangChain、CrewAI 等框架 API 的写法，换成本项目的等价物（见附录 C 一节的对照表）。

---

## 第一部分

### 第 1 章 提示词链（p11-19）
- 要点：把复杂任务拆成顺序子步骤，上一步的输出作为下一步的输入；单一提示词会忽略指令、偏离上下文、传播错误、超出窗口、出现幻觉；步骤间用结构化输出（JSON）保证数据完整；步骤之间可以插入确定性逻辑（校验、条件分支、计算器等外部工具）；每一步可以有不同角色。用例：信息处理、复杂问答、数据提取 + 校验 + 条件重试、内容生成、代码生成（大纲 → 草稿 → 找错 → 重写 → 加测试）。上下文工程：系统提示 + 检索文档 + 工具输出 + 隐式数据（用户身份、交互历史、环境状态）。
- 落地：`PromptChain`（`ChainStep` 模板步骤 + `FunctionStep` 确定性步骤，校验失败带错误重试）；`StructuredOutputRunner`；上下文工程由 `SystemPromptBuilder` 分段组装（项目说明、记忆、经验、工具规格）。
- 卡：L-18、L-10、L-11、C-08。AC：AC-05、AC-37。

### 第 2 章 路由（p20-28）
- 要点：根据输入或状态选择下一步（子智能体、工具、澄清、升级）；四种实现：LLM 路由（只输出类别词）、嵌入路由、规则路由（快且确定）、ML 分类器；路由可用在开头、链中间、选工具时；必须有默认分支（unclear → 澄清）；示例对 LLM 输出做 strip 后匹配。
- 落地：`RuleRouter`（正则规则，带超时）、`LlmRouter`（输出归一化，未知 → 兜底路由）、`CompositeRouter`（先规则后 LLM）；路由结果决定工具子集、模型档位、走固定工作流还是规划（C-06）。嵌入路由依赖 embeddings，默认不启用（0008）。
- 卡：L-17、C-06。AC：AC-06。

### 第 3 章 并行化（p29-38）
- 要点：识别互不依赖的子任务并发执行，汇聚点等全部完成后综合（fan-out/fan-in）；适合 I/O 等待型任务；代价是设计、调试、日志更复杂；ADK 示例：ParallelAgent 各子智能体写 `output_key` 到共享状态，SequentialAgent 再运行合并智能体，合并时只能用输入里的摘要、禁止外部知识。
- 落地：`ParallelRunner`（并发上限、每支超时、失败隔离、按定义顺序返回）、`ParallelAgent`（写共享状态 + 可选合并智能体，合并提示带“只用给定结果”约束）；运行时同一回合的只读工具并行执行。本机服务只有 1 个槽位，模型调用不追求并发（0001 D9）。
- 卡：C-10、C-05。AC：AC-07。

### 第 4 章 反思（p39-47）
- 要点：执行 → 评审 → 优化 → 迭代，直到满意或到停止条件；生产者与评审者分离（不同系统提示、角色化，如资深工程师）；评审输出结构化（如 `{status, reasoning}`）或用哨兵短语停止；`max_iterations = 3`；与目标监控结合（目标是评估基准）、与记忆结合（累积反思避免重复错误）；代价是成本、延迟和历史膨胀。
- 落地：`ReflectionLoop`（最多 N 轮，评审意见进入下一轮生产者输入）、`LlmCritic`（JSON 评审，`approved` 且无问题才算通过）、`ICritic` 也可以由确定性检查实现（`GoalMonitor`）；运行时的 `ReflectFinalAnswer`（`run --reflect`）和 `research` 命令接入反思（C-13）；评审历史写 Trace，运行结束写入经验库。
- 卡：L-19、C-13、L-50、L-28。AC：AC-08。

### 第 5 章 工具使用（p48-61）
- 要点：六步——工具定义（名称、用途、参数类型和说明）→ LLM 决策 → 生成结构化调用 → 编排层执行 → 观察结果 → LLM 继续或回答；“工具”包括函数、API、数据库、其他智能体；工具返回干净数据或明确错误，由智能体决定下一步；代码执行工具弥补精确计算；函数调用由客户端执行。
- 落地：`IAgentTool`（JSON Schema 参数、风险等级）、`ToolArguments`（校验，错误回传模型而不是抛出）、`AgentToolRegistry`（规格列表、JSON 协议目录、子集）、`AgentRuntime` 的观察回传（修复 P1）、原生 `tool_calls` 与 JSON 动作两种协议；内置工具：`read_file`、`write_file`、`edit_lines`、`replace_text`、`search_files`、`list_dir`、`read_many_files`、`calculator`、`note`、`run_command`、记忆、任务、知识检索、人机交互；智能体作为工具（`AgentAsTool`）。
- 卡：L-03~L-08、C-05、L-34、C-15。AC：AC-01、AC-02、AC-03、AC-10、AC-42。

### 第 6 章 规划（p62-71）
- 要点：目标（内容 + 约束）→ 动作序列；核心是适应性：遇到障碍记录新约束、重新评估、重规划；权衡：方法已知、可重复就用固定工作流（限制自主性更可靠），方法需要发现才用规划；示例要求先列计划再执行，指定输出格式；Deep Research：多点研究计划 → 呈现给用户审阅修改 → 迭代搜索分析 → 长时异步 → 结构化报告和来源引用，公开中间步骤。
- 落地：`Plan`（步骤、依赖、状态、渲染）、`PlanParser`（依赖校验、去环）、`LlmPlanner`（创建、重规划、失败退化为单步）、`PlanRunner`（用户审批、逐步子运行、失败重规划，最多 `MaxReplans`）；固定工作流与规划由路由选择；深度研究见第 17 章。
- 卡：L-20、L-21、C-06、L-46。AC：AC-11、AC-28。

### 第 7 章 多智能体协作（p72-83）
- 要点：协作形式——顺序交接、并行、辩论与共识、层次（管理者委托）、专家团队、批评者-审查者；拓扑——单体、网络、监督者、监督者作为工具、层次化、自定义；要素——角色职责、通信渠道、交互协议、共享状态；ADK 原语 Sequential、Parallel、Loop（`max_iterations` + 检查者 escalate）、自定义非 LLM 智能体、AgentTool、父子层次；CrewAI 的 Agent(role, goal, backstory, allow_delegation)、Task(description, expected_output, agent, context)、Process.sequential。
- 落地：`IAgent`、`AgentContext`（共享状态、深度）、`LlmAgent`（角色提示、最小权限工具集、`OutputKey`）、`FunctionAgent`、`SequentialAgent`、`ParallelAgent`、`LoopAgent`、`SupervisorAgent`（JSON 委派，层次化即监督者嵌套）、`DebateAgent`、`AgentAsTool`、`AgentTeamLoader`（团队 JSON：sequential / hierarchical）。网络拓扑（点对点）由 A2A 远程智能体互相作为工具实现。
- 卡：C-09、L-31~L-35、C-10、L-37、C-11、L-72。AC：AC-12、AC-44、AC-25。

### 第 8 章 记忆管理（p85-98）
- 要点：短期记忆（上下文窗口，需要总结旧片段）与长期记忆（外部存储，语义检索后注入）；ADK 三概念——Session（ID、用户、事件时间序、状态、最后更新时间；创建、恢复、追加事件、删除）、State（键值，可序列化；前缀 `user:` 跨会话、`app:` 全局、`temp:` 仅当前轮；只能通过追加事件的 `state_delta` 或 `output_key` 修改）、Memory（可搜索长期库）；处理循环：收消息 → 取或建会话 → 用状态和历史处理 → 更新状态 → 封装事件 → 追加并持久化；内存实现用于测试，数据库实现用于持久化；长期记忆三类：语义（事实、用户画像）、情景（过去经历、成功交互作少样本示例）、程序（规则、系统提示；反思后改写自身指令）；LangGraph Store 的命名空间 + 键 + JSON 文档，带过滤和语义排序；Memory Bank 从对话中异步提取事实、按用户存储、整合新数据解决矛盾。
- 落地：`SessionModels`、`SessionState`（三种前缀作用域，不可变，`temp:` 不持久）、`ISessionService`（内存版、JSON 文件版）、`JsonMemoryStore`（命名空间 + 键，语义/情景/程序，冲突保留历史）、`MemoryTools`（程序记忆需批准）、`MemoryExtractor`、`ContextWindowPolicy`（修剪 + 摘要，工具调用成对保留）、`ProjectInstructions`。语义排序先用关键词重合度，嵌入可用时再加（0008）。
- 卡：L-22~L-27、L-29、L-30、C-08。AC：AC-13、AC-14、AC-42、AC-43。

### 第 9 章 学习和适应（p99-106）
- 要点：学习类型（强化、监督、无监督、少样本、在线、基于记忆）；PPO、DPO 属于模型训练；基于知识库的学习：存问题和成功方案，决策时参考成功模式、避开已知陷阱；SICA：版本档案 + 基准测试得分 → 选最佳版本 → 自我修改 → 再测试；异步监督者监控循环和停滞并可介入停止；上下文结构化；文件改动记 diff；容器隔离；AlphaEvolve 的生成-评估-选择进化循环；多智能体学习需要完整交互轨迹。
- 落地：`ExperienceStore`（成功经验和失败教训，相似任务注入少样本）、`Watchdog`（重复调用、无进展）、Trace 完整记录每个智能体的输入输出（第 19 章）、评估套件提供基准得分（成功率、耗时、token），可用于比较提示词或配置变体（A/B）。自我修改源码和模型训练不做（0008）。
- 卡：L-28、L-14、L-60、C-17。AC：AC-15、AC-16、AC-32。

### 第 10 章 MCP（p107-117）
- 要点：开放标准，客户端-服务器；服务器公开资源、提示、工具，客户端动态发现；包装遗留 API 不一定适合智能体，需要确定性过滤排序和智能体可读的格式；与函数调用对比（专有 vs 开放、一对一 vs C/S、显式告知 vs 动态发现）；考虑认证、错误回传、本地与远程、传输（本地 stdio，远程 Streamable HTTP）；ADK `MCPToolset(StdioServerParameters, tool_filter)`；FastMCP 服务器从函数签名生成 schema。
- 落地：`McpModels`、`JsonRpcConnection`、`McpClient`（2026-07-28 新版 + 2025-11-25 旧版双时代协商，工具、资源、提示）、`McpStdioProcess`、`McpToolAdapter`（`mcp__<服务器>__<工具>`、`toolFilter`、`isError` 与协议错误区分、只读提示映射风险等级）、`McpServer`（把本项目的只读工具经 stdio 暴露，两种握手都应答）。书中协议细节以官方规范为准（0001 调研第 2 条）。
- 卡：L-66、C-19、C-20、L-67、C-21。AC：AC-17、AC-18。

### 第 11 章 目标设定与监控（p118-126）
- 要点：目标要 SMART，有明确指标和成功标准；监控行动、环境状态和工具输出，反馈循环调整、修订计划或升级；示例：目标列表 → 生成代码 → 按目标批评 → LLM 只回答 True/False 判定 → 未达成带反馈修订，`max_iterations = 5`，清理代码围栏后保存；注意同一 LLM 既写又评会有偏差，仍需真正运行和测试，监控要有上限；更好的做法是分离角色。
- 落地：`Goal`、`SuccessCriterion`（文件存在、文件包含、命令成功、LLM 判定）、`GoalMonitor`（确定性检查优先，再用独立评审模型判定 True/False）、`GoalDrivenLoop`（反馈修订，超限升级）、`ProcessCommandRunner`（真正运行检查命令）。
- 卡：L-50、L-51、C-14。AC：AC-19。

## 第二部分

### 第 12 章 异常处理和恢复（p128-132）
- 要点：检测——工具输出无效、API 错误码、超时、不连贯响应、监控智能体主动发现；处理——日志、重试（瞬态）、回退、优雅降级、通知；恢复——状态回滚、诊断、自我纠正和重规划、升级；可与反思结合；ADK 示例：主处理器 → 回退处理器（看状态里的失败标记）→ 响应智能体；批处理遇到坏文件跳过、记录、继续、最后汇报；避免重复相同的无效操作。
- 落地：`ErrorClassifier`、`RetryPolicy`（指数退避 + 抖动，只重试瞬态）、`FallbackChatModel`（档位回退）、`FileCheckpoint`（写前备份、失败回滚）、`FailedCallLedger`（相同失败不重复执行）、`PlanRunner` 的重规划、`escalate` 升级；`read_many_files` 一个文件失败不影响其他文件（跳过并汇报）。
- 卡：L-13、L-49、L-15、L-14、C-06、L-58、L-06。AC：AC-20、AC-42。

### 第 13 章 人机协同（p133-138）
- 要点：人类监督、干预与纠正、学习反馈、决策增强、人机协作、升级策略；注意可扩展性、专家依赖和隐私（暴露给人前匿名化）；human-on-the-loop：人定策略，AI 执行；ADK 示例工具：排障、建工单、升级到人工；`before_model` 回调从状态取客户信息做个性化。
- 落地：`ApprovalPolicy`（按工具和风险的允许/询问/拒绝规则 = human-on-the-loop 策略）、`IUserInteraction`（审批、提问、通知）、`ask_user`、`escalate`（写升级记录并结束为 `Escalated`）、`FeedbackStore`（评分进入经验库）、`IAgentHooks.BeforeModelAsync`（`PersonalizationHook`，把 `user:` 状态里的姓名、偏好、语言注入系统消息，C-08）、展示前脱敏。
- 卡：L-16、L-58、L-59、C-16、C-05、C-08。AC：AC-21。

### 第 14 章 知识检索 RAG（p139-150）
- 要点：查询 → 语义检索 → 增强提示 → 生成；嵌入、相似度、分块（示例 chunk_size 500、overlap 50）、向量搜索、BM25、混合搜索、向量数据库；挑战：答案跨块、噪声、矛盾来源、预处理和更新成本；GraphRAG；Agentic RAG：反思与来源验证（看元数据，新的、权威的优先）、协调冲突、多步分解子查询、识别知识缺口后用外部工具；提示模板“不知道就说不知道”。
- 落地：`TextTokenizer`、`Chunker`（标题 → 段落 → 长度，带重叠和标题路径）、`Bm25Index`、`VectorIndex` + `HybridRetriever`（RRF）、`LlamaCppEmbedder`（可选）、`KnowledgeBase`（增量索引、持久化）、`AgenticRetriever`（子查询、冲突、缺口）、`search_knowledge` 工具（带引用）。GraphRAG 和外部网页搜索不做（0008）。
- 卡：L-01、L-38~L-42、C-12。AC：AC-22、AC-23。

### 第 15 章 A2A 智能体间通信（p152-161）
- 要点：用户、A2A 客户端、A2A 服务器（不透明的远程智能体）；Agent Card 描述身份、端点、版本、能力、认证、输入输出模式、技能；发现方式：标准 URI、注册表、直接配置；任务是异步工作单元，有唯一 ID 和状态；消息由 parts 组成，产出是工件；contextId 分组；交互方式：同步、异步轮询、SSE 流式、推送；HTTP + JSON-RPC 2.0；安全：mTLS、审计、卡片声明认证、凭据走请求头；A2A 是智能体之间的委派，MCP 是智能体与工具之间。书中方法名是旧版。
- 落地：`A2aModels`（v1.0 字段）、`A2aTaskStore`（状态机）、`AgentCardBuilder`、`A2aServer`（卡片 + JSON-RPC：SendMessage、GetTask、ListTasks、CancelTask；版本头；API Key；审计）、`A2aClient`（发现、同步、轮询）、`RemoteAgent`（作为智能体和工具）。流式、推送、gRPC、REST 暂缓（0008）。
- 卡：L-68~L-72、C-22、C-23。AC：AC-24、AC-25。

### 第 16 章 资源感知优化（p162-171）
- 要点：动态管理计算、时间、财务资源；按复杂度选模型（简单用快模型，复杂用强模型；规划用强模型，执行简单调用用便宜模型）；回退到更经济的模型；路由器可用简单指标（查询长度）或 LLM 分类（JSON）；批评智能体评估回答质量、识别次优路由；其他技术：自适应工具选择、上下文修剪和摘要、资源预测、成本敏感探索、优雅降级、优先级。
- 落地：`ModelProfileOptions`（档位：同一服务、不同参数）、`ComplexityClassifier`（规则 + 可选 LLM 分类）、`ModelSelector`（按档位选择、记录各档位成功率供评估）、`BudgetTracker`（token、工具调用、墙钟、成本单位）、`FallbackChatModel`、`ContextWindowPolicy`；超预算时返回部分结果（优雅降级）。
- 卡：L-47~L-49、L-30、C-14。AC：AC-26、AC-43、AC-20。

### 第 17 章 推理技术（p172-187）
- 要点：CoT；ToT（分支、评估、回溯）；自我纠正（按原始要求审查草稿再修订）；PAL（生成并执行代码做精确计算）；推理模型的思考预算；推理扩展定律（小模型 + 更多推理计算：多候选 + 选择）；ReAct（思考 → 行动 → 观察循环，少样本轨迹）；CoD 辩论链、GoD 辩论图；MASS（先优化单体提示，再组合拓扑，再联合优化）；Deep Research 与 DeepSearch 图（生成查询 → 并行检索 → 反思缺口 → 继续或定稿）。
- 落地：`ReasoningMode`（Direct、Cot、React、SelfConsistency、TreeOfThought）、`SelfConsistency`、`StepBackPrompting`（附录 A）、`TreeOfThought`（束搜索 + 剪枝）、自我纠正复用 `ReflectionLoop`、PAL 用 `calculator`（不执行任意代码，见 0008）、ReAct 是运行时本身（JSON 协议的 `thought` 字段、原生协议的 `reasoning_content` 写入 Trace）、`ReasoningText`（剥离思考内容）、`DebateAgent`（CoD）、`DeepResearchWorkflow`。MASS 和 GoD 不做（0008）。
- 卡：L-43~L-46、L-35、L-08、C-13。AC：AC-27、AC-28、AC-44。

### 第 18 章 Guardrails/安全模式（p188-199）
- 要点：分层防御——输入验证清理、输出过滤后处理、提示词级约束、工具使用限制、外部审核、人工监督；便宜快模型做预筛；CrewAI 策略执行者：温度 0，按策略清单输出 `{compliance_status, evaluation_summary, triggered_policies}`，校验函数剥离围栏、解析、检查字段；Vertex：`before_tool_callback` 校验参数（与会话用户不一致则阻止），安全提示输出 `{decision, reasoning}`，显示前清理模型输出防 UI 注入，代码执行隔离；可靠智能体：检查点与回滚、模块化、结构化日志、最小权限原则。
- 落地：`InjectionDetector` + `InputGuard`、`LlmPolicyEvaluator`（校验失败即关闭，决策 Q2）、`OutputGuard`（控制字符清理、提示泄漏、脱敏）、`SensitiveDataRedactor`、`WorkspacePathResolver`、`CommandPolicy`、`ApprovalPolicy`、`IAgentHooks.BeforeToolAsync` 可拦截（`SafetyHooks` 检查参数里的 `user_id` 与会话 `user:id` 是否一致，C-16）、`FileCheckpoint`、每个子智能体只拿声明的工具、`AuditLog`。
- 卡：L-54~L-57、C-04、C-15、L-16、C-16、L-15、L-58。AC：AC-04、AC-29、AC-30、AC-21。

### 第 19 章 评估和监控（p200-211）
- 要点：性能跟踪、A/B 测试、合规审计、漂移和异常检测、学习进度；响应评估：精确匹配不够，用 Levenshtein、Jaccard、关键词、嵌入相似度、LLM-as-a-Judge；延迟和 token 用真实计数并持久化；LLM 评审：评分标准、JSON 结果、低温度、解析失败返回空；方法对比：人工、LLM 评审、自动指标；轨迹评估：精确、按序、任意顺序、精确率、召回率、单工具；测试文件与评估集；多智能体评估；承包商模型：正式合约 → 协商 → 质量为中心的迭代 → 子合约分解；ADK 的评估 CLI 可指定子集。
- 落地：`JsonlTraceSink`、`RunMetrics`、`TextSimilarity`、`TrajectoryMatcher`、`LlmJudge`、`EvalSetLoader`、`EvalRunner`（离线回放 / 在线）、`EvalReportWriter`、`BaselineComparer`（退化检测、A/B）、`TaskContract` + `GoalDrivenLoop`（承包商模型）；子合约即计划步骤（计划 JSON 的 `acceptance` 字段解析为 `PlanStep.AcceptanceCriteria`，L-20；C-14 让 `PlanRunner` 在步骤完成后用 `GoalMonitor` 验收）。嵌入相似度依赖 embeddings，默认不用（0008）。
- 卡：L-60~L-65、C-17、C-18、L-51、L-20、C-14。AC：AC-31~AC-34、AC-19。

### 第 20 章 优先级排序（p212-218）
- 要点：标准（紧急、重要、依赖、资源、成本收益、偏好）→ 评估 → 调度 → 动态重新排序；层面：目标、子任务、即时行动；LangChain 示例：任务 ID `TASK-001` 格式、P0/P1/P2、创建/定优先级/分配/列出四个工具，非法优先级返回错误，“紧急/ASAP/关键”判为 P0，默认 P1 和默认执行者。
- 落地：`WorkItem`、`PriorityScorer`（加权评分、关键词推断）、`TaskQueue`（依赖、截止、动态调整、持久化）、`task_create`/`task_set_priority`/`task_assign`/`task_list` 工具；计划步骤就绪顺序也可用评分排序（`PlanRunner` 可选）。
- 卡：L-52、L-53、C-14。AC：AC-35。

### 第 21 章 探索和发现（p219-227）
- 要点：主动寻找新信息、尝试新方法；Co-Scientist：主管协调，生成、反思（同行评审：正确性、新颖性、质量）、排名（Elo 锦标赛）、进化、邻近度（聚类）、元审查，“生成-辩论-进化”循环，科学家在环，输入输出都做安全审查；Agent Laboratory：文献综述 → 实验 → 报告 → 知识共享，多评审角色，JSON 评分，失败重试 3 次。
- 落地：`Idea`、`IdeaReviewer`（多角色、JSON、重试 3 次）、`EloRanker`（K = 32）、`IdeaDeduplicator`（Jaccard 聚类）、`ExplorationWorkflow`（多轮生成-评审-去重-排名-进化-元审查，可选人在环，护栏包裹）。
- 卡：L-73~L-75、C-24。AC：AC-36。

### 结论（p228-231）
- 要点：模式分四类——核心执行与分解、外部交互、状态与学习、协作与通信；组合示例：研究助手 = 规划 → 工具收集 → 研究员 → 撰写者 → 批评者（反思）→ 记忆贯穿；从 human-in-the-loop 走向 human-on-the-loop。
- 落地：`research` 命令就是这个组合（AC-38 用回放脚本验证至少 5 个模式出现在 Trace 中）；审批策略支持只在关键操作时询问。
- 卡：C-13、C-26。AC：AC-38。

## 附录

### 附录 A 高级提示技术（p233-249）
- 要点：清晰、简洁、动作动词、指令优于约束、迭代；零样本/单样本/少样本（3~5 个、类别混合）；系统提示、角色提示、分隔符、上下文工程；结构化输出 + 模式校验（“解析而非验证”）；CoT、自一致性、后退提示、ToT；工具调用 JSON；ReAct 轨迹；APE/DSPy 自动优化；负面示例、类比、分解式认知、用户画像、预设助手（Gems）、用 LLM 改进提示；最佳实践：控制最大 token、提示里用变量、提示存独立文件、记录尝试、自动化测试评估提示。
- 落地：`PromptTemplate`、`PromptLibrary`（`agent/prompts/*.md`）、`SystemPromptBuilder`（示例轨迹段）、`JsonExtraction` + `StructuredOutputRunner`、`StepBackPrompting`、`SelfConsistency`、`ChatRequest.MaxTokens`、预设助手即角色文件和团队定义；提示变体的自动优化（APE）不做，用评估集手动 A/B（0008）。
- 卡：L-02、L-09~L-11、L-44、C-11、C-18。AC：AC-37、AC-27、AC-32。

### 附录 B GUI 到现实环境（p250-254）
- 要点：计算机操控（截图、识别元素、操作鼠标键盘）、浏览器操控、多模态实时交互；特定操作需要用户明确授权；Vibe 编码配合记忆库（编码风格和约束）。
- 落地：只取“高风险操作需明确授权”（审批策略）和“项目记忆库”（`AGENT.md` 注入）；GUI、浏览器、多模态不做（0008）。
- 卡：L-16、L-29。AC：AC-21、AC-42。

### 附录 C 框架概览（p255-259）
- 要点：LangChain（线性链）、LangGraph（节点 + 条件边、循环、显式状态、可等待人工输入）、ADK（预制团队）、CrewAI（角色/任务/团队）及其他框架。
- 落地：`GraphWorkflow`（条件边、循环、最大步数、暂停与恢复）。框架概念对照：

| 书中框架概念 | 本项目 |
|---|---|
| LangChain LCEL 链 | `PromptChain` |
| LangGraph StateGraph | `GraphWorkflow` |
| ADK `LlmAgent` / `SequentialAgent` / `ParallelAgent` / `LoopAgent` / `AgentTool` | `LlmAgent` / `SequentialAgent` / `ParallelAgent` / `LoopAgent` / `AgentAsTool` |
| ADK `output_key`、`session.state` | `LlmAgent.OutputKey`、`SharedState` / `SessionState` |
| ADK `before_model_callback`、`before_tool_callback` | `IAgentHooks.BeforeModelAsync`、`BeforeToolAsync` |
| ADK `InMemorySessionService`、`DatabaseSessionService` | `InMemorySessionService`、`JsonFileSessionService` |
| ADK `MCPToolset(tool_filter)` | `McpToolAdapter.CreateAllAsync(toolFilter)` |
| CrewAI `Agent` / `Task` / `Crew(process)` | 团队 JSON + `AgentTeamLoader` |
| LangGraph `Store`（namespace + key） | `JsonMemoryStore` |
| ADK `AgentEvaluator` / `adk eval` | `EvalRunner` / `agentdemo eval` |

- 卡：L-36、L-37。AC：AC-41、AC-12。

### 附录 D AgentSpace（p260-265）
- 要点：无代码平台，连接器、预置提示库、知识图谱、A2A、权限控制。
- 落地：预置提示库对应 `agent/prompts/`；平台和界面不做（0008）。

### 附录 E 命令行上的 AI 智能体（p266-269）
- 要点：执行前阐述计划、Git 集成、MCP 扩展、ReAct、文件读写和 shell 工具、批量读文件、跨会话记忆工具、沙箱；Aider 的“编辑 → 跑测试 → 自动提交”；Terminal-Bench 的极简智能体和容器化评估。
- 落地：`plan` 命令与 `--plan`、`read_many_files`、`save_memory`/`recall_memory`、`run_command`（白名单 + 审批）、`--goal`（编辑 → 跑检查 → 失败修订）、`mcp` 命令；自动提交和容器沙箱不做（0008）。
- 卡：C-06、L-06、L-26、C-15、C-14、C-21。AC：AC-11、AC-42、AC-14、AC-19。

### 附录 F 推理引擎（p270-280）
- 要点：各模型自述的推理过程（解构 → 检索 → 选策略 → 逐步推理 → 生成 → 审查），置信度量化与交叉验证。
- 落地：最终回答前可选的自检（`--goal` 或反思），没有独立模块；`ReasoningContent` 记入 Trace 便于观察。

### 附录 G 编码智能体（p281-285）
- 要点：人类主导编排、上下文为王、直接访问模型；角色：脚手架（实施）、测试工程师、文档、优化、流程与审查（批判分析 → 深度反思 → 按优先级的摘要）；上下文准备区、版本化的角色提示目录；pre-commit 钩子触发审查。
- 落地：`agent/prompts/roles/*.md`（实施、测试、文档、优化、审查）、`CodeReviewWorkflow`、`review` 命令；pre-commit 钩子只在 README 里给出示例，不默认安装（0008）。
- 卡：C-11、L-76、C-24。AC：AC-40。

### 术语表与常见问题（p286-307）
- 要点：工具与技能（技能 = 工具 + 推理的组合）；反思分自查和独立评审；规划 = JSON 步骤数组逐步执行、结果回馈、可重规划，计划可展示给用户批准；HITL 节点：计划审批、工具授权（现实影响或经济成本）、歧义消解、最终输出审核；评估看结果、看过程（轨迹）、人工评分；非确定性系统的测试：检查关键信息和正确参数调用 + 模拟工具；优质系统提示要素：角色目标、工具规格、约束规则、流程指引、示范轨迹；防提示泄漏：推理与最终答案分离。
- 落地：技能 = 团队定义或角色文件 + 工具子集；HITL 四个节点分别对应 `PlanRunner` 审批、`ApprovalPolicy`、`ask_user`、运行后反馈；测试策略即本项目的假模型 + 轨迹断言（0004）；系统提示五要素即 `SystemPromptBuilder` 的分段；提示泄漏由 `OutputGuard` 检测，`ReasoningContent` 不进入最终回答。
- 卡：C-06、L-16、L-58、L-59、L-11、L-57。AC：AC-11、AC-21、AC-30、AC-37。
