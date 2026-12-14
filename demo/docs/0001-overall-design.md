# 0001 总体设计：按《智能体设计模式》扩展 AgentDemo

> 迁移说明（2026-12-14）：示例项目已移到独立仓库 [`liuzhixin405/agent-csharp`](https://github.com/liuzhixin405/agent-csharp)。下文中的 `agent/...` 指该仓库中的对应路径（`agent/X` → `X`），历史命令和记录按当时的位置保留。

- 状态：已实施（2026-12-13 全部里程碑完成并通过验收，实测结果见“验证”一节和 0009）
- 日期：2026-12-11（创建），2026-12-13（按实现更新第 6 节、“影响范围”和“验证”）
- 关联：0002（分工与权限边界）、0003（逐章模式映射）、0004（验收标准）、0005~0007（任务卡）、0008（暂缓项）、0009（执行记录）
- 输入：`D:/pdf/agent/jsonl/智能体设计模式.sections.jsonl`（333 节，307 页，正文约 27 万字，另有约 7.4 万字符代码示例，已全文通读）

## 背景

`demo/agent` 是 cove-lite 生成的 .NET 8 示例 agent（AgentDemo），上一次提交已经加了规划、路由、反思和护栏的雏形。用户的目标是：按《智能体设计模式》一书，把它扩展成覆盖全书模式的完整 agent，代码由本机小模型 cove-lite 实现，cove 负责设计、准备、审查和集成，双方分工明确、不越权。

本文是总体设计：现状、目标、范围、架构、核心契约、配置和关键决策。分工规则见 0002，逐章落地细节见 0003，验收标准见 0004，任务卡见 0005~0007。

## 现状与问题

基线：2026-12-11 在 `demo/agent` 运行 `dotnet test`，68 个测试全部通过。

| 编号 | 事实 | 证据 |
|---|---|---|
| P1 | 工具执行结果不回传给模型。每轮提示词只拼系统提示、任务、计划、路由和记忆；记忆里存的是动作 JSON，不是执行结果。模型看不到观察，ReAct 循环不成立 | `agent/src/AgentDemo.Cli/Program.cs:158-169`；`agent/src/AgentDemo.Core/Engine/AgentLoop.cs:199` |
| P2 | 系统提示让模型用 `search`/`replace` 编辑，但解析器只认 `start`/`end`/`after` 行号模式，按提示写出的编辑动作必然失败 | `agent/src/AgentDemo.Cli/Program.cs:197`；`agent/src/AgentDemo.Core/Parser/ActionParser.cs:48-67` |
| P3 | 计划只有一个步骤（任务原文），任何一个动作成功就把当前步骤标为完成，计划起不到分解作用 | `agent/src/AgentDemo.Core/Engine/AgentLoop.cs:83`、`:210-211` |
| P4 | 路由器没有注册任何规则，永远返回 `default` | `agent/src/AgentDemo.Core/Engine/AgentLoop.cs:51`；`agent/src/AgentDemo.Core/Engine/Router.cs:28` |
| P5 | 反思结果在成功路径上不用；失败路径只是 `continue`，反馈不进入下一次提示 | `agent/src/AgentDemo.Core/Engine/AgentLoop.cs:204-205`、`:227-231` |
| P6 | 路径护栏只检查 `..` 和 `/` 开头，`C:\Windows\win.ini` 这类绝对路径能通过；工具直接用相对进程当前目录的路径读写，不经过工作区根目录 | `agent/src/AgentDemo.Core/Engine/Guardrails.cs:72`；`agent/src/AgentDemo.Core/Tools/ReadTool.cs:25`、`WriteTool.cs:25-29` |
| P7 | 模型回复带 ```json 围栏或前后有说明文字时，解析直接失败 | `agent/src/AgentDemo.Core/Parser/ActionParser.cs:29` |
| P8 | 可用性检查发起一次完整生成；上下文窗口返回 null；配置默认 128000，而本机服务实际 `n_ctx` 为 65536 | `agent/src/AgentDemo.Core/Services/ModelService.cs:77-88`、`:95-100`；`agent/src/AgentDemo.Core/Models/AgentConfig.cs:30`；实测 `GET http://localhost:8080/props` 的 `default_generation_settings.n_ctx` |
| P9 | 模型调用经 Semantic Kernel 只取回文本，拿不到原生 `tool_calls`、`reasoning_content` 和 `usage` | `agent/src/AgentDemo.Core/Services/ModelService.cs:53-58` |
| P10 | 记忆只在进程内存里，没有会话、状态作用域和长期记忆 | `agent/src/AgentDemo.Core/Engine/Memory.cs` 全文 |
| P11 | 书中第 3、7~11、13~16、19~21 章及附录 A、C、E、G 的模式在代码里没有对应实现 | 对照 `repo_map`（36 个 C# 文件）与 0003 |

本机模型服务实测（2026-12-11，对正在运行的 llama-server 发请求，没有重启）：

| 编号 | 事实 | 证据 |
|---|---|---|
| E1 | 带 `tools` 字段的请求返回 `finish_reason: "tool_calls"` 和 `message.tool_calls[].function.arguments`（JSON 字符串），即原生函数调用可用 | `POST /v1/chat/completions` 实测 |
| E2 | 返回里有 `reasoning_content`（思考内容）、`usage.prompt_tokens/completion_tokens/total_tokens` 和 `timings` | 同上 |
| E3 | `total_slots` 为 1：并发请求在服务端排队，并行只省客户端等待，不提升吞吐 | `GET /props` |
| E4 | `/v1/embeddings` 返回 501（服务没开 `--embeddings`） | `POST /v1/embeddings` 实测 |
| E5 | 模型别名 `qwen4-35b-a3b`，`n_ctx` 65536 | `GET /v1/models` 的 `data[0].meta.n_ctx` |

## 目标

1. **全书覆盖**：21 章模式、附录 A（提示技术）、C（框架概念）、E（CLI 体验）、G（编码角色）、FAQ 要点都有可运行的实现，每个都有验收测试（0004）。附录 B、D 及书中依赖云服务的部分按 0008 暂缓，说明理由。
2. **ReAct 内核正确**：观察回传、原生函数调用为主、JSON 动作协议兼容，修掉 P1~P9。
3. **安全默认**：工作区沙箱、命令白名单、写和执行默认需要人工批准、密钥脱敏、审计日志。
4. **可离线验证**：所有验收测试默认用脚本化假模型，一条命令跑完，不依赖本机模型；另有少量 `Live` 类测试对真实 llama.cpp 做冒烟。
5. **分工可执行**：每个实现单元都能作为 cove-lite 任务一次完成（≤ 2 个文件、≤ 200 行），行为用 cove 预先写好的测试固定。
6. **代码易懂**：按 readable-code 标准写，命名完整、每个模块对应书中一章、公开成员有 XML 注释。

## 范围

做：

- 在现有 `demo/agent` 上扩展，不新建解决方案；目录按模式分（见“目录结构”）。
- 只接本机 llama.cpp 的 OpenAI 兼容接口，沿用现有配置；配置里可以定义多个“模型档位”，指向同一服务、参数不同（资源感知章节需要）。
- MCP 客户端（stdio，同时支持 2026-07-28 新版和 2025-11-25 旧版握手）、MCP 服务端模式（stdio，把本 agent 的工具暴露出去）。
- A2A v1.0 的 JSON-RPC 绑定：服务端（Agent Card、SendMessage、GetTask、ListTasks、CancelTask）和客户端。
- 评估：离线评估集、轨迹匹配、文本相似度、LLM 评审、报告和基线对比。

不做（理由见 0008）：

- GUI、浏览器和多模态操控（附录 B）；无代码平台（附录 D）。
- 模型训练（PPO、DPO）和 SICA 式“自我修改源码”。
- MCP Streamable HTTP 传输、A2A 的 SSE 流式、推送通知、gRPC 和 REST 绑定。
- 新增 NuGet 依赖（全部用 BCL：`System.Text.Json`、`HttpClient`、`HttpListener`、`Process`）。

## 调研与参考

1. 书：每章要点和落地方式见 0003。书中 A2A 方法名（`sendTask`、`tasks/send`、`tasks/sendSubscribe`）是旧版，本设计按现行规范实现。
2. MCP 规范（2026-12-11 查官方站点 modelcontextprotocol.io）：
   - 最新版本 `2026-07-28`：取消 `initialize` 握手，每个请求在 `params._meta` 里带 `io.modelcontextprotocol/protocolVersion`（必填）、`io.modelcontextprotocol/clientCapabilities`（必填）、`io.modelcontextprotocol/clientInfo`（建议）；新增 `server/discover`，结果含 `resultType`、`supportedVersions`、`capabilities`、`ttlMs`、`cacheScope`；所有结果带 `resultType`，旧版服务器没有这个字段时按 `"complete"` 处理；版本不支持时返回 `-32022`，`data.supported` 列出可用版本。
   - stdio 兼容旧版：先发 `server/discover` 探测。返回 DiscoverResult 说明是新版；返回可识别的新版错误（如 `-32022`），就换成对方支持的版本重试，不回退；返回其他错误或超时，就当作旧版，改走 `initialize` 握手。回退不能只认某一个错误码。
   - 旧版 `2025-11-25` 握手：`initialize`（params：`protocolVersion`、`capabilities`、`clientInfo{name,version}`）→ 结果（`protocolVersion`、`capabilities`、`serverInfo`、`instructions?`）→ 发通知 `notifications/initialized`。
   - stdio 分帧：按换行分隔，单条消息内不得有换行；服务器 stdout 只能写 MCP 消息，日志写 stderr；关闭顺序：关 stdin → 等进程退出 → 超时就强制结束。
   - 工具：`tools/list`（`cursor`/`nextCursor` 分页；Tool 字段 `name`、`title?`、`description?`、`inputSchema`、`outputSchema?`、`annotations?`）；`tools/call`（params `name`、`arguments`；结果 `content[]`、`structuredContent?`、`isError`）。工具执行错误用 `isError: true` 表示，协议错误用 JSON-RPC error 表示。
3. A2A 规范（2026-12-11 查 a2a-protocol.org/latest，版本 1.0）：
   - Agent Card 路径 `/.well-known/agent-card.json`；必填字段 `name`、`description`、`supportedInterfaces[]{url, protocolBinding, protocolVersion}`、`version`、`capabilities`、`defaultInputModes`、`defaultOutputModes`、`skills[]{id,name,description,tags}`。
   - JSON-RPC 方法名用帕斯卡命名：`SendMessage`、`SendStreamingMessage`、`GetTask`、`ListTasks`、`CancelTask`、`SubscribeToTask`、`GetExtendedAgentCard`。
   - 字段用 camelCase；枚举值用 `TASK_STATE_SUBMITTED/WORKING/COMPLETED/FAILED/CANCELED/INPUT_REQUIRED/REJECTED/AUTH_REQUIRED`、`ROLE_USER/ROLE_AGENT`；Part 是 `text`/`raw`/`url`/`data` 四选一，外加 `metadata`、`filename`、`mediaType`；SendMessage 结果是 `{"task": {...}}` 或 `{"message": {...}}`。
   - SendMessage 默认阻塞，直到任务到达终止状态或中断状态；`configuration.returnImmediately: true` 时立即返回。
   - 请求头 `A2A-Version`，空值按 `0.3` 处理；不支持的版本返回 `VersionNotSupportedError`（-32009）。错误码：-32001 TaskNotFound、-32002 TaskNotCancelable、-32003 PushNotificationNotSupported、-32004 UnsupportedOperation、-32005 ContentTypeNotSupported、-32006 InvalidAgentResponse、-32007 ExtendedAgentCardNotConfigured、-32008 ExtensionSupportRequired、-32009 VersionNotSupported，加上 JSON-RPC 标准码 -32700/-32600/-32601/-32602/-32603。
4. 本机 llama.cpp：见上表 E1~E5。关闭思考的请求参数（如 `chat_template_kwargs`）没有实测，用到前由 cove 在 C-03 里实测确认（0008 记录）。
5. cove-lite 能力边界：见 0002 第 1 节（来源：delegate-to-cove-lite 技能及其 capabilities.md，2026-12-09 版本）。

## 方案

### 1. 架构

```
CLI（AgentDemo.Cli）  run / chat / plan / research / explore / team / eval / review / kb / memory / tasks / mcp / a2a
        │
        ▼
编排层  Workflows：PromptChain · GraphWorkflow · ParallelRunner · DeepResearch · Exploration · CodeReview
        Agents：LlmAgent · Sequential · Parallel · Loop · Supervisor · Debate · AgentAsTool · RemoteAgent(A2A)
        │
        ▼
内核    AgentRuntime（ReAct 回合循环）
          ├─ 动作协议：原生 tool_calls ｜ JSON 动作（兼容）
          ├─ 钩子：BeforeModel / AfterModel / BeforeTool / AfterTool
          ├─ ToolExecutor：参数校验 → 护栏 → 审批 → 检查点 → 执行（只读工具可并行）→ 观察回传
          ├─ 韧性：错误分类 · 重试退避 · 模型回退 · 失败调用登记 · 看门狗
          ├─ 资源：预算跟踪 · 模型档位选择 · 上下文修剪
          └─ 目标：GoalMonitor · Planner（计划/审批/重规划）· Reflection
        │
        ▼
能力层  Tools（内置 + MCP 适配）· Memory（会话/状态/长期记忆/经验）· RAG（分块/BM25/向量/混合）
        Safety（输入/输出护栏、脱敏、策略评估、审批策略、命令策略、审计）· Prioritization · Evaluation
        │
        ▼
基础层  Llm（IChatModel：LlamaCppChatModel / FallbackChatModel / 测试用 ScriptedChatModel）
        Observability（Trace JSONL、指标）· Configuration · Protocols（JSON-RPC、MCP、A2A）
```

### 2. 目录结构

下文路径缩写：`Core/` = `agent/src/AgentDemo.Core/`，`Cli/` = `agent/src/AgentDemo.Cli/`，`Tests/` = `agent/tests/AgentDemo.Tests/`。写给 cove-lite 的提示词里一律展开成完整路径（0002 第 4 节）。

| 目录 | 命名空间 | 对应章节 | 内容 |
|---|---|---|---|
| `Core/Llm/` | `AgentDemo.Core.Llm` | 5、16、17 | 聊天契约、`LlamaCppChatModel`、`FallbackChatModel`、思考内容处理 |
| `Core/Tools/`（已有）、`Core/Tools/Builtin/` | `AgentDemo.Core.Tools` | 5、10 | 新工具契约、注册表、参数校验、路径沙箱、旧工具适配、内置工具 |
| `Core/Prompts/` | `AgentDemo.Core.Prompts` | 1、附录 A | 模板、提示库、系统提示构建、JSON 提取、结构化输出 |
| `Core/Runtime/` | `AgentDemo.Core.Runtime` | 5、12、17 | `AgentRuntime`、`ToolExecutor`、动作协议、看门狗、运行模型 |
| `Core/Routing/` | `AgentDemo.Core.Routing` | 2 | 规则、LLM、组合路由 |
| `Core/Chains/` | `AgentDemo.Core.Chains` | 1 | 提示词链 |
| `Core/Reflection/` | `AgentDemo.Core.Reflection` | 4 | 反思循环、评审者 |
| `Core/Planning/` | `AgentDemo.Core.Planning` | 6 | 计划模型、解析、LLM 规划器 |
| `Core/Resilience/` | `AgentDemo.Core.Resilience` | 12 | 错误分类、重试、失败登记、文件检查点 |
| `Core/Memory/` | `AgentDemo.Core.Memory` | 8 | 会话、状态作用域、长期记忆、记忆提取、项目说明、上下文修剪 |
| `Core/Learning/` | `AgentDemo.Core.Learning` | 9 | 经验库 |
| `Core/Agents/` | `AgentDemo.Core.Agents` | 7 | 智能体契约和各组合器 |
| `Core/Workflows/` | `AgentDemo.Core.Workflows` | 3、附录 C | 并行执行器、图工作流 |
| `Core/Rag/` | `AgentDemo.Core.Rag` | 14 | 分块、BM25、向量、混合检索、知识库、Agentic 检索 |
| `Core/Text/` | `AgentDemo.Core.Text` | 8、14、19 | 中英文分词（多个模块共用） |
| `Core/Reasoning/` | `AgentDemo.Core.Reasoning` | 17 | 自一致性、后退提示、思维树、深度研究 |
| `Core/Resources/` | `AgentDemo.Core.Resources` | 16 | 预算、复杂度分类、模型选择 |
| `Core/Goals/` | `AgentDemo.Core.Goals` | 11、19 | 目标、监控、任务合约 |
| `Core/Prioritization/` | `AgentDemo.Core.Prioritization` | 20 | 优先级评分、任务队列 |
| `Core/Safety/` | `AgentDemo.Core.Safety` | 13、18 | 护栏、脱敏、策略评估、审批策略、命令策略、审计 |
| `Core/Hitl/` | `AgentDemo.Core.Hitl` | 13 | 用户交互契约、反馈 |
| `Core/Observability/` | `AgentDemo.Core.Observability` | 19 | Trace、指标 |
| `Core/Evaluation/` | `AgentDemo.Core.Evaluation` | 19 | 评估集、指标、轨迹匹配、LLM 评审、运行器、报告 |
| `Core/Protocols/` | `AgentDemo.Core.Protocols` | 10、15 | 换行分帧 JSON-RPC 连接 |
| `Core/Mcp/` | `AgentDemo.Core.Mcp` | 10 | MCP 模型、客户端、工具适配、服务端 |
| `Core/A2a/` | `AgentDemo.Core.A2a` | 15 | A2A 模型、任务存储、Agent Card、服务端、客户端、远程智能体 |
| `Core/Exploration/` | `AgentDemo.Core.Exploration` | 21 | 想法评审、Elo 排名、去重、探索工作流 |
| `Core/Coding/` | `AgentDemo.Core.Coding` | 附录 G | 代码审查工作流 |
| `Core/Configuration/` | `AgentDemo.Core.Configuration` | — | 全部配置项 |
| `agent/prompts/` | — | 附录 A、G | 提示词和角色文件（`*.md`，随程序复制到输出目录） |
| `agent/evals/` | — | 19 | 示例评估集 |
| `Tests/TestSupport/` | `AgentDemo.Tests.TestSupport` | — | 假模型、临时工作区、记录型 Trace、假用户交互 |
| `Tests/Acceptance/` | `AgentDemo.Tests.Acceptance` | — | 验收测试，每个类对应一条 AC |

已有的 `Core/Engine/`（`AgentLoop`、`Planner`、`Reflector`、`Router`、`Guardrails`、`Memory`、`ContextManager`）在 M10 收尾时由 cove 迁移或删除（决策 D3）。在此之前，新旧同名类型并存于不同命名空间（如 `AgentDemo.Core.Planning.PlanStep` 与 `AgentDemo.Core.Models.PlanStep`、`AgentDemo.Core.Reflection.ReflectionResult` 与 `AgentDemo.Core.Engine.ReflectionResult`）：同一个文件不要同时 `using` 新旧两个命名空间。A2A 的类型一律带 `A2a` 前缀（如 `A2aTaskStatus`、`A2aTaskState`），避免与隐式引入的 `System.Threading.Tasks.TaskStatus` 冲突。

### 3. 核心契约

以下签名由 cove 在 C-02 写成代码（带 XML 注释），之后的任务卡都依赖它们。cove-lite 不得修改这些契约文件；确实需要改时，由 cove 改并在 0009 记录。

```csharp
// Core/Llm/ChatContracts.cs
public enum ChatRole { System, User, Assistant, Tool }

public sealed record ToolCall(string Id, string Name, string ArgumentsJson);

public sealed record ChatMessage(ChatRole Role, string Content)
{
    public IReadOnlyList<ToolCall> ToolCalls { get; init; } = [];
    public string? ToolCallId { get; init; }            // Role == Tool 时必填
    public static ChatMessage System(string content);
    public static ChatMessage User(string content);
    public static ChatMessage Assistant(string content, IReadOnlyList<ToolCall>? toolCalls = null);
    public static ChatMessage ToolResult(string toolCallId, string content);
}

public sealed record ToolSpec(string Name, string Description, JsonObject ParametersSchema);

public sealed record ChatRequest
{
    public required IReadOnlyList<ChatMessage> Messages { get; init; }
    public IReadOnlyList<ToolSpec> Tools { get; init; } = [];
    public double? Temperature { get; init; }
    public int? MaxTokens { get; init; }
    public bool JsonMode { get; init; }                 // 映射为 response_format: {"type":"json_object"}
    public string? ProfileName { get; init; }           // 选用的模型档位；null 表示默认档位
}

public sealed record TokenUsage(int PromptTokens, int CompletionTokens)
{
    public static TokenUsage Zero { get; }
    public int TotalTokens { get; }
    public TokenUsage Add(TokenUsage other);
}

public sealed record ChatResponse
{
    public string Content { get; init; } = "";
    public string? ReasoningContent { get; init; }
    public IReadOnlyList<ToolCall> ToolCalls { get; init; } = [];
    public string FinishReason { get; init; } = "stop";
    public TokenUsage Usage { get; init; } = TokenUsage.Zero;
    public TimeSpan Latency { get; init; }
    public string ModelName { get; init; } = "";
}

// Core/Llm/IChatModel.cs
public interface IChatModel
{
    string Name { get; }
    Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken cancellationToken);
}

// Core/Llm/ModelCallException.cs：HTTP 状态码、是否超时、是否连接失败，供错误分类使用
public sealed class ModelCallException : Exception
{
    public ModelCallException(string message, int? statusCode = null, bool isTimeout = false,
                              bool isConnectionFailure = false, Exception? innerException = null);
    public int? StatusCode { get; }
    public bool IsTimeout { get; }
    public bool IsConnectionFailure { get; }
}

// Core/Tools/IAgentTool.cs
public enum ToolRisk { ReadOnly, Write, Execute, External }

public interface IAgentTool
{
    string Name { get; }                 // 只含 [a-z0-9_]，长度 ≤ 64
    string Description { get; }
    JsonObject ParametersSchema { get; } // JSON Schema 子集：type/properties/required/enum/description/items
    ToolRisk Risk { get; }
    Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken);
}

// Core/Tools/ToolResult.cs
public enum ToolErrorKind { None, InvalidArguments, NotFound, PermissionDenied, DeniedByUser, Blocked, Transient, Failed }

public sealed record ToolResult
{
    public bool Success { get; init; }
    public string Output { get; init; } = "";
    public string? Error { get; init; }
    public ToolErrorKind ErrorKind { get; init; }
    public IReadOnlyList<string> AffectedFiles { get; init; } = [];
    public static ToolResult Ok(string output, IReadOnlyList<string>? affectedFiles = null);
    public static ToolResult Fail(ToolErrorKind kind, string error);
    public string ToObservation();      // 回传给模型的文本：成功给 Output，失败给 "ERROR(kind): error"
}

// Core/Tools/ToolContext.cs
public sealed class ToolContext
{
    public required string WorkspaceRoot { get; init; }
    public required WorkspacePathResolver Paths { get; init; }
    public required string RunId { get; init; }
    public required SharedState State { get; init; }
    public required IUserInteraction User { get; init; }
    public required ITraceSink Trace { get; init; }
    public string DataDirectory => Path.Combine(WorkspaceRoot, ".agent");
}

// Core/Agents/IAgent.cs 等
public interface IAgent
{
    string Name { get; }
    string Description { get; }
    Task<AgentOutcome> RunAsync(AgentContext context, CancellationToken cancellationToken);
}

public sealed class AgentContext
{
    public required string Input { get; init; }
    public required SharedState State { get; init; }
    public required ITraceSink Trace { get; init; }
    public int Depth { get; init; }                  // 嵌套深度，超过 AgentsOptions.MaxDepth 拒绝执行
    public AgentContext WithInput(string input);     // 同一状态、同一 Trace，深度 +1
}

public sealed record AgentOutcome(bool Success, string Output)
{
    public bool Escalate { get; init; }              // LoopAgent 据此提前结束
    public string? Error { get; init; }
    public TokenUsage Usage { get; init; } = TokenUsage.Zero;
}

public sealed class SharedState                      // 线程安全，基于 ConcurrentDictionary<string, string>
{
    public string? Get(string key);
    public void Set(string key, string value);
    public bool Remove(string key);
    public IReadOnlyDictionary<string, string> Snapshot();
}

// Core/Hitl/IUserInteraction.cs
public enum ApprovalAnswer { Allow, Deny, AllowAlways }
public sealed record ApprovalRequest(string ToolName, ToolRisk Risk, string Summary, string ArgumentsJson);

public interface IUserInteraction
{
    Task<ApprovalAnswer> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken);
    Task<string> AskAsync(string question, CancellationToken cancellationToken);
    void Notify(string message);
}

// Core/Observability/TraceEvent.cs、ITraceSink.cs
public sealed record TraceEvent(DateTimeOffset Timestamp, string RunId, string Agent, string Kind, JsonObject Data);
public static class TraceKinds   // 字符串常量
{   // run_start, run_end, model_call, tool_call, tool_result, guard_decision, approval, plan, route,
    // reflection, budget, retry, error, memory, escalation
    // 细分事件不新增 Kind，写在 Data["event"] 里，例如 plan 事件的 "plan_fallback"、retry 事件的 "model_fallback"
}
public interface ITraceSink { void Write(TraceEvent traceEvent); }
```

运行时契约（C-05 写入 `Core/Runtime/RunModels.cs`）：

```csharp
public enum ActionProtocolKind { NativeToolCalls, JsonAction }
public enum RunStatus { Completed, Failed, BudgetExceeded, Escalated, Cancelled, StoppedByWatchdog, Blocked }

public sealed record RunRequest
{
    public required string Task { get; init; }
    public string SessionId { get; init; } = "default";
    public string UserId { get; init; } = "local";
    public IReadOnlyList<string>? AllowedTools { get; init; }   // 最小权限：null 表示全部
    public string? SystemPromptOverride { get; init; }           // 子智能体的角色提示
    public IReadOnlyList<ChatMessage> PriorMessages { get; init; } = [];
}

public sealed record ToolCallRecord(string Name, string ArgumentsJson, bool Success, string ObservationPreview, TimeSpan Duration);

public sealed record RunResult
{
    public required RunStatus Status { get; init; }
    public string FinalAnswer { get; init; } = "";
    public string? StopReason { get; init; }
    public IReadOnlyList<ToolCallRecord> Trajectory { get; init; } = [];
    public TokenUsage Usage { get; init; } = TokenUsage.Zero;
    public int Turns { get; init; }
    public IReadOnlyList<ChatMessage> Messages { get; init; } = [];
}

public interface IAgentHooks
{
    Task<ChatRequest> BeforeModelAsync(ChatRequest request, CancellationToken cancellationToken);
    Task AfterModelAsync(ChatResponse response, CancellationToken cancellationToken);
    Task<ToolResult?> BeforeToolAsync(ToolCall call, ToolContext context, CancellationToken cancellationToken); // 非 null 表示拦截
    Task<ToolResult> AfterToolAsync(ToolCall call, ToolResult result, CancellationToken cancellationToken);
}

public interface IRunBudget   // M2 先用 UnlimitedBudget，M6 由 BudgetTracker 实现
{
    void RecordModelCall(TokenUsage usage);
    void RecordToolCall();
    BudgetStatus Check();     // BudgetStatus(bool Exceeded, string? Reason)
}
```

### 4. 一次运行的流程（AgentRuntime）

1. 输入护栏（`InputGuard`）：不通过则返回 `Blocked`，写审计。
2. 组装消息：`SystemPromptBuilder`（角色目标、工具规格或 JSON 动作目录、约束、流程指引、示例轨迹）+ 项目说明（`AGENT.md`）+ 召回的长期记忆 + 相似经验 + 会话历史 + 任务。
3. 回合循环（最多 `Runtime.MaxTurns` 回合），每回合：
   1. 预算检查，超出则返回 `BudgetExceeded`，附已有的部分结果。
   2. 上下文修剪（`ContextWindowPolicy`），超阈值时摘要旧回合。
   3. 选择模型档位（`ModelSelector`），`BeforeModel` 钩子，调用模型（`RetryPolicy` 包裹，可回退到备用档位），`AfterModel` 钩子，记录用量和 Trace。
   4. 解析动作：原生协议取 `tool_calls`；JSON 协议用 `JsonActionProtocol` 解析文本。解析失败时把错误作为观察回传；连续 3 次失败，返回 `Failed`，原因 `parse_failures`。
   5. 没有工具调用（或调用了 `finish`）：输出护栏 → 可选目标检查和反思 → 返回 `Completed`。
   6. 有工具调用：`ToolExecutor` 逐个处理——参数校验 → 失败调用登记检查 → `BeforeTool` 钩子（护栏、沙箱、命令策略）→ 审批 → 写类工具先建检查点 → 执行（同一回合里连续的只读调用最多 `MaxParallelReadOnlyTools` 个并行）→ `AfterTool` 钩子（脱敏）→ 把结果作为 `Tool` 消息回传（JSON 协议下作为 `User` 消息“观察：…”）。
   7. 看门狗：相同调用（工具名 + 规范化参数）出现 3 次，注入警告；出现 5 次或连续 6 回合没有新的成功调用，返回 `StoppedByWatchdog`。
4. 结束：写 `run_end` Trace、指标、经验；会话事件追加持久化；`chat` 模式下提取记忆。

### 5. 配置

`Cli/appsettings.json` 扩展为以下结构（C-02 写 POCO `Core/Configuration/AgentDemoOptions.cs` 并给默认值；原有 `Agent` 节的字段和含义不变，`Agent.BaseUrl`/`ModelName`/`ApiKey` 在 `Models.Profiles` 为空时用来生成默认档位）：

```json
{
  "Agent": { "BaseUrl": "http://localhost:8080/v1", "ModelName": "qwen4-35b-a3b", "MaxSteps": 50, "MaxActionsPerStep": 10, "ModelTimeoutSeconds": 120, "Verbose": false, "ApiKey": null },
  "Models": {
    "DefaultProfile": "strong",
    "Profiles": [
      { "Name": "strong", "BaseUrl": "http://localhost:8080/v1", "Model": "qwen4-35b-a3b", "Tier": "strong", "MaxTokens": 4096, "Temperature": 0.2, "CostPer1kTokens": 0 },
      { "Name": "fast", "BaseUrl": "http://localhost:8080/v1", "Model": "qwen4-35b-a3b", "Tier": "fast", "MaxTokens": 1024, "Temperature": 0.2, "CostPer1kTokens": 0 }
    ],
    "FallbackOrder": ["strong", "fast"]
  },
  "Runtime": { "ActionProtocol": "NativeToolCalls", "MaxTurns": 30, "MaxParallelReadOnlyTools": 4, "ReasoningMode": "React", "ContextWindowTokens": 0, "CompressionThreshold": 0.8, "MaxReplans": 2, "RollbackOnFailure": false, "ReflectFinalAnswer": false, "MaxReflectionIterations": 2 },
  "Routing": { "FallbackRoute": "clarify", "UseLlmRouter": true, "Rules": [ { "Pattern": "创建|新建|create", "Route": "write" } ] },
  "Budget": { "MaxTotalTokens": 400000, "MaxToolCalls": 80, "MaxWallClockSeconds": 3600, "MaxCostUnits": 0 },
  "Approval": { "DefaultForWrite": "Ask", "DefaultForExecute": "Ask", "DefaultForExternal": "Ask", "Rules": [ { "Tool": "read_file", "Decision": "Allow" } ] },
  "Safety": { "MaxInputCharacters": 20000, "UseLlmPolicyCheck": false, "RedactToolOutputForModel": false, "AllowedCommands": ["dotnet", "git"], "CommandTimeoutSeconds": 120 },
  "Memory": { "DataDirectoryName": ".agent", "ProjectInstructionFiles": ["AGENT.md", "AGENTS.md"], "MaxRecalledMemories": 5, "MaxExperienceExamples": 2 },
  "Rag": { "SourceDirectories": ["docs"], "Extensions": [".md", ".txt", ".cs"], "ChunkSize": 800, "ChunkOverlap": 100, "UseEmbeddings": false, "TopK": 5 },
  "Agents": { "MaxDepth": 3, "MaxDelegations": 8 },
  "Mcp": { "Servers": { } },
  "A2a": { "ListenPrefix": "http://localhost:8765/", "ApiKey": "", "RemoteAgents": [ ] },
  "Eval": { "RegressionThreshold": 0.05 }
}
```

`ContextWindowTokens` 为 0 表示不压缩旧消息（不会从服务端读取窗口大小；2026-12-13 按代码更正）。`MaxCostUnits` 为 0 表示不限。

### 6. 运行时数据

全部写在目标工作区的数据目录下，目录名由 `Memory.DataDirectoryName` 配置，默认 `.agent`（C-01 把 `.agent/` 加进 `agent/.gitignore`）。下表按实现核对（2026-12-13），与最初设计不同的路径在“说明”列注明：

| 路径 | 内容 | 写入者 | 说明 |
|---|---|---|---|
| `.agent/sessions/<app>/<userId>/<sessionId>.json` | 会话事件和会话级状态 | JsonFileSessionService | 原设计 `sessions/<sessionId>.json` 不区分应用和用户，会重名（0009 第 3 节 L-22～L-30） |
| `.agent/state/users/<app>/<userId>.json`、`.agent/state/app/<app>.json` | `user:`、`app:` 作用域状态 | 同上 | 同上 |
| `.agent/memory.json` | 长期记忆（语义/情景/程序），每个用户的命名空间是 `[userId, "memories"]` | JsonMemoryStore | 原设计 `memory/memories.json` |
| `.agent/experiences.json` | 经验记录 | ExperienceStore | 原设计 `learning/experiences.json` |
| `.agent/traces/<runId>.jsonl` | Trace 事件，每次运行一个文件；模型回退的事件在 `model-fallback.jsonl` | PerRunJsonlTraceSink | |
| `.agent/checkpoints/<runId>/`（含 `manifest.json`） | 写文件前的备份 | FileCheckpoint | 原设计 `backups/<runId>/` |
| `.agent/index.json` | 知识库索引 | KnowledgeBase | 原设计 `kb/index.json` |
| `.agent/tasks.json` | 优先级任务队列 | TaskTools | |
| `.agent/audit.jsonl`、`.agent/escalations.jsonl`、`.agent/feedback.jsonl` | 审计、升级、反馈 | AuditLog、EscalateTool、FeedbackStore | |
| `.agent/eval/report-<时间>.json` | 评估报告（`--report` 可改） | EvalCommand、EvalReportWriter | 原设计 `evals/<时间>.json` |
| `.agent/exploration/exploration-<时间>.json` | 探索结果（`--output` 可改） | ExploreCommand、ExplorationWorkflow | |

`research` 的报告默认写到工作区根目录的 `report.md`（`--output` 可改；文件已存在时要用户批准才覆盖，`--auto-approve` 直接覆盖），不在数据目录里（AC-38）。

### 7. 命令行

保留旧用法：不带命令启动时等同于 `chat`（逐行输入任务）。

| 命令 | 作用 | 章节 |
|---|---|---|
| `run "<任务>" [--workspace d] [--protocol native\|json] [--reasoning react\|cot\|self-consistency\|tot] [--plan] [--route] [--reflect] [--goal "<标准>"] [--user 名字] [--no-feedback] [--auto-approve] [--model-script f]` | 单次任务 | 1~6、11~13、16~18 |
| `chat [--session id]` | 多轮会话，跨会话记忆 | 8 |
| `plan "<任务>"` | 只生成并显示计划，请用户批准（`--auto-approve` 直接批准），不执行；执行用 `run --plan`（计划不保存，会重新生成）。不支持修改计划 | 6 |
| `research "<问题>" [--rounds n] [--output 文件]` | 深度研究工作流：研究员多轮检索知识库、撰写者写带引用的报告、评审员审一遍，报告写入 `report.md`，并存一条情景记忆 | 6、14、17 |
| `team <team.json> "<任务>"` | 按团队定义运行多智能体 | 7 |
| `explore "<问题>" [--rounds n] [--ideas n]` | 探索与发现 | 21 |
| `eval <evalset.json> [--case 编号]（可重复） [--baseline r.json] [--report 文件] [--live]` | 评估 | 19 |
| `review [--diff-file f]` | 对 git diff 做代码审查 | 附录 G |
| `kb index` / `kb search "<q>"` | 知识库 | 14 |
| `memory list` / `memory search "<q>"` / `memory delete <键>` | 长期记忆 | 8 |
| `tasks list` / `tasks add "<描述>"` | 优先级任务 | 20 |
| `mcp list` / `mcp serve` | MCP 客户端检查 / 作为 MCP 服务端运行（只暴露只读工具，且不含 `ask_user`、`escalate`、`recall_memory`、`exit_loop`） | 10 |
| `a2a serve` / `a2a card <地址>` / `a2a send <地址> "<文本>"` | A2A 服务端（只给远程调用方本智能体自己的只读工具，与 `mcp serve` 相同；`a2a` 命令不启动配置里的 MCP 服务器和远程智能体）、读卡片、客户端 | 15 |

`--model-script f`：用 JSON 文件里预先写好的模型回复回放（离线评估和端到端测试用，0004 AC-38）。

## 影响范围

- 新增约 120 个 C# 文件（生产约 95 个，测试约 25 个），修改 `Cli/Program.cs`、`Cli/appsettings.json`、两个 csproj（测试项目引用 CLI 项目、复制 `agent/prompts/` 到输出目录）、`agent/.gitignore`、`agent/README.md`、`demo/README.md`。
- 删除（M10，cove 做）：`Core/Engine/AgentLoop.cs` 及其测试、`Engine/Planner.cs`、`Engine/Reflector.cs`、`Engine/Router.cs`，移除 Semantic Kernel 包引用（决策 D3、D4）。实际做法：`ModelService` 没有改写，而是和 `ConversationHistory`、`IAgentModel`、`IUserInterface`、`ConsoleUserInterface`、`AgentEvent`、`AgentPlan`、`AgentState` 一起删除，因为新内核不再使用它们（C-25，迁移对照见 0009 第 7 节）。
- 实际规模（2026-12-13）：生产代码 `src/` 下 C# 文件 194 个，测试 145 个；非 Live 测试 2137 个、Live 测试 3 个。
- 不影响仓库根目录的 Rust 代码。

## 验证

- 验收标准与测试一一对应，见 0004；每条用一条命令运行：`dotnet test agent/tests/AgentDemo.Tests/AgentDemo.Tests.csproj --no-restore --filter "AC=AC-nn"`。
- 全量回归：`dotnet test agent/AgentDemo.sln --no-restore --filter "Category!=Live"`。
- 真实模型冒烟：`--filter "Category=Live"`（需要本机 llama-server 在 8080 端口运行；cove 手动运行，结果记入 0009）。

实测结果（2026-12-13，最终一轮审查修复之后）：

- 构建：`dotnet build agent/AgentDemo.sln --no-restore`，0 警告 0 错误。
- 全量回归：非 Live 测试 2137 个全部通过。
- 逐条验收：AC-01～AC-47 每条按自己的命令单独运行，全部通过，各条的测试数见 0009 第 6 节。
- Live 冒烟：3 个 Live 测试全部通过（本机 llama-server，模型 `qwen4-35b-a3b`）。
- 真实模型端到端（不属于自动化测试，结果记入 0009 第 5 节）：用 demo 的 10 篇设计文档建知识库，运行 `research`，两轮检索、反思补检、撰写、评审、写入 `report.md` 和情景记忆，退出码 0；`chat` 结束时用真实模型提取长期记忆，`memory list` 能看到。

## 实施计划

11 个里程碑，按依赖顺序串行（cove-lite 一次只能跑一个任务）：

| 里程碑 | 内容 | 任务卡 |
|---|---|---|
| M0 | 环境、测试设施、核心契约 | 0005 |
| M1 | 模型客户端、工具基础、提示与结构化输出 | 0005 |
| M2 | 运行时内核：ReAct、协议、韧性、审批、路由、链、反思、规划 | 0005 |
| M3 | 会话、状态、长期记忆、经验、项目说明、上下文修剪 | 0005 |
| M4 | 多智能体与工作流 | 0006 |
| M5 | RAG 与推理技术 | 0006 |
| M6 | 资源感知、目标监控、优先级 | 0006 |
| M7 | 安全护栏与人机协同 | 0006 |
| M8 | 评估与可观测性 | 0007 |
| M9 | MCP 与 A2A | 0007 |
| M10 | 探索、代码审查、CLI 收尾、清理、端到端验收 | 0007 |

规模估计：cove-lite 任务 76 张（L-01~L-76），按每张 10~25 分钟算，合计约 13~32 小时的 cove-lite 运行时间（中位约 20 小时）；cove 任务 27 张（C-00~C-26）。

## 待决策

| 编号 | 问题 | 建议 |
|---|---|---|
| Q1 | 每张卡完成后在本地提交，还是每个里程碑提交一次 | 每张卡审查通过后本地提交一次（便于回滚），每个里程碑做一次独立 AI 审查后再推送（0002 第 7 节） |
| Q2 | 策略评估模型返回的 JSON 无法解析时，放行还是拦截 | 重试 1 次，仍失败按“不合规、需人工确认”处理（失败即关闭）。书中示例对“有歧义的输入”默认合规，但那针对的是内容判断，不是解析失败 |

## 决策记录

| 编号 | 决策 | 理由 |
|---|---|---|
| D1 | 原生 `tool_calls` 为默认动作协议，JSON 动作协议作为兼容模式保留 | 本机实测 E1 支持原生调用；JSON 协议兼容不支持工具调用的模型，也对应书中 ReAct 的文本轨迹 |
| D2 | 新增 `LlamaCppChatModel`（`HttpClient` 直连），不再经 Semantic Kernel | 需要 `tool_calls`、`reasoning_content`、`usage`（P9）；不加依赖 |
| D3 | 新内核 `AgentRuntime` 取代 `AgentLoop`；旧类在 M10 删除，测试迁移 | 旧循环的问题（P1~P5）是结构性的，修补的改动量与重写相当；两个内核并存会让读者困惑 |
| D4 | 所有新文件的骨架（签名和 XML 注释）和验收测试由 cove 先写，cove-lite 只填实现 | cove-lite 的 C# 能力没有评测过，技能要求“≤ 2 个文件、行为用测试写死”；cove-lite 也不能新建超过 100 行的文件 |
| D5 | 验收测试默认使用 `ScriptedChatModel`，真实模型测试标记 `Category=Live` 且默认排除 | 目标 4；本机模型不确定、慢，且 cove-lite 运行时占用同一个服务 |
| D6 | MCP 客户端按 2026-07-28 实现，并兼容 2025-11-25 旧版握手（“双时代客户端”） | 官方规范规定的兼容做法；现有大量 MCP 服务器仍是旧版 |
| D7 | A2A 只实现 JSON-RPC 绑定的同步和轮询；SSE、推送、gRPC 暂缓 | 覆盖书中核心交互（同步、轮询），控制规模；暂缓项记入 0008 |
| D8 | 嵌入检索做成可选，默认关闭，以 BM25 为主 | 本机服务未开 embeddings（E4） |
| D9 | 并行默认上限按配置；对同一 llama-server 的模型调用不追求并发 | 服务只有 1 个槽位（E3）；并行主要用于工具 I/O 和多分支编排 |
| D10 | 不新增 NuGet 包 | cove-lite 不能装依赖；BCL 已足够 |
| D11 | MCP、A2A 的 DTO 属性（字段名）由 cove 在骨架里写好，cove-lite 只实现其中的转换器、校验和辅助方法（L-66、L-68） | 字段名是协议契约，必须与官方规范逐字一致；DTO 有二十多个，超出 cove-lite 一卡约 200 行的容量（2026-12-11 方案审查意见） |
| D12 | 允许 cove-lite 在单个类内部用 `lock` 保护同步代码；异步并发原语仍归 cove | 追加文件、改字典这类简单互斥风险低；`SemaphoreSlim`、`TaskCompletionSource`、取消传播等仍按技能的高风险项处理（0002 第 3 节第 2 条） |
