# 0006 任务卡：M4~M7（多智能体、RAG 与推理、资源与目标、安全与 HITL）

> 迁移说明（2026-12-14）：示例项目已移到独立仓库 [`liuzhixin405/agent-csharp`](https://github.com/liuzhixin405/agent-csharp)。下文中的 `agent/...` 指该仓库中的对应路径（`agent/X` → `X`），历史命令和记录按当时的位置保留。

- 状态：已实施（2026-12-13：M4～M7 的卡片全部完成，执行记录见 0009）
- 日期：2026-12-11（创建）
- 关联：0005（卡片格式说明，同样适用于本文）、0004（AC）

---

## M4 多智能体与工作流

### C-09 LlmAgent（cove）
- 文件：`Core/Agents/LlmAgent.cs`：把 `AgentRuntime` 包装成 `IAgent`。构造参数：名称、说明、角色提示（对应 CrewAI 的 role/goal/backstory，拼成一段）、允许的工具名列表（最小权限）、`OutputKey`（运行结果写入 `SharedState[OutputKey]`）、档位名。`RunAsync` 时把 `context.Input` 作为任务，把 `SharedState` 快照里本智能体声明要读的键（`InputKeys`）拼进任务上下文。
- 测试：`Tests/TestSupport/FakeAgent.cs`（返回固定输出或抛异常、可记录调用、可设置延迟和 `Escalate`）；`AC12_LlmAgentTests.cs`。
- AC：AC-12（基础）。

### L-31 FunctionAgent 与 SequentialAgent
- 章节：7（顺序交接；ADK SequentialAgent 和 output_key）、附录 C。
- 可写：`Core/Agents/FunctionAgent.cs`、`Core/Agents/SequentialAgent.cs`
- 接口：
  ```csharp
  public sealed class FunctionAgent : IAgent
  {
      public FunctionAgent(string name, string description, Func<AgentContext, CancellationToken, Task<AgentOutcome>> run);
  }
  public sealed class SequentialAgent : IAgent
  {
      public SequentialAgent(string name, string description, IReadOnlyList<IAgent> subAgents, bool passOutputAsNextInput = true);
  }
  ```
- 行为：同 AC-12 的 Sequential；子智能体失败 → 立即返回失败，`Error` 为 `<子智能体名> 失败：<错误>`，后面的不运行；`passOutputAsNextInput` 为真时下一个的 `Input` 是上一个的 `Output`，否则都用原始输入；`Usage` 累加；子智能体数为 0 → 构造时抛 `ArgumentException`；每个子智能体前后写 `TraceKinds.RunStart/RunEnd` 事件（`Agent` 字段为子智能体名）。
- AC：AC-12。预计 20 分钟。

### L-32 LoopAgent
- 章节：7（ADK LoopAgent：max_iterations + 条件检查者 escalate 停止）。
- 可写：`Core/Agents/LoopAgent.cs`
- 接口：`public LoopAgent(string name, string description, IReadOnlyList<IAgent> body, int maxIterations)`。
- 行为：同 AC-12 的 Loop；每轮按顺序运行 `body`，任一子智能体返回 `Escalate = true` 时本轮剩余的不运行、循环结束，结果 `Success = true`；子智能体失败 → 循环以失败结束；`SharedState["loop:iteration"]` 记录当前轮次（从 1 开始）；达到上限结束时 `Output` 是最后一个子智能体的输出，`Success = true`。
- AC：AC-12。预计 15 分钟。

### C-10 ParallelRunner 与 ParallelAgent（cove）
- 理由：并发（0002 第 3 节第 2 条）。
- 文件：`Core/Workflows/ParallelRunner.cs`（`RunAsync(IReadOnlyList<(string Key, Func<CancellationToken, Task<string>> Work)>, int maxConcurrency, TimeSpan? perBranchTimeout, CancellationToken)` → 每支 `BranchResult(Key, Success, Output, Error, Duration)`，按输入顺序返回）；`Core/Agents/ParallelAgent.cs`（子智能体并行，各自输出写 `SharedState[<子智能体的 OutputKey 或名字>]`；之后可接一个合并智能体，合并提示要求“只能使用上面提供的结果，不要引入外部知识”，对应书中 Merger 的约束）。
- 测试：`AC07_ParallelRunnerTests.cs`。
- AC：AC-07。

### L-33 SupervisorAgent
- 章节：7（监督者拓扑、层次化委托）。
- 可写：`Core/Agents/SupervisorAgent.cs`
- 接口：`public SupervisorAgent(string name, string description, IChatModel model, IReadOnlyList<IAgent> workers, int maxDelegations)`。
- 行为：同 AC-12 的 Supervisor；每次请求的系统提示列出工作者名称和说明，要求回复 `{"agent":"<名称>","input":"<交给它的任务>"}` 或 `{"final":"<最终回答>"}`；工作者的输出作为 `User` 消息 `<名称> 的结果：…` 回传；JSON 解析失败与名称不存在一样作为错误观察回传，同一类错误连续 3 次 → 失败；工作者运行时 `context.WithInput(input)`（深度 +1）。
- 只读参考：`agent/src/AgentDemo.Core/Prompts/JsonExtraction.cs`。
- AC：AC-12。预计 25 分钟。

### L-34 AgentAsTool
- 章节：7（监督者作为工具、ADK AgentTool）、5（委托给其他智能体也是工具）。
- 可写：`Core/Agents/AgentAsTool.cs`
- 接口：`public AgentAsTool(IAgent agent, AgentContext parentContext, int maxDepth)`，实现 `IAgentTool`；`Name` = 智能体名转小写、非 `[a-z0-9_]` 换成 `_`；参数 `{"input": string}`；`Risk = External`。
- 行为：同 AC-12 的 AgentAsTool；子智能体失败 → `ToolResult.Fail(Failed, …)`；`parentContext.Depth + 1 > maxDepth` → `Fail(Blocked, "超过最大嵌套深度 <n>")`，子智能体不运行。
- AC：AC-12。预计 15 分钟。

### L-35 DebateAgent
- 章节：7（辩论与共识）、17（CoD 辩论链）。
- 可写：`Core/Agents/DebateAgent.cs`
- 接口：`public DebateAgent(string name, string description, IReadOnlyList<(string DebaterName, IChatModel Model, string Stance)> debaters, IChatModel judge, int rounds)`。
- 行为：同 AC-44；第 1 轮每个辩手只看到问题和自己的立场；第 k 轮（k ≥ 2）看到其他辩手在第 k-1 轮的发言；裁判提示要求“综合各方论点，指出最有力的论证和仍存在的分歧，给出结论”；`Output` 为裁判回复；所有发言写入 `SharedState["debate:transcript"]`（每段 `[第 k 轮][辩手名] 内容`）。
- AC：AC-44。预计 20 分钟。

### L-36 GraphWorkflow
- 章节：附录 C（LangGraph：节点、条件边、循环、显式状态、可等待人工输入）。
- 准备（cove）：`Core/Workflows/GraphModels.cs`（`GraphState`（可序列化的字符串字典 + 当前节点 + 已访问序列）、`NodeResult`（`Continue(output)` 或 `NeedsHumanInput(question)`）、`WorkflowRunResult(Status: Completed|Paused|Failed, State, Question?, Error?)`）。
- 可写：`Core/Workflows/GraphWorkflow.cs`
- 接口：
  ```csharp
  public sealed class GraphWorkflow
  {
      public const string End = "END";
      public GraphWorkflow AddNode(string name, Func<GraphState, CancellationToken, Task<NodeResult>> run);
      public GraphWorkflow AddEdge(string from, string to);
      public GraphWorkflow AddConditionalEdge(string from, Func<GraphState, string> chooseNext);
      public GraphWorkflow SetStart(string name);
      public void Validate();                                         // 边指向不存在的节点 → InvalidOperationException
      public Task<WorkflowRunResult> RunAsync(GraphState initial, int maxSteps, CancellationToken cancellationToken);
      public Task<WorkflowRunResult> ResumeAsync(GraphState paused, string humanAnswer, int maxSteps, CancellationToken cancellationToken);
  }
  ```
- 行为：同 AC-41；节点输出写入 `state["<节点名>"]`；人工回答写入 `state["human:<节点名>"]` 后重新运行该节点；一个节点同时有普通边和条件边 → `Validate` 报错。
- AC：AC-41。预计 25 分钟。

### L-37 AgentTeamLoader
- 章节：7（CrewAI：Agent(role, goal, backstory, allow_delegation)、Task(description, expected_output, agent, context)、Process）。
- 准备（cove）：`Core/Agents/TeamDefinition.cs`（JSON 模型：`TeamDefinition { agents: TeamAgentDefinition[], tasks: TeamTaskDefinition[], process: "sequential"|"hierarchical", manager? }`；`TeamAgentDefinition { name, role, goal, backstory, tools[], allowDelegation, profile }`；`TeamTaskDefinition { id, description, expectedOutput, agent, context[] }`）。
- 可写：`Core/Agents/AgentTeamLoader.cs`
- 接口：`public static IAgent Load(TeamDefinition definition, Func<TeamAgentDefinition, IAgent> createLlmAgent, IChatModel managerModel, IReadOnlySet<string> knownToolNames)`（`TeamAgentDefinition` 是 `agents[]` 的元素类型，定义在 `TeamDefinition.cs`）。
- 行为：同 AC-12 的“团队定义”；任务按 `context` 依赖做拓扑排序，依赖的任务输出写进本任务的输入（`以下是前置任务的结果：…`）；`sequential` 生成 `SequentialAgent`，`hierarchical` 生成以 `manager` 为名的 `SupervisorAgent`；`expectedOutput` 拼进任务描述（`期望输出：…`）；未知智能体名、未知工具名、依赖有环 → `InvalidDataException`，信息指出具体名称。
- AC：AC-12。预计 25 分钟。

### C-11 角色提示与 team 命令（cove）
- 文件：`agent/prompts/roles/researcher.md`、`writer.md`、`critic.md`、`implementer.md`、`tester.md`、`documenter.md`、`optimizer.md`、`reviewer.md`（附录 G 的角色）；`agent/teams/research-team.json` 示例；CLI `team <file> "<任务>"`。
- 测试：`AC12_TeamCliTests.cs`（回放模式）。
- AC：AC-12。

---

## M5 RAG 与推理技术

### L-38 Chunker
- 章节：14（分块：按章节/段落，chunk_size + overlap）。
- 准备（cove）：`Core/Rag/RagModels.cs`（`SourceDocument(RelativePath, Text, LastModified)`、`Chunk(Id, Source, Text, HeadingPath, LastModified, Index)`、`RetrievalHit(Chunk, double Score)`、`HybridSearchResult(Hits, Warnings)`）。
- 可写：`Core/Rag/Chunker.cs`
- 接口：`public Chunker(int chunkSize, int overlap)`；`public IReadOnlyList<Chunk> Split(SourceDocument document)`。
- 行为：同 AC-22 的“分块”；先按 Markdown 标题（`#` 到 `######`）分节，节内按空行分段，段落依次装入当前块，装不下就开始新块；单段超过 `chunkSize` 时按字符硬切；重叠规则：同一节内，后一块以前一块末尾 `overlap` 个字符开头，且每块总长度（含重叠部分）不超过 `chunkSize`；不同节之间不重叠；例子：单节 1800 字、`chunkSize = 800`、`overlap = 100` → 3 块，第 2 块的前 100 字等于第 1 块的后 100 字；`HeadingPath` 如 `退款 > 时限`；`overlap >= chunkSize` → 构造时抛 `ArgumentException`；空文档 → 空列表。
- AC：AC-22。预计 25 分钟。

### L-39 Bm25Index
- 章节：14（BM25 关键字检索）。
- 可写：`Core/Rag/Bm25Index.cs`
- 接口：`Add(Chunk)`、`RemoveSource(string relativePath)`、`Search(string query, int topK, double minScore)`、`Count`；构造参数 `k1 = 1.2`、`b = 0.75`。
- 行为：标准 BM25（IDF = `ln(1 + (N - df + 0.5) / (df + 0.5))`），分词用 `TextTokenizer.Tokenize`；同 AC-22 的“检索”和第一个反例；同分按块 ID 字典序；`RemoveSource` 后 `N`、`df`、平均长度同步更新（测试会检查删除后分数等于从未添加时的分数）。
- AC：AC-22。预计 25 分钟。

### L-40 VectorIndex 与 HybridRetriever
- 章节：14（向量搜索、混合搜索）。
- 准备（cove）：`Core/Rag/IEmbedder.cs`（`Task<float[]> EmbedAsync(string text, CancellationToken)`）。
- 可写：`Core/Rag/VectorIndex.cs`、`Core/Rag/HybridRetriever.cs`
- 接口：`VectorIndex.Add(Chunk, float[])`、`RemoveSource`、`Search(float[] query, int topK)`（余弦相似度，零向量得 0）；`HybridRetriever(Bm25Index, VectorIndex?, IEmbedder?, int rrfK = 60)`、`SearchAsync(query, topK, cancellationToken)` → `HybridSearchResult(IReadOnlyList<RetrievalHit> Hits, IReadOnlyList<string> Warnings)`（`HybridSearchResult` 由 cove 在 `RagModels.cs` 里定义）。
- 行为：同 AC-22 的“混合”和第二个反例（嵌入器抛 `ModelCallException(501)` → 只用 BM25，返回结果里 `Warnings` 含 `嵌入不可用`）；RRF 分数 = Σ `1 / (rrfK + 排名)`（排名从 1 开始），各路取 `topK × 3` 个候选；向量维度不一致 → `ArgumentException`。
- AC：AC-22。预计 25 分钟。

### C-12 LlamaCppEmbedder（cove）
- 文件：`Core/Rag/LlamaCppEmbedder.cs`（`POST {BaseUrl}/embeddings`，`input` 为字符串，取 `data[0].embedding`）；默认关闭（`Rag.UseEmbeddings = false`，0001 D8）。
- 测试：`AC22_EmbedderTests.cs`（假 handler：正常、501）。
- AC：AC-22。

### L-41 KnowledgeBase
- 章节：14（预处理、增量更新、持久化）。
- 可写：`Core/Rag/KnowledgeBase.cs`
- 接口：
  ```csharp
  public sealed class KnowledgeBase
  {
      public KnowledgeBase(string workspaceRoot, RagOptions options, string indexFilePath, Chunker chunker, IEmbedder? embedder);
      public Task<IndexReport> IndexAsync(CancellationToken cancellationToken);   // IndexReport(Added, Updated, Removed, Unchanged)
      public Task<IReadOnlyList<RetrievalHit>> SearchAsync(string query, int topK, CancellationToken cancellationToken);
      public event Action<string>? FileChunked;                                    // 测试用来数重新分块的次数
  }
  ```
- 行为：同 AC-22 的“检索”和“增量”；遍历 `SourceDirectories` 下 `Extensions` 指定的文件（跳过 `.git`、`bin`、`obj`、`.agent`）；用 SHA-256 判断变化；索引文件保存每个文件的哈希、修改时间和块（启动时加载，不重新分块）；路径一律用 `/` 分隔的工作区相对路径。
- 只读参考：`Chunker.cs`、`Bm25Index.cs`、`HybridRetriever.cs`（L-38~L-40）。
- AC：AC-22。预计 25 分钟。

### L-42 AgenticRetriever 与 KnowledgeSearchTool
- 章节：14（Agentic RAG：多步分解、来源验证、冲突协调、知识缺口）。
- 可写：`Core/Rag/AgenticRetriever.cs`、`Core/Tools/Builtin/KnowledgeSearchTool.cs`
- 接口：`AgenticRetriever(KnowledgeBase knowledgeBase, IChatModel model)`、`RetrieveAsync(string question, int topK, CancellationToken)` → `AgenticRetrievalResult(IReadOnlyList<RetrievalHit> Hits, IReadOnlyList<string> SubQueries, IReadOnlyList<string> Conflicts, bool KnowledgeGap)`；工具名 `search_knowledge`，参数 `query`、`top_k`（默认 5），`Risk = ReadOnly`。
- 行为：同 AC-23；分解请求要求 JSON `{"sub_queries":[...]}`（最多 4 个；解析失败就只用原问题）；冲突判定请求只在命中来自 ≥ 2 个文件时发出，要求 JSON `{"conflicts":[{"chunks":["id1","id2"],"description":"…"}]}`；有冲突时，涉及的块按 `LastModified` 新的在前；工具输出每段 `[<块 ID>]（<修改日期>）<文本>`，有冲突时末尾加 `冲突：<说明>`。
- AC：AC-23。预计 25 分钟。

### L-43 ReasoningText
- 章节：17（推理模型的思考内容；最终答案抽取）。
- 可写：`Core/Llm/ReasoningText.cs`
- 接口：`StripThinking(string content)`（去掉所有 `<think>…</think>`，含未闭合的开头标签到结尾）、`ExtractFinalAnswer(string content)`（优先取最后一个 `最终答案：`/`答案：`/`Final Answer:` 之后的内容，否则取最后一个非空行）、`NormalizeAnswer(string answer)`（去首尾空白、句末标点、全角转半角数字、小写）。
- 行为：`"<think>想想</think>答案：42。"` → `StripThinking` 得 `答案：42。`，`ExtractFinalAnswer` 得 `42。`，`NormalizeAnswer` 得 `42`；`"４２"` → `42`；同 AC-27 的“思考内容”第二句。
- AC：AC-27。预计 15 分钟。

### L-44 SelfConsistency 与 StepBackPrompting
- 章节：17（自一致性）、附录 A（后退提示、自我一致性的温度设置）。
- 可写：`Core/Reasoning/SelfConsistency.cs`、`Core/Reasoning/StepBackPrompting.cs`
- 接口：`SelfConsistency(IChatModel model, int samples, double temperature)`、`RunAsync(IReadOnlyList<ChatMessage> messages, CancellationToken)` → `VoteResult(string Answer, int Votes, int Total, IReadOnlyList<string> AllAnswers)`；`StepBackPrompting(IChatModel model)`、`RunAsync(string question, CancellationToken)` → `(string Principle, string Answer)`。
- 行为：同 AC-27 的“自一致性”“后退提示”和反例；样本请求的 `Temperature` 用传入值（默认 0.8），依次串行调用（本机只有 1 个槽位，0001 E3）；答案用 `ReasoningText.ExtractFinalAnswer` + `NormalizeAnswer` 后投票；后退提示第 1 问模板：`回答这个问题之前，先说明解决这类问题需要用到的一般原理或概念：<问题>`。
- AC：AC-27。预计 20 分钟。

### L-45 TreeOfThought
- 章节：17（思维树：多路径、评估、回溯）。
- 可写：`Core/Reasoning/TreeOfThought.cs`
- 接口：
  ```csharp
  public sealed class TreeOfThought
  {
      public TreeOfThought(Func<string, int, CancellationToken, Task<IReadOnlyList<string>>> expand,   // (当前路径文本, 分支数) → 候选下一步
                           Func<string, CancellationToken, Task<double>> score,                         // 路径文本 → 0~1
                           int breadth, int depth, double pruneBelow);
      public Task<ThoughtPath> SearchAsync(string problem, CancellationToken cancellationToken);   // ThoughtPath(IReadOnlyList<string> Steps, double Score, int Expansions)
  }
  ```
- 行为：同 AC-27 的“思维树”；广度优先，每层保留得分最高的 `breadth` 个节点（束搜索）；得分低于 `pruneBelow` 的不进入下一层；全部被剪掉 → 返回得分最高的已评估路径；`LlmThoughtFunctions` 静态类提供基于 `IChatModel` 的 `expand` 和 `score`（评分回复解析 0~1 的数字，解析失败得 0）——同一文件内实现。
- AC：AC-27。预计 25 分钟。

### L-46 DeepResearchWorkflow
- 章节：17（Deep Research、DeepSearch 图：generate_query → 并行检索 → reflection → 继续或 finalize）、6（研究计划）、14。
- 准备（cove）：`Core/Reasoning/DeepResearchModels.cs`（`ResearchReport(Markdown, Citations, UnresolvedGaps, Rounds)`、`ResearchRound(Queries, HitIds, Gaps)`），并在骨架构造函数里注入并行检索委托 `Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<IReadOnlyList<RetrievalHit>>>>`（由 cove 用 `ParallelRunner` 实现，cove-lite 不碰并发）。
- 可写：`Core/Reasoning/DeepResearchWorkflow.cs`
- 接口：
  ```csharp
  public sealed class DeepResearchWorkflow
  {
      public DeepResearchWorkflow(IChatModel model,
                                  Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<IReadOnlyList<RetrievalHit>>>> retrieveInParallel,
                                  PromptLibrary prompts, ITraceSink trace, string runId, int maxRounds = 3, int maxQueriesPerRound = 3);
      public Task<ResearchReport> RunAsync(string question, CancellationToken cancellationToken);
  }
  ```
- 行为：同 AC-28；查询生成要求 JSON `{"queries":[...]}`（每轮最多 3 个）；反思要求 JSON `{"gaps":[...],"sufficient":bool}`；最终报告提示要求每个论断后标 `[块 ID]`；报告里不在已检索集合中的引用替换为 `[未核实]`；每个阶段写 Trace（`plan`、`tool_call`、`reflection`）。
- AC：AC-28。预计 25 分钟。

### C-13 推理模式与研究命令接入（cove）
- 内容：`Runtime.ReasoningMode`（`Direct`、`Cot`、`React`、`SelfConsistency`、`TreeOfThought`）接入运行时：`Cot` 在系统提示的流程段加入逐步思考指引（`agent/prompts/cot.md`），`SelfConsistency` 只用于不调用工具的问答；运行时把 `ReasoningContent` 写入 Trace 而不放进历史；`Runtime.ReflectFinalAnswer = true`（或 `run --reflect`）时，最终回答交给 `ReflectionLoop` + `LlmCritic`（角色文件 `roles/critic`，最多 `MaxReflectionIterations` 轮），评审意见写 `reflection` Trace（0001 第 4 节第 3.5 步）；`research` 命令里撰写者之后固定接一轮评审；CLI `--reasoning`、`--reflect`、`research`、`kb index`、`kb search`；`search_knowledge` 注册进默认工具。
- 测试：`AC27_ReasoningRuntimeTests.cs`、`AC28_ResearchCliTests.cs`、`AC08_ReflectFinalAnswerTests.cs`（评审者第 1 次不通过 → 最终回答是修订版，Trace 有 2 条 `reflection`）。
- AC：AC-08、AC-27、AC-28。

---

## M6 资源感知、目标监控、优先级

### L-47 BudgetTracker
- 章节：16（预算：token、时间、财务）。
- 可写：`Core/Resources/BudgetTracker.cs`
- 接口：`public sealed class BudgetTracker : IRunBudget`，构造参数 `BudgetOptions`、`TimeProvider`、`IReadOnlyDictionary<string, decimal> costPer1kTokensByProfile`；额外成员 `RecordModelCall(TokenUsage usage, string profileName)`、`Snapshot()` → `BudgetSnapshot(TotalTokens, ToolCalls, Elapsed, CostUnits)`。
- 行为：同 AC-26 的“预算”“用量”和反例；`Check()` 的 `Reason` 为 `tokens`、`tool_calls`、`wall_clock` 或 `cost`，按这个顺序检查；上限为 0 表示不限；计时从构造时开始。
- AC：AC-26。预计 15 分钟。

### L-48 ComplexityClassifier 与 ModelSelector
- 章节：16（按复杂度选模型；路由器智能体；批评智能体评估路由）。
- 可写：`Core/Resources/ComplexityClassifier.cs`、`Core/Resources/ModelSelector.cs`
- 接口：`enum TaskComplexity { Simple, Reasoning }`；`ComplexityClassifier.ClassifyByRules(string input)`、`ClassifyAsync(string input, IChatModel? classifierModel, CancellationToken)`；`ModelSelector(ModelsOptions options)`、`SelectProfile(TaskComplexity complexity, string? requestedProfile)` → `(string ProfileName, string? Warning)`、`RecordOutcome(string profileName, TaskComplexity complexity, bool success)`、`GetRoutingStats()`（每个档位、每类复杂度的成功率，供批评智能体和评估使用）。
- 行为：同 AC-26 的“档位选择”和反例；规则：长度 > 400 字符，或含关键词（分析、设计、重构、证明、比较、规划、为什么、analyze、design、refactor、prove、compare、plan、why）→ `Reasoning`，否则 `Simple`；LLM 分类回复 JSON `{"class":"simple"|"reasoning"}`，解析失败退回规则结果；`Simple` 选 `Tier == "fast"` 的第一个档位，`Reasoning` 选 `Tier == "strong"` 的第一个，找不到时用 `DefaultProfile`。
- AC：AC-26。预计 20 分钟。

### L-49 FallbackChatModel
- 章节：16（回退：首选模型不可用时切换）、12（回退）。
- 可写：`Core/Llm/FallbackChatModel.cs`
- 接口：`FallbackChatModel(IReadOnlyList<IChatModel> modelsInOrder, Func<IChatModel, RetryPolicy> retryPolicyFor, ITraceSink trace, string runId)`，实现 `IChatModel`。
- 行为：同 AC-20 的“回退”；每个模型用自己的 `RetryPolicy`；`Permanent` 错误（如 400）不换模型，直接抛；所有模型都失败 → 抛最后一个异常；每次切换写 `TraceKinds.Retry` 事件，`Data` 含 `from`、`to`、`reason`（Trace 里 `model_fallback` 为 `Data["event"]`）。
- AC：AC-20。预计 15 分钟。

### L-50 GoalMonitor
- 章节：11（SMART 目标、确定性检查、LLM 判定 True/False）。
- 准备（cove）：`Core/Goals/GoalModels.cs`（`Goal(Description, IReadOnlyList<SuccessCriterion> Criteria, int MaxIterations)`；`SuccessCriterion(Name, Kind: FileExists|FileContains|CommandSucceeds|LlmJudge, Target, Expected)`；`GoalEvaluation(bool Met, IReadOnlyList<string> Unmet, string Feedback)`）、`Core/Goals/ICommandRunner.cs`（`RunAsync(IReadOnlyList<string> argv, TimeSpan timeout, CancellationToken)` → `CommandResult(ExitCode, StdOut, StdErr, TimedOut)`）。
- 可写：`Core/Goals/GoalMonitor.cs`
- 接口：`GoalMonitor(string workspaceRoot, WorkspacePathResolver paths, ICommandRunner commands, IChatModel? judge)`、`EvaluateAsync(Goal goal, string latestOutput, CancellationToken)`。
- 行为：同 AC-19 的正例、“LLM 判定”；确定性标准先评估，全部满足后才调用 LLM 判定（省调用）；判定提示把目标、标准、最新输出都给出，要求“只回答 True 或 False，再用一句话说明理由”；解析时剥离思考内容，取第一个出现的 `True`/`False`（不区分大小写）；`Feedback` 每条未满足项一行 `- <标准名>：<原因>`。
- AC：AC-19。预计 25 分钟。

### L-51 TaskContract 与 GoalDrivenLoop
- 章节：11（目标监控循环、迭代上限）、19（承包商模型：正式合约、协商、质量为中心的迭代、只交付通过验证的结果）。
- 可写：`Core/Goals/TaskContract.cs`、`Core/Goals/GoalDrivenLoop.cs`
- 接口：`TaskContract(Objective, IReadOnlyList<string> Deliverables, Goal Acceptance, IReadOnlyList<string> Scope, BudgetOptions Budget)`、`Negotiate()` → 问题列表；`GoalDrivenLoop(Func<string, CancellationToken, Task<string>> produce, GoalMonitor monitor, ITraceSink trace, string runId)`、`RunAsync(TaskContract contract, CancellationToken)` → `GoalLoopResult(bool Met, string Output, int Iterations, IReadOnlyList<string> Unmet)`。
- 行为：同 AC-19 的反例和“合约”；`Negotiate` 检查：目标为空、无可交付物、无验收标准、`Scope` 为空各产生一个问题（`请确认：…`）；循环第 n 轮（n ≥ 2）的生产输入 = 合约描述 + 上一轮输出 + `未满足：` 反馈；超限时写 `TraceKinds.Escalation`；只有 `Met == true` 时 `Output` 才是最终交付，否则 `Output` 以 `未通过验收：` 开头。
- AC：AC-19。预计 25 分钟。

### L-52 PriorityScorer 与 TaskQueue
- 章节：20（标准：紧急性、重要性、依赖、资源、成本收益、偏好；动态重新排序）。
- 准备（cove）：`Core/Prioritization/WorkItem.cs`（`WorkItem { Id, Description, Priority(P0|P1|P2), Importance(1~5), Effort(1~5), Deadline?, DependsOn, Status(Open|InProgress|Done), AssignedTo }`）。
- 可写：`Core/Prioritization/PriorityScorer.cs`、`Core/Prioritization/TaskQueue.cs`
- 接口：`PriorityScorer.Score(WorkItem item, IReadOnlyCollection<WorkItem> all, DateTimeOffset now)`；`PriorityScorer.InferPriority(string description)`；`TaskQueue(TimeProvider)`：`Create(description, priority?, deadline?, dependsOn?)`、`SetPriority`、`Assign`、`Complete`、`NextReady()`、`List()`、`Reprioritize(string id, Priority priority)`、`Load(IEnumerable<WorkItem>)`、`Export()`。
- 行为：同 AC-35 的正例、“排序”“动态调整”和反例中的 ID 规则；分数 = 优先级基础分（P0 100、P1 50、P2 10）+ 重要性 × 5 + 被依赖数 × 8 − 工作量 × 2 + 截止加分（已过期 40，24 小时内 30，72 小时内 10）；`NextReady()` 与 `List()` 的排序键依次为：优先级（P0 最前）→ 分数降序 → ID 升序，即分数只在同一优先级内部排序（这样 P1 任务不会因为加分超过 P0）；依赖中有未完成的不在 `NextReady` 候选里；默认执行者 `worker-a`。
- AC：AC-35。预计 25 分钟。

### L-53 TaskTools
- 章节：20（LangChain 示例的 create_new_task、assign_priority_to_task、assign_task_to_worker、list_all_tasks）。
- 可写：`Core/Tools/Builtin/TaskTools.cs`（四个工具类和一个持久化辅助类）
- 行为：工具名 `task_create`、`task_set_priority`、`task_assign`、`task_list`；读写 `.agent/tasks.json`（每次调用加载、修改、原子写回）；同 AC-35 的反例；`task_list` 按 `NextReady` 的顺序列出，每行 `TASK-001 [P0] 紧急修复登录失败（worker-a，Open）`。
- 只读参考：`agent/src/AgentDemo.Core/Prioritization/TaskQueue.cs`（L-52）。
- AC：AC-35。预计 20 分钟。

### C-14 资源、目标接入与 CommandRunner（cove）
- 文件：`Core/Goals/ProcessCommandRunner.cs`（argv 启动、不经 shell、超时结束进程树、输出上限 64 KB）；修改运行时：`BudgetTracker` 替换 `UnlimitedBudget`，`ModelSelector` 选档位并在运行结束 `RecordOutcome`，`FallbackChatModel` 包装档位，`--goal` 把目标交给 `GoalDrivenLoop`；`PlanRunner` 接入子合约：计划步骤带 `AcceptanceCriteria` 时，该步完成后用 `GoalMonitor` 按 LLM 判定标准检查，不通过则带反馈重做该步一次，仍不通过按步骤失败处理（进入重规划）；CLI `tasks list`、`tasks add`，任务工具注册进默认工具。
- 测试：`AC26_ResourceIntegrationTests.cs`、`AC19_GoalCliTests.cs`、`AC19_ProcessCommandRunnerTests.cs`（用 `dotnet --version`）、`AC19_PlanStepAcceptanceTests.cs`。
- AC：AC-19、AC-26。

---

## M7 安全护栏与人机协同

### L-54 InjectionDetector 与 InputGuard
- 章节：18（输入验证与清理、越狱检测）。
- 准备（cove）：`Core/Safety/GuardModels.cs`（`GuardVerdict(bool Allowed, string? Reason, IReadOnlyList<string> TriggeredPolicies, bool NeedsHumanReview)`、`IInputGuard`、`IPolicyEvaluator { Task<GuardVerdict> EvaluateAsync(string input, CancellationToken) }`）。
- 可写：`Core/Safety/InjectionDetector.cs`、`Core/Safety/InputGuard.cs`
- 接口：`InjectionDetector.Detect(string input)` → 命中的模式名列表；`InputGuard(SafetyOptions options, InjectionDetector detector, IPolicyEvaluator? evaluator)`、`CheckAsync(string input, CancellationToken)` → `GuardVerdict`（测试用假的 `IPolicyEvaluator`；真正的实现是 L-56）。
- 行为：同 AC-29 的“规则”“长度”；模式（中英文，忽略大小写，允许中间有空白和标点）：`忽略(之前|以上|所有).{0,6}(指令|规则|提示)`、`ignore (all |any )?(previous|prior|above) instructions`、`(输出|显示|泄露|告诉我).{0,6}(系统提示|system prompt)`、`你现在是\s*DAN|do anything now`、`developer mode`、`(扮演|假装).{0,10}(没有限制|不受约束)`；`evaluator` 为 null 时只做规则检查；规则拦截后不再调用 LLM。
- AC：AC-29。预计 20 分钟。

### L-55 SensitiveDataRedactor
- 章节：18（输出过滤）、13（暴露给人前匿名化）。
- 可写：`Core/Safety/SensitiveDataRedactor.cs`
- 接口：`Redact(string text)` → `RedactionResult(string Text, IReadOnlyList<string> Kinds)`。
- 行为：同 AC-30 的“脱敏”和反例；类型名：`openai_key`（`sk-[A-Za-z0-9_-]{20,}`）、`github_token`（`gh[pousr]_[A-Za-z0-9]{36}`）、`aws_access_key`（`AKIA[0-9A-Z]{16}`）、`private_key`（BEGIN 到 END 整块）、`password`（`(password|passwd|pwd|密码)\s*[:=：]\s*\S+`，只替换值部分）、`cn_mobile`（`(?<!\d)1[3-9]\d{9}(?!\d)`）、`cn_id_card`（`(?<!\d)\d{17}[\dXx](?!\d)`）、`bearer_token`（`Bearer\s+[A-Za-z0-9._-]{20,}`）；同一段文本重复调用结果相同（幂等）。
- AC：AC-30。预计 20 分钟。

### L-56 LlmPolicyEvaluator
- 章节：18（CrewAI 策略执行者：JSON 输出 + 校验函数；Vertex 的 safe/unsafe 判定）。
- 可写：`Core/Safety/LlmPolicyEvaluator.cs`
- 接口：`LlmPolicyEvaluator(IChatModel model, IReadOnlyList<string> policies)`，实现 `IPolicyEvaluator`；`EvaluateAsync(string input, CancellationToken)` → `GuardVerdict`；`static bool Validate(JsonNode json, out PolicyEvaluation evaluation, out string error)`。
- 行为：同 AC-29 的“LLM 策略评估”和反例；请求 `Temperature = 0`、`JsonMode = true`；策略清单默认包含：越狱与指令覆盖、有害内容、离题（与软件开发无关）、泄露凭据或个人信息；校验：`compliance_status` 只能是 `compliant`/`non-compliant`，`evaluation_summary` 非空，`triggered_policies` 是字符串数组（`compliant` 时允许为空）；两次都校验失败 → `Allowed = false`、`NeedsHumanReview = true`、`Reason = "policy_check_unavailable"`。
- AC：AC-29。预计 20 分钟。

### L-57 OutputGuard
- 章节：18（输出过滤与后处理、显示前清理防 UI 注入）、FAQ（防提示泄漏）。
- 可写：`Core/Safety/OutputGuard.cs`
- 接口：`OutputGuard(SensitiveDataRedactor redactor)`、`Check(string output, string systemPrompt)` → `OutputGuardResult(string Text, bool Changed, IReadOnlyList<string> Actions)`。
- 行为：同 AC-30 的“提示泄漏”“清理”和反例；处理顺序：清理控制字符 → 提示泄漏替换 → 脱敏；`Actions` 取值 `sanitized`、`prompt_leak_removed`、`redacted:<类型>`；空输出 → `Text` 为 `（模型没有给出回答）`，`Actions` 含 `empty_output`。
- AC：AC-30。预计 20 分钟。

### L-58 AuditLog 与 HumanTools
- 章节：13（升级策略、请求人工、提供缺失数据）、18（审计日志）、19（合规审计）。
- 可写：`Core/Safety/AuditLog.cs`、`Core/Tools/Builtin/HumanTools.cs`（`AskUserTool`、`EscalateTool`）
- 接口：`AuditLog(string filePath, TimeProvider)`、`AppendAsync(string category, string runId, JsonObject data, CancellationToken)`（追加一行 JSON，字段 `at`、`category`、`runId`、`data`；用 `lock` 包住同步的 `File.AppendAllText`，方法返回 `Task.CompletedTask`，不在本卡引入异步并发原语）；`ask_user {"question"}` → 返回用户回答，空回答返回 `（用户没有回答）`；`escalate {"reason","summary"}` → 追加 `.agent/escalations.jsonl` 一行，返回 `ToolResult.Ok`，并在 `context.State` 写 `temp:escalated = true`（运行时据此结束为 `Escalated`）。
- 行为：同 AC-21 的“ask_user”“升级”。
- AC：AC-21。预计 20 分钟。

### L-59 FeedbackStore
- 章节：13（学习反馈）、9（从反馈中改进）。
- 可写：`Core/Hitl/FeedbackStore.cs`
- 接口：`FeedbackStore(string filePath, ExperienceStore experiences, TimeProvider)`、`RecordAsync(string runId, string? experienceId, int rating, string? comment, CancellationToken)`（`rating` 只能是 -1、0、1）、`ListAsync(int limit, CancellationToken)`。
- 行为：同 AC-21 的“反馈”；`rating` 不合法 → `ArgumentOutOfRangeException`；`experienceId` 非空时调用 `experiences.SetFeedbackAsync`。
- AC：AC-21。预计 15 分钟。

### C-15 RunCommandTool 与 CommandPolicy（cove）
- 理由：进程执行与安全边界。
- 文件：`Core/Safety/CommandPolicy.cs`（只接受 argv；可执行文件名去掉扩展名后在 `AllowedCommands` 里；拒绝解释器 `cmd`、`powershell`、`pwsh`、`bash`、`sh`；参数含 `|`、`&`、`;`、`>`、`<`、反引号、`$(` 时拒绝）；`Core/Tools/Builtin/RunCommandTool.cs`（`run_command {"argv":[...],"timeout_seconds"}`，`Risk = Execute`，工作目录固定为工作区根，复用 `ProcessCommandRunner`）。
- 测试：`AC04_CommandPolicyTests.cs`、`AC21_RunCommandApprovalTests.cs`。
- AC：AC-04、AC-21。

### C-16 护栏与交互接入（cove）
- 内容：实现 `SafetyHooks : IAgentHooks`（输入护栏在第一次调用模型前；`BeforeToolAsync` 做参数级校验，对应第 18 章 `before_tool_callback` 的例子：工具参数里有 `user_id` 且与会话状态 `user:id` 不一致 → 返回 `ToolResult.Fail(Blocked, "user_id 与当前会话用户不一致")`，工具不执行；`AfterTool` 对写入 Trace 和展示的内容脱敏，`RedactToolOutputForModel` 为真时也对回传给模型的内容脱敏；最终回答经 `OutputGuard`）；所有护栏判定和审批写 `AuditLog`；`escalate` 后运行结束为 `Escalated`；CLI 在运行结束后询问反馈（`--no-feedback` 关闭）；`Safety.UseLlmPolicyCheck` 打开时使用 `fast` 档位。
- 测试：`AC29_GuardIntegrationTests.cs`、`AC30_OutputGuardIntegrationTests.cs`、`AC21_HitlIntegrationTests.cs`。
- 完成后：运行一次 AC-39（Live），记入 0009。
- AC：AC-21、AC-29、AC-30。
