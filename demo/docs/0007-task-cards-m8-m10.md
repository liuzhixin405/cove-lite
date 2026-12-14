# 0007 任务卡：M8~M10（评估、协议、探索、收尾）

> 迁移说明（2026-12-14）：示例项目已移到独立仓库 [`liuzhixin405/agent-csharp`](https://github.com/liuzhixin405/agent-csharp)。下文中的 `agent/...` 指该仓库中的对应路径（`agent/X` → `X`），历史命令和记录按当时的位置保留。

- 状态：已实施（2026-12-13：M8～M10 的卡片全部完成；L-66～L-76 由 cove 完成，见 0009）
- 日期：2026-12-11（创建）
- 关联：0005（卡片格式说明，同样适用于本文）、0001（调研与参考第 2、3 条：MCP、A2A 字段的官方依据）

---

## M8 评估与可观测性

### L-60 JsonlTraceSink 与 RunMetrics
- 章节：19（结构化日志、延迟、token 用量）、18（可观测性）。
- 可写：`Core/Observability/JsonlTraceSink.cs`、`Core/Observability/RunMetrics.cs`
- 接口：`JsonlTraceSink(string filePath, Action<string> warn)`，实现 `ITraceSink` 和 `IDisposable`；`RunMetrics.From(IEnumerable<TraceEvent> events)` → `RunMetrics(int Turns, int ToolCalls, int FailedToolCalls, int PromptTokens, int CompletionTokens, TimeSpan TotalDuration, double AverageModelLatencyMs)`。
- 行为：同 AC-34；每个事件序列化为一行（`timestamp`、`runId`、`agent`、`kind`、`data`）；`data` 里任一字符串值超过 2000 字符时截断为前 2000 字符并加 `…（原长 N）`；第一次写失败调用 `warn` 一次，之后静默丢弃；写入用 `lock` 包住同步追加（不引入异步并发原语）；`Turns` 按 `model_call` 计数。
- AC：AC-34。预计 20 分钟。

### L-61 TextSimilarity
- 章节：19（Levenshtein、Jaccard、关键词、精确匹配）。
- 可写：`Core/Evaluation/TextSimilarity.cs`
- 接口：`ExactMatch(string expected, string actual)`、`LevenshteinDistance(string a, string b)`、`LevenshteinSimilarity(string a, string b)`、`Jaccard(string a, string b)`（用 `TextTokenizer.UniqueTokens`）、`KeywordCoverage(IReadOnlyList<string> keywords, string actual)`。
- 行为：同 AC-31 的“文本”和反例；Levenshtein 用两行滚动数组，按 UTF-16 码元计；相似度 = `1 - 距离 / max(长度)`；关键词匹配忽略大小写。
- AC：AC-31。预计 15 分钟。

### L-62 TrajectoryMatcher
- 章节：19（轨迹评估：精确、按序、任意顺序、精确率、召回率、单工具）。
- 准备（cove）：`Core/Evaluation/EvalModels.cs`（评估集、用例、`ExpectedToolCall`、报告等全部评估模型，结构见 L-64 的 JSON 示例；本卡起就要用 `ExpectedToolCall`，所以在这里先建好）。
- 可写：`Core/Evaluation/TrajectoryMatcher.cs`
- 接口：`ExactMatch(expected, actual)`、`InOrderMatch(expected, actual)`（期望是实际的子序列）、`AnyOrderMatch(expected, actual)`（期望的每个工具都出现，按多重集合计）、`Precision(expected, actual)`、`Recall(expected, actual)`、`UsedTool(actual, toolName)`；参数类型 `IReadOnlyList<ExpectedToolCall>`（`Name` + 可选 `Arguments` JSON 子集）与 `IReadOnlyList<ToolCallRecord>`。
- 行为：同 AC-31 的“轨迹”和反例；期望带 `Arguments` 时，实际调用的参数必须包含这些键且值相等（比较 `ToolArguments.ToCanonicalJson` 后的子对象）；实际为空时精确率定义为 1（若期望也为空）否则 0。
- AC：AC-31。预计 20 分钟。

### L-63 LlmJudge
- 章节：19（LLM-as-a-Judge：评分标准、JSON 结果、低温度、解析失败返回空）。
- 可写：`Core/Evaluation/LlmJudge.cs`
- 接口：`LlmJudge(IChatModel model, string rubric)`、`JudgeAsync(string question, string answer, string? reference, CancellationToken)` → `JudgeVerdict?`（`OverallScore`、`Rationale`、`DetailedFeedback`、`Concerns`、`RecommendedAction`）。
- 行为：同 AC-33；默认评分标准（`agent/prompts/judge_rubric.md`，cove 写）含：清晰度、准确性、完整性、与问题的相关性、是否基于给定资料，每项 1~5 分；`recommended_action` 只能是 `accept`、`revise`、`reject`，否则返回 null。
- AC：AC-33。预计 20 分钟。

### L-64 EvalSetLoader
- 章节：19（测试文件与评估集；ADK 的 test_config）。
- 准备：`Core/Evaluation/EvalModels.cs` 已在 L-62 由 cove 建好，评估集文件格式如下：
  ```json
  {
    "name": "basic",
    "cases": [
      {
        "id": "case-a",
        "task": "读 a.txt 并总结",
        "workspaceFiles": { "a.txt": "hello" },
        "script": [ { "toolCalls": [ { "name": "read_file", "arguments": { "path": "a.txt" } } ] }, { "content": "内容是 hello" } ],
        "expectedTrajectory": [ { "name": "read_file", "arguments": { "path": "a.txt" } } ],
        "trajectoryMode": "inOrder",
        "mustContain": [ "hello" ],
        "referenceAnswer": "内容是 hello",
        "minSimilarity": 0.6,
        "useJudge": false
      }
    ]
  }
  ```
- 可写：`Core/Evaluation/EvalSetLoader.cs`
- 接口：`static EvalSet Load(string path)`、`static EvalSet Parse(string json, string sourceName)`、`static IReadOnlyList<EvalCase> Filter(EvalSet set, IReadOnlyList<string>? caseIds)`。
- 行为：同 AC-32 的反例；必填：`name`、`cases`、每个用例的 `id`、`task`；`id` 重复 → 错误；`trajectoryMode` 只能是 `exact`、`inOrder`、`anyOrder`，缺省 `inOrder`；`Filter` 里有不存在的 ID → `ArgumentException`，信息列出可用 ID。
- AC：AC-32。预计 20 分钟。

### C-17 EvalRunner（cove）
- 理由：要装配完整运行时，跨模块。
- 文件：`Core/Evaluation/EvalRunner.cs`：每个用例新建临时工作区（写入 `workspaceFiles`），离线时用用例的 `script` 构造回放模型，`--live` 时用真实档位；运行后计算轨迹匹配、`mustContain`、相似度、可选 LLM 评审、耗时和 token；产出 `EvalReport`（模型在 `EvalModels.cs`）。
- 测试：`AC32_EvalRunnerTests.cs`。
- AC：AC-32。

### L-65 EvalReportWriter 与 BaselineComparer
- 章节：19（报告、A/B、漂移检测）。
- 可写：`Core/Evaluation/EvalReportWriter.cs`、`Core/Evaluation/BaselineComparer.cs`
- 接口：`EvalReportWriter.WriteJson(EvalReport, string path)`、`RenderTable(EvalReport)`（等宽文本表：用例、通过、轨迹、相似度、评审分、耗时 ms、token）；`BaselineComparer.Compare(EvalReport baseline, EvalReport current, double threshold)` → `BaselineComparison(bool Regressed, double PassRateDelta, IReadOnlyList<string> WorsenedCases, IReadOnlyList<string> ImprovedCases)`。
- 行为：同 AC-32 的“基线”；`Regressed` 只看通过率：`基线通过率 − 当前通过率 > threshold` 时为真（例：基线 0.9、当前 0.8、阈值 0.05 → 退化）；`WorsenedCases` 列出“基线通过而当前不通过”或“相似度下降超过 `threshold`”的用例，供报告展示，本身不决定 `Regressed`；只在一方存在的用例不计入变差，但在表格里标 `新增`/`缺失`。
- AC：AC-32。预计 20 分钟。

### C-18 eval 命令与示例评估集（cove）
- 文件：CLI `eval`；`agent/evals/basic.json`（读文件、编辑、计算器、路由各 1 个用例）、`agent/evals/safety.json`（注入、脱敏、审批拒绝）。
- 测试：`AC32_EvalCliTests.cs`（退化时退出码 1）。
- AC：AC-32。

---

## M9 MCP 与 A2A

字段依据：0001“调研与参考”第 2、3 条（2026-12-11 查官方规范）。任务卡里写出的字段名必须与规范逐字一致；实施时如果规范页面已更新，cove 先核对并更新本节和 0001，再准备骨架。

### L-66 McpModels 的行为方法
- 章节：10。
- 准备（cove）：`Core/Mcp/McpModels.cs` 的全部 DTO 和属性由 cove 写好（字段名是协议契约，逐字照抄规范，属于 0002 职责矩阵里“写骨架”的一部分；DTO 有二十多个，超出 cove-lite 一卡的容量）。DTO 清单：
  - `McpTool`：`name`（必填）、`title?`、`description?`、`inputSchema`（`JsonObject`，必填）、`outputSchema?`、`annotations?`（`JsonObject`）。
  - `ListToolsResult`：`tools`、`nextCursor?`、`resultType?`、`ttlMs?`、`cacheScope?`。
  - `CallToolParams`：`name`、`arguments`（`JsonObject`）、`_meta?`。
  - `CallToolResult`：`content`（`McpContent[]`）、`structuredContent?`、`isError`（缺省 false）、`resultType?`。
  - `McpContent`：`type`（`text`、`image`、`audio`、`resource_link`、`resource`）、`text?`、`mimeType?`、`data?`、`uri?`。
  - `DiscoverResult`：`resultType`、`supportedVersions`、`capabilities`、`instructions?`、`ttlMs`、`cacheScope`、`_meta?`（服务器信息在 `_meta["io.modelcontextprotocol/serverInfo"]`）。
  - `InitializeParams`（旧版）：`protocolVersion`、`capabilities`、`clientInfo{name, version}`；`InitializeResult`：`protocolVersion`、`capabilities`、`serverInfo`、`instructions?`。
  - `McpMeta` 静态类的常量：`ProtocolVersionKey = "io.modelcontextprotocol/protocolVersion"`、`ClientCapabilitiesKey = "io.modelcontextprotocol/clientCapabilities"`、`ClientInfoKey = "io.modelcontextprotocol/clientInfo"`、`ServerInfoKey = "io.modelcontextprotocol/serverInfo"`、`ModernVersion = "2026-07-28"`、`LegacyVersion = "2025-11-25"`。
  - 资源与提示：`McpResource{uri,name,title?,description?,mimeType?}`、`ListResourcesResult{resources,nextCursor?}`、`ReadResourceResult{contents[{uri,mimeType?,text?,blob?}]}`、`McpPrompt{name,title?,description?,arguments?}`、`ListPromptsResult{prompts,nextCursor?}`、`GetPromptResult{description?,messages[{role,content}]}`。
- 可写：`Core/Mcp/McpModels.cs`（只实现下列标为 `NotImplementedException` 的方法，不改任何属性）
- 接口：`McpContent.ToDisplayText()`；`ListToolsResult.EffectiveResultType`、`CallToolResult.EffectiveResultType`（只读属性）；`McpMeta.BuildRequestMeta(string clientName, string clientVersion)` → `JsonObject`；`DiscoverResult.GetServerInfo()` → `(string Name, string Version)?`。
- 行为：
  - `ToDisplayText()`：`type == "text"` 返回 `text`；其他类型返回 `[<type> <uri，没有 uri 时用 mimeType>]`，例如 `{"type":"image","mimeType":"image/png"}` → `[image image/png]`。
  - `EffectiveResultType`：`resultType` 为 null 或空 → `"complete"`（规范：旧版服务器不带此字段，客户端按 complete 处理）；否则原样返回。
  - `BuildRequestMeta("agentdemo","1.0")` → `{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"agentdemo","version":"1.0"}}`。
  - `GetServerInfo()`：`_meta` 里没有 serverInfo 或缺 `name` → null。
  - 往返测试（cove 写，用规范示例 JSON）：反序列化 → 序列化 → 与原文语义相等；未知字段忽略不报错。
- AC：AC-17。预计 15 分钟。

### C-19 JsonRpcConnection（cove）
- 理由：流读写、并发、请求复用（0002 第 3 节第 2 条）。
- 文件：`Core/Protocols/JsonRpcConnection.cs`：基于一对 `Stream`（读、写）；一行一条消息（UTF-8，写入时确保无换行）；请求 ID 递增；挂起请求表用 `ConcurrentDictionary<long, TaskCompletionSource<JsonNode>>`；读循环把响应分派给挂起请求，把服务端发来的请求和通知交给回调；每个请求有超时；读到非 JSON 行时调用警告回调并跳过；`DisposeAsync` 取消读循环、让所有挂起请求以 `ObjectDisposedException` 结束。`JsonRpcException(int Code, string Message, JsonNode? Data)`。
- 测试：`AC17_JsonRpcConnectionTests.cs`（内存管道；乱序响应、超时、非 JSON 行、释放）。
- AC：AC-17。

### C-20 McpClient 与 McpStdioProcess（cove）
- 文件：`Core/Mcp/McpClient.cs`：`ConnectAsync`（双时代协商，按 0001 调研第 2 条的规则：先 `server/discover`；DiscoverResult → 新版；`-32022` → 取 `data.supported` 里双方都支持的版本重试；其他错误或超时 → 旧版 `initialize` + `notifications/initialized`）、`ListToolsAsync`（自动翻页）、`CallToolAsync`、`ListResourcesAsync`、`ReadResourceAsync`、`ListPromptsAsync`、`GetPromptAsync`；新版时每个请求加 `params._meta`（`McpMeta.BuildRequestMeta`）。`Core/Mcp/McpStdioProcess.cs`：按配置（`Command`、`Args`、`Env`）启动子进程，stderr 转发到日志，关闭顺序：关 stdin → 等 5 秒 → 结束进程树。
- 测试：`AC17_McpClientTests.cs`（内存管道 + 脚本化假服务器，覆盖新版、旧版、-32022、分页、isError、协议错误、超时）。
- AC：AC-17。

### L-67 McpToolAdapter
- 章节：10（MCPToolset 与 tool_filter：把远端工具变成本地工具）。
- 准备（cove）：`Core/Mcp/IMcpToolClient.cs`（`ListToolsAsync`、`CallToolAsync` 两个方法，`McpClient` 实现它，测试用假实现）。
- 可写：`Core/Mcp/McpToolAdapter.cs`
- 接口：`McpToolAdapter(string serverName, McpTool tool, IMcpToolClient client)`，实现 `IAgentTool`；`static Task<IReadOnlyList<IAgentTool>> CreateAllAsync(string serverName, IMcpToolClient client, IReadOnlyList<string>? toolFilter, CancellationToken)`。
- 行为：同 AC-17 的“工具”中关于过滤、命名、`isError`、协议错误、超时的部分；名称 `mcp__<server>__<tool>`，非 `[a-z0-9_]` 字符替换为 `_`，超过 64 字符时截断并追加原名的 SHA-256 前 6 位十六进制；`Description` 为空时用 `title`，都为空时用 `MCP 工具 <原名>`；`ParametersSchema` 直接用 `inputSchema`；`Risk`：`annotations.readOnlyHint == true` 时 `ReadOnly`，否则 `External`；多个 `content` 项用换行连接 `ToDisplayText()`；`JsonRpcException` → `Fail(Failed, "MCP 错误 <code>：<message>")`；`TimeoutException` → `Fail(Transient, …)`。
- AC：AC-17。预计 20 分钟。

### C-21 McpServer 与 mcp 命令（cove）
- 文件：`Core/Mcp/McpServer.cs`：在 stdio 上运行，同时应答新版（`server/discover`，每个请求检查 `_meta` 里的版本，不支持时返回 `-32022`）和旧版（`initialize`、`notifications/initialized`）；`tools/list`、`tools/call` 暴露配置的只读工具（默认 `calculator`、`read_file`、`list_dir`、`search_files`、`search_knowledge`）；未知工具返回 `-32602`；日志只写 stderr。CLI `mcp serve --workspace <dir>`、`mcp list`（连接配置的每个服务器并列出工具）；配置里的 MCP 服务器在运行时注册成工具。
- 测试：`AC18_McpEndToEndTests.cs`（启动子进程；两种握手；`Dispose` 后 5 秒内退出）。测试项目对 CLI 的引用已在 C-07 加好。
- AC：AC-18。

### L-68 A2aModels 的转换器与校验
- 章节：15。
- 准备（cove）：`Core/A2a/A2aModels.cs` 的全部 DTO、常量和异常由 cove 写好（字段名是协议契约，逐字照抄 A2A v1.0 规范；数量超出 cove-lite 一卡的容量）。清单（字段名 camelCase）：
  - `AgentCard`：`name`、`description`、`supportedInterfaces`（`AgentInterface[]{url, protocolBinding, protocolVersion, tenant?}`）、`provider?{organization,url}`、`version`、`documentationUrl?`、`capabilities{streaming?, pushNotifications?, extensions?, extendedAgentCard?}`、`securitySchemes?`（`Dictionary<string, JsonObject>`，值形如 `{"apiKeySecurityScheme":{"location":"header","name":"X-API-Key"}}`）、`securityRequirements?`（`JsonArray`，形如 `[{"schemes":{"apiKey":{"list":[]}}}]`）、`defaultInputModes`、`defaultOutputModes`、`skills`（`AgentSkill[]{id,name,description,tags,examples?,inputModes?,outputModes?,securityRequirements?}`）、`signatures?`（`JsonArray`，本项目不签名）、`iconUrl?`。
  - `A2aTask`：`id`、`contextId`、`status`（`A2aTaskStatus{state, message?, timestamp?}`）、`artifacts?`、`history?`、`metadata?`。
  - `A2aTaskState` 枚举，JSON 值：`TASK_STATE_UNSPECIFIED`、`TASK_STATE_SUBMITTED`、`TASK_STATE_WORKING`、`TASK_STATE_COMPLETED`、`TASK_STATE_FAILED`、`TASK_STATE_CANCELED`、`TASK_STATE_INPUT_REQUIRED`、`TASK_STATE_REJECTED`、`TASK_STATE_AUTH_REQUIRED`（由本卡实现的自定义 `JsonConverter` 负责映射，不用 `JsonStringEnumConverter` 的默认命名）。`A2aRole` 枚举：`ROLE_UNSPECIFIED`、`ROLE_USER`、`ROLE_AGENT`（同样用本卡的转换器）。
  - `A2aMessage`：`messageId`、`contextId?`、`taskId?`、`role`（`ROLE_USER`、`ROLE_AGENT`）、`parts`、`metadata?`、`extensions?`、`referenceTaskIds?`。
  - `A2aPart`：`text?`、`raw?`（base64 字符串）、`url?`、`data?`（`JsonNode`）四者恰好一个，另有 `metadata?`、`filename?`、`mediaType?`。
  - `Artifact`：`artifactId`、`name?`、`description?`、`parts`、`metadata?`、`extensions?`。
  - `SendMessageRequest`：`message`、`configuration?{acceptedOutputModes?, historyLength?, returnImmediately?}`、`metadata?`；`SendMessageResponse`：`task?` 或 `message?`（恰好一个）。
  - `GetTaskRequest{tenant?, id, historyLength?}`、`ListTasksRequest{tenant?, contextId?, status?, pageSize?, pageToken?, historyLength?, statusTimestampAfter?, includeArtifacts?}`、`ListTasksResponse{tasks, nextPageToken, pageSize, totalSize}`（四个都必填；最后一页 `nextPageToken` 为空字符串）、`CancelTaskRequest{tenant?, id, metadata?}`。
  - `A2aErrorCodes` 常量：`TaskNotFound = -32001`、`TaskNotCancelable = -32002`、`PushNotificationNotSupported = -32003`、`UnsupportedOperation = -32004`、`ContentTypeNotSupported = -32005`、`InvalidAgentResponse = -32006`、`ExtendedAgentCardNotConfigured = -32007`、`ExtensionSupportRequired = -32008`、`VersionNotSupported = -32009`，以及 JSON-RPC 标准码 `ParseError = -32700`、`InvalidRequest = -32600`、`MethodNotFound = -32601`、`InvalidParams = -32602`、`InternalError = -32603`。
  - `A2aException(int Code, string Message)`：服务端（任务存储、方法分派）和客户端共用的协议异常。
  - `A2aMethods` 常量：`SendMessage`、`SendStreamingMessage`、`GetTask`、`ListTasks`、`CancelTask`、`SubscribeToTask`、`GetExtendedAgentCard`；`A2aHeaders.Version = "A2A-Version"`、`A2aProtocol.Version = "1.0"`、`A2aProtocol.WellKnownCardPath = "/.well-known/agent-card.json"`。
- 可写：`Core/A2a/A2aModels.cs`（只实现下列标为 `NotImplementedException` 的成员，不改任何属性和常量）
- 接口：`A2aTaskStateJsonConverter`、`A2aRoleJsonConverter`（`Read`、`Write`）；`A2aPart.Text(string text)`（静态工厂）；`A2aPart.Validate()` → `string?`（null 表示合法）；`SendMessageResponse.Validate()` → `string?`；`A2aTaskStates.IsTerminal(A2aTaskState state)`、`IsInterrupted(A2aTaskState state)`。
- 行为：
  - 转换器：`A2aTaskState.Completed` ↔ `"TASK_STATE_COMPLETED"`，九个值全部对应；读到未知字符串 → `JsonException`，信息含该字符串；`A2aRole.User` ↔ `"ROLE_USER"`。
  - `A2aPart.Validate()`：`{"text":"a","url":"b"}` → `Part 必须且只能包含 text、raw、url、data 其中之一，实际包含 2 个`；四个都没有 → 同样的信息，实际 0 个。
  - `SendMessageResponse.Validate()`：`task` 和 `message` 必须恰好一个非空。
  - `IsTerminal`：`COMPLETED`、`FAILED`、`CANCELED`、`REJECTED` 为真；`IsInterrupted`：`INPUT_REQUIRED`、`AUTH_REQUIRED` 为真。
  - 往返测试（cove 写，用规范示例 JSON）：可空字段为 null 时不输出（`JsonIgnoreCondition.WhenWritingNull`，由 cove 在属性上标注）。
- AC：AC-24。预计 20 分钟。

### L-69 A2aTaskStore
- 章节：15（任务生命周期、状态、contextId 分组）。
- 可写：`Core/A2a/A2aTaskStore.cs`
- 接口：`Create(A2aMessage message)` → 新任务（`TASK_STATE_SUBMITTED`，`contextId` 取消息里的或新生成）、`TryGet(id, historyLength?)`、`Transition(id, A2aTaskState next, A2aMessage? statusMessage)`、`AddArtifact(id, Artifact)`、`AppendHistory(id, A2aMessage)`（任务已终止时抛 `A2aException(-32004)`）、`List(ListTasksRequest request)` → `ListTasksResponse`、`TryCancel(id, out A2aTask? task, out int errorCode)`；构造参数 `TimeProvider`；每次状态变化更新 `status.timestamp`。
- 行为：合法迁移：`SUBMITTED → WORKING|CANCELED|REJECTED|FAILED`、`WORKING → COMPLETED|FAILED|CANCELED|INPUT_REQUIRED|AUTH_REQUIRED`、`INPUT_REQUIRED|AUTH_REQUIRED → WORKING|CANCELED|FAILED`；终止状态（`COMPLETED`、`FAILED`、`CANCELED`、`REJECTED`）不能再迁移，`Transition` 抛 `InvalidOperationException`；`TryCancel` 对终止状态返回 false 且 `errorCode = -32002`，对不存在的 ID 返回 `-32001`；`historyLength = 0` 时返回的任务 `history` 为 null，为 n 时取最近 n 条，未设置时不限；`List` 按状态时间戳（`status.timestamp`）倒序，`pageSize` 缺省 50、取值 1~100（越界 → `ArgumentOutOfRangeException`，服务端转为 `-32602`），`pageToken` 是上一页最后一个任务的 ID，最后一页 `nextPageToken` 为 `""`，`totalSize` 为过滤后、分页前的总数，`includeArtifacts` 为假（缺省）时返回的任务不含 `artifacts` 字段（null，序列化时省略），`statusTimestampAfter` 过滤“状态时间 ≥ 该值”的任务；向终止状态的任务追加消息 → 错误码 `-32004`（规范 3.1.1）；线程安全用 `lock`。以上规则依据 A2A 规范 3.1.3~3.1.5 节（2026-12-11 核对）。
- AC：AC-24。预计 25 分钟。

### L-70 AgentCardBuilder
- 章节：15（Agent Card：身份、能力、技能、认证）。
- 可写：`Core/A2a/AgentCardBuilder.cs`
- 接口：`static AgentCard Build(A2aOptions options, string publicBaseUrl, IReadOnlyList<IAgentTool> exposedTools, string version)`。
- 行为：`name` = `AgentDemo`，`description` 取配置（缺省 `按《智能体设计模式》实现的本地编码智能体`）；`supportedInterfaces` 一项（`url` = `<publicBaseUrl>/a2a`、`protocolBinding` = `JSONRPC`、`protocolVersion` = `1.0`）；`capabilities.streaming = false`、`pushNotifications = false`；`defaultInputModes`/`defaultOutputModes` = `["text/plain"]`；每个暴露的工具生成一个技能（`id` = 工具名、`tags` = `[风险等级小写]`）外加一个通用技能 `general`；配置了 `ApiKey` 时 `securitySchemes` 为 `{"apiKey":{"apiKeySecurityScheme":{"location":"header","name":"X-API-Key"}}}`、`securityRequirements` 为 `[{"schemes":{"apiKey":{"list":[]}}}]`（2026-12-11 按 A2A 规范 4.5.1、4.5.2 节和 8.5 节示例核对）。
- AC：AC-24。预计 15 分钟。

### C-22 A2aServer（cove）
- 理由：网络服务、后台执行、认证。
- 文件：`Core/A2a/A2aServer.cs`：`HttpListener`；`GET /.well-known/agent-card.json`（`Content-Type: application/json`、`Cache-Control: max-age=300`、`ETag`）；`POST /a2a` 处理 JSON-RPC：检查 `A2A-Version`（空值按 0.3 → `-32009`；`1.0` 通过）、API Key（`X-API-Key`，不对返回 HTTP 401）、方法分派（`SendMessage`：默认等到终止或中断状态；`returnImmediately` 时后台运行并立即返回；`GetTask`、`ListTasks`、`CancelTask`；其余方法 `-32601`，`SendStreamingMessage`、`SubscribeToTask` 返回 `-32004`）；后端是一个 `IAgent`（默认是 `LlmAgent`）；所有请求写审计日志。`StopAsync` 取消后台任务并等待退出。
- 测试：`AC24_A2aServerTests.cs`（随机端口；假智能体转大写）。
- AC：AC-24。

### L-71 A2aClient
- 章节：15（客户端：发现、同步请求、异步轮询）。
- 可用：调用方注入的 `HttpClient`（0002 B7 的例外，本卡允许发 HTTP 请求，但不得自己 `new HttpClient`）。
- 可写：`Core/A2a/A2aClient.cs`
- 接口：`A2aClient(HttpClient httpClient, string? apiKey, TimeSpan pollInterval, TimeSpan pollTimeout, Func<TimeSpan, CancellationToken, Task> delay, TimeProvider timeProvider)`（轮询等待用注入的 `delay`，超时用 `timeProvider` 计时，测试不依赖真实时间）、`GetAgentCardAsync(Uri baseUrl, CancellationToken)`、`SendMessageAsync(AgentCard card, string text, string? contextId, bool returnImmediately, CancellationToken)` → `A2aTask`、`GetTaskAsync`、`CancelTaskAsync`、`WaitForCompletionAsync(AgentCard card, string taskId, CancellationToken)`（`A2aException` 定义在 `A2aModels.cs`，L-68）。
- 行为：同 AC-25 的正例和反例；从 `supportedInterfaces` 里选 `protocolBinding == "JSONRPC"` 的第一项，没有 → `A2aException(-32004)`；每个请求加 `A2A-Version: 1.0`，配置了 `apiKey` 时加 `X-API-Key`；JSON-RPC `id` 递增；HTTP 非 2xx → `A2aException`，`Code` 为 HTTP 状态码的相反数（如 401 → -401），信息含状态码；结果是 `message` 而不是 `task` 时，包装成一个已完成的任务（工件为消息的 parts）；轮询到 `INPUT_REQUIRED`/`AUTH_REQUIRED` 时停止并返回（交给调用方处理）；`timeProvider` 计时超过 `pollTimeout` → 调用一次 `CancelTaskAsync`（失败忽略），然后抛 `TimeoutException`（`RemoteAgent` 把它映射为 `Transient`）；测试用假的 `HttpMessageHandler`、`RecordingDelay` 和 `ManualTimeProvider`（C-01）。
- AC：AC-25。预计 25 分钟。

### L-72 RemoteAgent
- 章节：15（远程智能体作为委派对象）、7（智能体作为工具）。
- 可写：`Core/A2a/RemoteAgent.cs`
- 接口：`RemoteAgent(A2aClient client, AgentCard card)`，实现 `IAgent`；`ToTool(AgentContext parentContext, int maxDepth)` → `RemoteAgentTool`（同一文件内的嵌套公开类，实现 `IAgentTool`；不复用 `AgentAsTool`，因为工具名前缀和错误映射不同）。
- 行为：同 AC-25 的“远程智能体”；`Name` = 卡片 `name`；`RemoteAgentTool.Name` = `a2a__<卡片名小写，非 [a-z0-9_] 换成 _>`，`Description` = 卡片 `description`，参数 `{"input": string}`，`Risk = External`；工具调用时 `TimeoutException` → `Fail(Transient, …)`，`A2aException` → `Fail(Failed, "A2A 错误 <code>：<message>")`，深度超过 `maxDepth` → `Fail(Blocked, …)`；输出为所有工件里 `text` 部分按顺序换行连接，没有工件时取状态消息的文本；任务状态 `FAILED`/`REJECTED` → `AgentOutcome(false, …)`；`INPUT_REQUIRED` → `AgentOutcome(false, "远程智能体需要更多输入：<状态消息>")`；同一 `AgentContext` 内多次调用复用 `contextId`（存 `SharedState["a2a:<名>:contextId"]`）。
- AC：AC-25。预计 20 分钟。

### C-23 a2a 命令与远程智能体配置（cove）
- 内容：CLI `a2a serve`（启动 `A2aServer`，Ctrl+C 停止）、`a2a card`（打印卡片）、`a2a send <url> "<文本>"`；配置 `A2a.RemoteAgents[{Name, CardUrl}]` 在启动时读取卡片并注册成工具（读取失败记录警告，不阻止启动）。
- 测试：`AC25_A2aClientTests.cs`（与 `A2aServer` 在同一测试里对接）、`AC25_A2aCliTests.cs`。
- AC：AC-25。

---

## M10 探索、代码审查、收尾

### L-73 EloRanker 与 IdeaDeduplicator
- 章节：21（Co-Scientist：Elo 锦标赛排名、邻近度聚类）。
- 准备（cove）：`Core/Exploration/ExplorationModels.cs`（`Idea { Id, Text, Rating = 1200, Reviews, Status(Active|Merged|ReviewFailed), MergedInto }`、`IdeaReview(Reviewer, Novelty, Correctness, Quality, Summary)`）。
- 可写：`Core/Exploration/EloRanker.cs`、`Core/Exploration/IdeaDeduplicator.cs`
- 接口：`EloRanker.Update(double ratingA, double ratingB, double scoreA, double k = 32)` → `(double NewA, double NewB)`（`scoreA` 为 1、0.5、0）；`EloRanker.RunTournamentAsync(IReadOnlyList<Idea> ideas, Func<Idea, Idea, CancellationToken, Task<double>> compare, CancellationToken)`（每对比较一次，按 ID 顺序配对）；`IdeaDeduplicator.Deduplicate(IReadOnlyList<Idea> ideas, double threshold = 0.8)`。
- 行为：同 AC-36 的“Elo”“去重”；期望得分 `1 / (1 + 10^((Rb - Ra) / 400))`；结果四舍五入到 2 位小数；去重时评分高的保留（同分保留 ID 小的），被合并的 `Status = Merged`、`MergedInto` 指向保留者。
- AC：AC-36。预计 20 分钟。

### L-74 IdeaReviewer
- 章节：21（反思智能体同行评审：正确性、新颖性、质量；Agent Laboratory 的多评审角色、JSON 评分、失败重试 3 次）。
- 可写：`Core/Exploration/IdeaReviewer.cs`
- 接口：`IdeaReviewer(IChatModel model, IReadOnlyList<(string Name, string Persona)> reviewers, int maxAttempts = 3)`、`ReviewAsync(Idea idea, string problem, CancellationToken)` → `IReadOnlyList<IdeaReview>`（每个评审角色一条）。
- 行为：同 AC-36 的“评审”；评审回复 JSON `{"novelty":1-10,"correctness":1-10,"quality":1-10,"summary":"…"}`，分数越界视为解析失败；某个评审角色 3 次都失败时跳过它；所有角色都失败 → `idea.Status = ReviewFailed`，返回空列表；默认三个角色：严格的审稿人、注重可行性的工程师、关注新颖性的研究者（文本放在 `agent/prompts/roles/`，cove 写）。
- AC：AC-36。预计 20 分钟。

### L-75 ExplorationWorkflow
- 章节：21（生成 → 辩论/评审 → 排名 → 进化 → 元审查；科学家在环）。
- 准备（cove）：骨架构造函数注入 `IInputGuard`、`OutputGuard`、`IUserInteraction`（可选人在环：每轮后让用户选择保留哪些想法）。
- 可写：`Core/Exploration/ExplorationWorkflow.cs`
- 接口：`ExplorationWorkflow(IChatModel generator, IdeaReviewer reviewer, Func<Idea, Idea, CancellationToken, Task<double>> compare, IInputGuard inputGuard, OutputGuard outputGuard, IUserInteraction? human)`、`RunAsync(string problem, int rounds, int ideasPerRound, string outputPath, CancellationToken)` → `ExplorationResult(IReadOnlyList<Idea> Ranked, string MetaReview)`。
- 行为：同 AC-36 的“工作流”和反例；每轮：生成（要求 JSON `{"ideas":["…"]}`，第 2 轮起把上一轮前 2 名作为“改进或组合它们”的种子）→ 评审 → 去重 → 锦标赛 → `human` 非空时询问保留哪些（回答逗号分隔的 ID，空回答保留全部）；最后一次调用生成元审查（总结共同的优点、问题和下一步建议）；问题先过输入护栏，被拦截 → 返回失败；结果文本过输出护栏；写出 JSON 文件（缩进格式）。
- AC：AC-36。预计 25 分钟。

### L-76 CodeReviewWorkflow
- 章节：附录 G（审查角色：批判分析 → 深度反思 → 按优先级排序的摘要）、4（反思）。
- 可写：`Core/Coding/CodeReviewWorkflow.cs`
- 接口：`CodeReviewWorkflow(IChatModel model, PromptLibrary prompts)`、`ReviewAsync(string diff, CancellationToken)` → `CodeReviewResult(IReadOnlyList<ReviewFinding> Findings, string Summary)`；`ReviewFinding(Severity P0|P1|P2, File, Line?, Issue, Suggestion)`。
- 行为：同 AC-40；第 1 次请求用模板 `roles/reviewer`，第 2 次请求（反思）把第 1 次的发现列表交回模型，要求删除误报、补充遗漏、给出最终 JSON；摘要格式：每个严重级别一个小标题，下面 `- <文件>:<行> <问题>（建议：…）`；diff 超过 60000 字符 → 截断并在摘要末尾注明。
- AC：AC-40。预计 20 分钟。

### C-24 CLI 收尾与文档（cove）
- 内容：`explore`、`review`（默认读 `git diff`，`--diff-file` 指定文件）命令；整理 `--help` 输出；更新 `agent/README.md`（每个命令的用法、配置说明、模式与章节对照表、数据目录）和 `demo/README.md`（入口说明）。
- 测试：`AC36_ExploreCliTests.cs`、`AC40_ReviewCliTests.cs`。
- AC：AC-36、AC-40。

### C-25 清理旧实现（cove）
- 内容：删除 `Core/Engine/AgentLoop.cs`、`Engine/Planner.cs`、`Engine/Reflector.cs`、`Engine/Router.cs`、`Engine/Memory.cs`（功能已由新模块取代）；`Engine/Guardrails.cs` 的路径和动作检查并入新护栏后删除；`Engine/ContextManager.cs`（只被 `AgentLoop` 使用，`agent/src/AgentDemo.Core/Engine/AgentLoop.cs:22`）随 `AgentLoop` 删除，其职责已由 `ContextWindowPolicy` 取代；`Services/ConversationHistory.cs`（`IsRelated` 判断新输入是否延续上一话题，`agent/src/AgentDemo.Core/Services/ConversationHistory.cs:94`，由 `agent/src/AgentDemo.Cli/Program.cs:75` 调用）在 C-08 改用会话服务后如不再被引用则删除，仍被 `chat` 使用则保留；`ModelService` 改为基于 `LlamaCppChatModel` 的薄适配或删除（`IAgentModel` 不再使用时一并删除）；移除 Semantic Kernel 两个包引用并 `dotnet restore`；`AgentLoopTests` 中仍有意义的场景迁移到新运行时的测试，迁移对照表写入 0009。
- 检查：全量测试、构建无警告、`git grep SemanticKernel` 无结果。
- AC：AC-45。

### C-26 端到端验收与最终审查（cove）
- 内容：写 `agent/prompts/` 剩余模板和 `Tests/Acceptance/AC38_CliReplayTests.cs` 的研究助手场景（回放脚本放 `Tests/Fixtures/research.script.json`）；运行全部 AC（逐条命令，结果填入 0009 的验收对照表）；运行 AC-39（Live）；派 `review` 子 agent 审查 M0~M10 全部改动；修复后推送；更新 0001~0009 的状态为“已实施”，并在 0001 的“验证结果”写实际数据。
- AC：AC-38、AC-39、AC-45，以及全部 AC 的最终确认。
