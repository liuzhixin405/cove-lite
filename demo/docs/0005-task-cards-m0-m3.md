# 0005 任务卡：M0~M3（基础、工具、内核、记忆）

> 迁移说明（2026-12-14）：示例项目已移到独立仓库 [`liuzhixin405/agent-csharp`](https://github.com/liuzhixin405/agent-csharp)。下文中的 `agent/...` 指该仓库中的对应路径（`agent/X` → `X`），历史命令和记录按当时的位置保留。

- 状态：已实施（2026-12-13：L-01～L-30、C-00～C-08 全部完成，执行记录见 0009）
- 日期：2026-12-11（创建）
- 关联：0001（契约和目录）、0002（流程和边界）、0004（AC）

## 卡片格式说明

- 卡号：`C-nn` 由 cove 做；`L-nn` 由 cove-lite 做（cove 先准备骨架和测试，见 0002 第 5.1 节）。
- 路径缩写同 0001：`Core/` = `agent/src/AgentDemo.Core/`，`Cli/` = `agent/src/AgentDemo.Cli/`，`Tests/` = `agent/tests/AgentDemo.Tests/`。写提示词时展开成完整路径。
- “可写”：cove-lite 唯一能改的文件（≤ 2 个，均由 cove 预先建好骨架）。“只读参考”：提示词里要告诉它看的位置。
- “行为”：每条都要原样写进提示词；标“同 AC-nn”的，把 0004 里那条 AC 的例子逐条抄进提示词。
- 检查：cove-lite 的 `--check-test` 一律是 `["dotnet","test","agent/tests/AgentDemo.Tests/AgentDemo.Tests.csproj","--no-restore","--filter","Card=L-nn"]`，`--check-build` 一律是 `["dotnet","build","agent/AgentDemo.sln","--no-restore"]`，下文不再重复。
- 预计：cove-lite 的运行时间；cove 的准备和审查另计约 10~20 分钟。

---

## M0 准备（全部由 cove 完成）

### C-00 环境准备
- 内容：
  1. 确认 `D:/github/cove-lite/target/release/cove-lite.exe` 存在；不存在时告诉用户需要在 `D:/github/cove-lite` 运行 `cargo build --release`（用户同意后由 cove 运行）。
  2. 确认 llama-server 在 8080 端口运行（`GET /props`），模型别名是 `qwen4-35b-a3b`。
  3. 模拟 cove-lite 的检查环境跑一遍检查命令：只保留 `PATH`、`USERPROFILE`、`APPDATA`、`LOCALAPPDATA`、`TEMP`、`SystemRoot` 等环境变量，运行 `dotnet build agent/AgentDemo.sln --no-restore` 和 `dotnet test ... --no-restore`，确认能离线通过。
  4. 用一张试用卡（建议 L-01，最简单）走一遍完整流程，校准 0002 的命令；有出入就更新 0002 并在 0009 记录。
- 产出：0009 第一条记录（各项结果、cove-lite 版本、模型别名）。

### C-01 测试设施
- 文件（新建）：
  - `Tests/TestSupport/ScriptedChatModel.cs`：`IChatModel` 的脚本实现。构造时传入回复队列（`ChatResponse` 或 `Func<ChatRequest, ChatResponse>`）；`Requests` 记录每个收到的请求；队列空时抛 `InvalidOperationException("回放脚本已用完")`；静态辅助方法 `Text(string)`、`ToolCall(string name, string argumentsJson)`、`Fail(int statusCode)`（抛 `ModelCallException`）。
  - `Tests/TestSupport/TempWorkspace.cs`：在 `Path.GetTempPath()` 下建 GUID 子目录；`Root`、`WriteFile(relativePath, content)`、`ReadFile(relativePath)`、`Exists(relativePath)`；`Dispose` 递归删除（忽略删除失败）。**不列出临时目录根**。
  - `Tests/TestSupport/RecordingTraceSink.cs`：线程安全地记录 `TraceEvent`；`OfKind(string kind)`。
  - `Tests/TestSupport/FakeUserInteraction.cs`：审批回答队列和问题回答队列，耗尽时用默认值；记录所有请求。
  - `Tests/TestSupport/ManualTimeProvider.cs`：继承 `System.TimeProvider`，`GetUtcNow()` 返回手动设置的时间，`Advance(TimeSpan)`。
  - `Tests/TestSupport/RecordingDelay.cs`：记录等待参数、立即返回的等待函数 `Func<TimeSpan, CancellationToken, Task>`。
- 其他：`agent/.gitignore` 加 `.agent/`。
- 依赖 C-02 的契约，与 C-02 在同一次提交里完成。

### C-02 核心契约与配置
- 文件（新建，内容见 0001 第 3 节，全部由 cove 实现完毕，不留 `NotImplementedException`）：
  - `Core/Llm/ChatContracts.cs`、`Core/Llm/IChatModel.cs`、`Core/Llm/ModelCallException.cs`
  - `Core/Tools/IAgentTool.cs`、`Core/Tools/ToolResult.cs`、`Core/Tools/ToolContext.cs`
  - `Core/Agents/IAgent.cs`、`Core/Agents/AgentContext.cs`、`Core/Agents/AgentOutcome.cs`、`Core/Agents/SharedState.cs`
  - `Core/Hitl/IUserInteraction.cs`
  - `Core/Observability/TraceEvent.cs`（含 `TraceKinds` 常量）、`Core/Observability/ITraceSink.cs`（含 `NullTraceSink`）
  - `Core/Configuration/AgentDemoOptions.cs`：0001 第 5 节的全部配置节，每个类带默认值；`ModelsOptions.ResolveProfiles(AgentConfig legacy)`：`Profiles` 为空时用 `Agent` 节生成一个名为 `strong` 的档位。
- 修改：`Cli/appsettings.json` 按 0001 第 5 节扩展；`Cli/Program.cs` 绑定 `AgentDemoOptions`（只加绑定，不改其他行为）。
- 测试：`Tests/Acceptance/AC45_ContractSmokeTests.cs`（`SharedState` 并发读写、`TokenUsage.Add`、`ToolResult.ToObservation` 格式、配置默认值和旧配置兼容）。
- AC：AC-45（全量测试通过）。

---

## M1 模型客户端、工具基础、提示与结构化输出

### C-03 LlamaCppChatModel（cove）
- 理由：HTTP 客户端底层、超时、取消属于 0002 第 3 节第 2 条。
- 文件（新建）：`Core/Llm/LlamaCppChatModel.cs`、`Core/Llm/OpenAiWireModels.cs`（请求和响应的线格式 DTO，`[JsonPropertyName]` 用 snake_case）。
- 接口：
  ```csharp
  public sealed class LlamaCppChatModel : IChatModel
  {
      public LlamaCppChatModel(HttpClient httpClient, ModelProfileOptions profile);
      public string Name { get; }                       // 档位名
      public Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken cancellationToken);
      public Task<int?> GetContextWindowTokensAsync(CancellationToken cancellationToken);
      public Task<bool> IsAvailableAsync(CancellationToken cancellationToken);   // GET /props（或 /v1/models），不做生成
  }
  ```
- 要点：`BaseUrl` 以 `/v1` 结尾，`/props` 用去掉 `/v1` 的根地址；`Stopwatch` 计 `Latency`；`HttpRequestException` → `IsConnectionFailure`；`TaskCanceledException` 且调用方没取消 → `IsTimeout`；`ApiKey` 非空时加 `Authorization: Bearer`。
- 实测确认（结果写入 0001 调研第 4 条和 0008）：关闭思考的参数是否可用（如 `chat_template_kwargs: {"enable_thinking": false}`），确认后才在 `ModelProfileOptions` 里加 `DisableThinking`。
- 测试：`Tests/Acceptance/AC09_LlamaCppChatModelTests.cs`（假 `HttpMessageHandler`）；`Tests/Live/LiveModelTests.cs` 加一条真实调用（`Category=Live`）。
- AC：AC-09。

### L-01 TextTokenizer（中英文分词）
- 章节：14（BM25）、8（记忆检索）、19（Jaccard）共用。
- 可写：`Core/Text/TextTokenizer.cs`
- 接口（骨架）：
  ```csharp
  public static class TextTokenizer
  {
      public static IReadOnlyList<string> Tokenize(string text);              // 保留重复，按出现顺序
      public static IReadOnlySet<string> UniqueTokens(string text);
  }
  ```
- 行为：
  - 拉丁字母和数字：连续的 `[A-Za-z0-9]` 为一个词，转小写；`refund-policy` → `refund`、`policy`；`HTTP2` → `http2`。
  - 中日韩字符（`\u4E00-\u9FFF`、`\u3400-\u4DBF`）：连续片段生成相邻二元组；`退款政策` → `退款`、`款政`、`政策`；单个汉字 `款` → `款`。
  - 其他字符（空白、标点）是分隔符；`null` 或空串 → 空列表。
  - 不去停用词（由调用方决定）。
- 不要做：不用正则以外的第三方库；不做词干化。
- AC：AC-22（分词条目）。预计 10 分钟。

### L-02 JsonExtraction
- 章节：附录 A（结构化输出）、18（剥离围栏后解析）。
- 可写：`Core/Prompts/JsonExtraction.cs`
- 接口：
  ```csharp
  public static class JsonExtraction
  {
      public static bool TryExtract(string text, out JsonNode? node, out string error);
      public static string StripCodeFence(string text);                     // 只去掉最外层 ``` 或 ```json 围栏
  }
  ```
- 行为：
  - 同 AC-37 的“JSON 提取”三条。
  - 优先取围栏内的内容；没有围栏时，从第一个 `{` 或 `[` 开始按括号配对（跳过字符串内的括号和转义引号）截取第一个完整的 JSON 值。
  - `"[1,2]"` → 数组；`"结果：{\"a\":\"x}y\"}"` → `{"a":"x}y"}`；`"{\"a\":"` → 失败，`error` 含 `不完整`；`"没有 JSON"` → 失败，`error` 含 `未找到`。
- AC：AC-37。预计 15 分钟。

### L-03 ToolArguments（参数解析与校验）
- 章节：5。
- 可写：`Core/Tools/ToolArguments.cs`
- 接口：
  ```csharp
  public sealed class ToolArguments
  {
      public static ToolArguments Parse(string argumentsJson);   // 空串视为 {}；非对象抛 ToolArgumentException
      public JsonObject Raw { get; }
      public IReadOnlyList<string> Validate(JsonObject parametersSchema);   // 返回错误列表，空表示通过
      public string GetRequiredString(string name);
      public string? GetOptionalString(string name);
      public int? GetOptionalInt(string name);
      public bool? GetOptionalBool(string name);
      public IReadOnlyList<string> GetStringList(string name);   // 缺省返回空列表
      public string ToCanonicalJson();                           // 键按字母序、无空白，供看门狗比较
  }
  public sealed class ToolArgumentException : Exception { }
  ```
- 行为：同 AC-03 的正例和反例 1、2；另外：
  - 支持的 schema 类型：`string`、`integer`、`number`、`boolean`、`array`（`items.type` 为 string 时检查每项）、`object`。
  - 错误信息格式：`缺少必填参数 'path'`、`参数 'path' 应为 string，实际为 number`、`参数 'mode' 的值 'x' 不在允许值 [a, b] 中`。
  - `ToCanonicalJson()`：`{"b":1,"a":{"d":2,"c":3}}` → `{"a":{"c":3,"d":2},"b":1}`。
- AC：AC-03。预计 20 分钟。

### L-04 AgentToolRegistry
- 可写：`Core/Tools/AgentToolRegistry.cs`
- 接口：
  ```csharp
  public sealed class AgentToolRegistry
  {
      public void Register(IAgentTool tool);                         // 同名抛 InvalidOperationException
      public bool TryGet(string name, out IAgentTool tool);
      public IReadOnlyList<IAgentTool> All { get; }                   // 按名称排序
      public IReadOnlyList<ToolSpec> GetSpecs();                      // 按名称排序
      public AgentToolRegistry Subset(IEnumerable<string> names);     // 不存在的名字抛 ArgumentException，信息列出名字
      public string RenderCatalogForJsonProtocol();                   // JSON 动作协议用的工具目录文本
  }
  ```
- 行为：同 AC-03 的“注册表”条目；目录文本格式：每个工具一段，`- <name>: <description>`，下一行 `  参数: path (string, 必填) - <说明>; start_line (integer, 可选) - <说明>`。
- AC：AC-03。预计 15 分钟。

### C-04 WorkspacePathResolver（cove）
- 理由：安全边界（0002 第 3 节第 3 条）。
- 文件：`Core/Tools/WorkspacePathResolver.cs`
- 接口：`public bool TryResolve(string relativeOrAbsolutePath, out string fullPath, out string error)`、`public string ToRelative(string fullPath)`。
- 要点：`Path.GetFullPath(Path.Combine(root, input))` 后做前缀比较（Windows 下忽略大小写，根路径末尾补分隔符）；拒绝 UNC、设备名（`CON`、`NUL`、`COM1`…）、`:` 出现在盘符以外位置（备用数据流）；对路径上已存在的每一级检查 `LinkTarget`，解析后的真实路径也必须在工作区内。
- 测试：`Tests/Acceptance/AC04_WorkspaceSandboxTests.cs`（联接用 `Directory.CreateSymbolicLink` 或 `mklink /J`，创建失败时该用例跳过并说明）。
- AC：AC-04。

### L-05 LegacyToolAdapter（旧工具适配）
- 章节：5。把已有的 `read`、`write`、`edit`、`search`、`note` 工具接到新契约，避免重写。
- 可写：`Core/Tools/LegacyToolAdapter.cs`
- 只读参考：`agent/src/AgentDemo.Core/Tools/ITool.cs`、`ReadTool.cs`、`WriteTool.cs`、`EditTool.cs`、`SearchTool.cs`、`NoteTool.cs`、`agent/src/AgentDemo.Core/Models/AgentAction.cs`
- 接口：
  ```csharp
  public sealed class LegacyToolAdapter : IAgentTool
  {
      public LegacyToolAdapter(ITool legacyTool, string name, string description, JsonObject parametersSchema, ToolRisk risk);
      public static IReadOnlyList<IAgentTool> CreateDefaults();   // read_file, write_file, edit_lines, search_files, note
  }
  ```
- 行为：
  - 参数映射：`path`→`AgentAction.Path`（先经 `context.Paths.TryResolve`，失败返回 `PermissionDenied`，不调用旧工具）；`content`→`Content`；`pattern`→`Pattern`；`read_file` 的 `start_line`/`line_count`→`StartLine`/`LineCount`。
  - `edit_lines`：旧 `EditTool` 要求 `Parameters["mode"]`（`agent/src/AgentDemo.Core/Tools/EditTool.cs:19-28`），这个值原本由解析器补上（`agent/src/AgentDemo.Core/Parser/ActionParser.cs:61-67`），适配器必须照做：同时有 `start` 和 `end` → `Parameters["start"]`、`Parameters["end"]` 设为整数、`Parameters["mode"] = "replace"`；只有 `after` → `Parameters["after"]`、`Parameters["mode"] = "insert"`；两者都没有或都有 → `InvalidArguments`，信息 `edit_lines 需要 start+end（替换）或 after（插入）其中一种`。例子：`a.txt` 三行 `x/y/z`，`edit_lines {"path":"a.txt","start":2,"end":2,"content":"Y"}` → 文件变为 `x/Y/z`。
  - `search_files`：`path` 缺省时用工作区根目录（旧 `SearchTool` 缺省搜进程当前目录，`agent/src/AgentDemo.Core/Tools/SearchTool.cs:26`）；输出里每行开头的绝对路径换成工作区相对路径（`/` 分隔），例如 `src/a.cs:3: foo`。
  - 旧 `ActionResult.Success == false` → `ToolResult.Fail(Failed, Error)`；错误信息含 `not found`（不区分大小写）时用 `NotFound`。
  - `AffectedFiles` 转为工作区相对路径。
  - 风险：`read_file`、`search_files`、`note` 为 `ReadOnly`；`write_file`、`edit_lines` 为 `Write`。
  - 例子：工作区有 `a.txt` 三行，`read_file {"path":"a.txt","start_line":2,"line_count":1}` → 输出只含第 2 行；`read_file {"path":"../x"}` → `PermissionDenied`。
- AC：AC-03、AC-04。预计 25 分钟。

### L-06 ListDirTool 与 ReadManyFilesTool
- 章节：5、附录 E（批量读文件）。
- 可写：`Core/Tools/Builtin/ListDirTool.cs`、`Core/Tools/Builtin/ReadManyFilesTool.cs`
- 接口：两个类都实现 `IAgentTool`（骨架里 `Name`、`Description`、`ParametersSchema`、`Risk` 已写好），只实现 `InvokeAsync`。
- 行为：同 AC-42 的前两条和反例；另外：
  - `list_dir` 参数 `path`（默认 `.`）、`max_entries`（默认 200）；超出时最后一行 `…（还有 N 项未列出）`。
  - `read_many_files` 参数 `paths`（字符串数组，1~20 个）、`max_total_chars`（默认 60000）；不存在的文件写 `=== b.txt ===\nERROR(NotFound)`。
- AC：AC-42。预计 20 分钟。

### L-07 ReplaceTextTool
- 章节：5、附录 E（精确编辑，替代按行号编辑，模型更不容易出错）。
- 可写：`Core/Tools/Builtin/ReplaceTextTool.cs`
- 行为：同 AC-42 的 `replace_text` 条目；`old` 为空 → `InvalidArguments`；读文件时识别原换行符，替换后按原换行符写回；`AffectedFiles` 为该文件；风险 `Write`。
- AC：AC-42。预计 15 分钟。

### L-08 ArithmeticEvaluator 与 CalculatorTool
- 章节：5（计算器工具）、17（PAL：用确定性计算代替模型心算）。
- 可写：`Core/Tools/Builtin/ArithmeticEvaluator.cs`、`Core/Tools/Builtin/CalculatorTool.cs`
- 接口：`public static bool TryEvaluate(string expression, out decimal value, out string error)`；工具名 `calculator`，参数 `expression`。
- 行为：同 AC-10；递归下降解析，优先级：括号 > 一元负号 > `^`（右结合）> `* / %` > `+ -`；`^` 的指数必须是 0~64 的整数；结果去掉多余的尾随零（`1.50` → `1.5`）；溢出（`10^64 * 10^64`）→ 失败，信息含 `溢出`。
- AC：AC-10。预计 20 分钟。

### L-09 PromptTemplate 与 PromptLibrary
- 章节：附录 A（提示存独立文件、提示里用变量）。
- 可写：`Core/Prompts/PromptTemplate.cs`、`Core/Prompts/PromptLibrary.cs`
- 接口：
  ```csharp
  public sealed class PromptTemplate
  {
      public PromptTemplate(string text);
      public IReadOnlyList<string> VariableNames { get; }
      public string Render(IReadOnlyDictionary<string, string> variables);   // 缺变量抛 PromptTemplateException
  }
  public sealed class PromptLibrary
  {
      public PromptLibrary(string? promptsDirectory, IReadOnlyDictionary<string, string> builtInDefaults);
      public PromptTemplate Get(string name);   // name 如 "system" 或 "roles/reviewer"，对应 <dir>/<name>.md
  }
  ```
- 行为：同 AC-37 的“模板”“提示库”；`{{{{` 不是变量（转义为字面 `{{`）；名称含 `..` → `ArgumentException`；文件和默认值都没有 → `KeyNotFoundException`，信息含名称。
- AC：AC-37。预计 20 分钟。

### L-10 StructuredOutputRunner
- 章节：附录 A（结构化输出 + 校验 + 修复重试）、1（步骤间结构化数据）。
- 可写：`Core/Prompts/StructuredOutputRunner.cs`
- 接口：
  ```csharp
  public sealed class StructuredOutputRunner
  {
      public StructuredOutputRunner(IChatModel model, int maxAttempts = 2);
      public Task<T> RunAsync<T>(IReadOnlyList<ChatMessage> messages, Func<T, IReadOnlyList<string>> validate, CancellationToken cancellationToken);
  }
  public sealed class StructuredOutputException : Exception { public string LastRawResponse { get; } }
  ```
- 行为：同 AC-37 的“结构化输出”；请求设 `JsonMode = true`；反序列化用 `JsonSerializerOptions`（`PropertyNameCaseInsensitive = true`，`JsonStringEnumConverter`）；修复提示格式：`上一次的回复不符合要求：<错误列表>。请只输出修正后的 JSON。`，并把上一次回复作为 assistant 消息放在修复提示前。
- 只读参考：`agent/src/AgentDemo.Core/Prompts/JsonExtraction.cs`（L-02）。
- AC：AC-37。预计 20 分钟。

---

## M2 运行时内核

### L-11 SystemPromptBuilder
- 章节：FAQ（优质系统提示五要素）、1（上下文工程）、附录 A。
- 可写：`Core/Prompts/SystemPromptBuilder.cs`
- 接口：
  ```csharp
  public sealed class SystemPromptBuilder
  {
      public SystemPromptBuilder WithRole(string roleAndGoal);
      public SystemPromptBuilder WithTools(string toolSection);          // 原生协议时写简短说明，JSON 协议时写目录
      public SystemPromptBuilder WithConstraints(IEnumerable<string> rules);
      public SystemPromptBuilder WithProcess(IEnumerable<string> steps);
      public SystemPromptBuilder WithExamples(IEnumerable<string> trajectories);
      public SystemPromptBuilder WithProjectInstructions(string? text);
      public SystemPromptBuilder WithMemories(IEnumerable<string> memories);
      public SystemPromptBuilder WithExperiences(IEnumerable<string> experiences);
      public string Build();
  }
  ```
- 行为：同 AC-37 的“系统提示”；段标题依次为 `# 角色与目标`、`# 工具`、`# 约束`、`# 工作流程`、`# 示例`、`# 项目说明`、`# 相关记忆`、`# 过往经验`；列表项以 `- ` 开头，流程步骤以 `1. ` 编号；空白项被忽略；没调用 `WithRole` 时 `Build()` 抛 `InvalidOperationException`。
- AC：AC-37。预计 15 分钟。

### L-12 JsonActionProtocol
- 章节：5、17（ReAct 文本轨迹），兼容不支持原生工具调用的模型。
- 可写：`Core/Runtime/JsonActionProtocol.cs`
- 接口：
  ```csharp
  public sealed record ParsedAction(IReadOnlyList<ToolCall> ToolCalls, string? FinalAnswer, string? Thought, string? ParseError);
  public static class JsonActionProtocol
  {
      public static ParsedAction Parse(string modelText, Func<string> newCallId);
      public static string FormatObservation(string toolName, ToolResult result);   // "观察：[read_file] …"
  }
  ```
- 行为：
  - 同 AC-02 的正例；支持三种写法：旧格式 `{"action":"read","path":"a.txt"}`（`read`→`read_file`，`write`→`write_file`，`search`→`search_files`，`note`→`note`；`edit` 带 `search`/`replace` 时→`replace_text`，参数改名为 `old`/`new`，带 `start`/`end` 或 `after` 时→`edit_lines`；其余字段原样作为参数）；新格式 `{"tool":"read_file","arguments":{...}}`；数组 `[{...},{...}]` 表示同一回合多个调用。例子：`{"action":"edit","path":"a.cs","search":"foo","replace":"bar"}` → `ToolCall("…","replace_text","{\"path\":\"a.cs\",\"old\":\"foo\",\"new\":\"bar\"}")`。
  - 结束：`{"action":"done","summary":"…"}` 或 `{"final_answer":"…"}` → `FinalAnswer`。
  - 可选字段 `thought`（ReAct 的“思考”）放进 `Thought`。
  - 解析失败：`ParseError` 为 `解析失败：<原因>。请只输出一个 JSON 对象，例如 {"tool":"read_file","arguments":{"path":"a.txt"}}`。
- 只读参考：`agent/src/AgentDemo.Core/Prompts/JsonExtraction.cs`、`agent/src/AgentDemo.Core/Parser/ActionParser.cs:18-70`（旧字段名）。
- AC：AC-02。预计 20 分钟。

### L-13 ErrorClassifier 与 RetryPolicy
- 章节：12。
- 可写：`Core/Resilience/ErrorClassifier.cs`、`Core/Resilience/RetryPolicy.cs`
- 接口：
  ```csharp
  public enum ErrorCategory { Transient, Permanent, Fatal }
  public static class ErrorClassifier { public static ErrorCategory Classify(Exception exception); }
  public sealed class RetryPolicy
  {
      public RetryPolicy(int maxAttempts, TimeSpan baseDelay, double jitterRatio, Func<TimeSpan, CancellationToken, Task> delay, Random random);
      public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, Action<int, Exception>? onRetry, CancellationToken cancellationToken);
  }
  ```
- 行为：
  - 分类：`ModelCallException` 状态码 408、429、500、502、503、504、超时、连接失败 → `Transient`；其他 4xx → `Permanent`；`OperationCanceledException` → `Fatal`；`IOException` → `Transient`；`ArgumentException`、`JsonException`、`InvalidOperationException` → `Permanent`；其余 → `Permanent`。
  - 重试：同 AC-20 的“重试”“不重试”；第 n 次重试的等待 = `baseDelay × 2^(n-1) × (1 ± jitterRatio)`（`random.NextDouble()` 映射到区间）；`maxAttempts` 包含第一次；最后一次失败抛出原异常；`onRetry(第几次, 异常)` 在每次等待前调用。
- AC：AC-20。预计 20 分钟。

### L-14 FailedCallLedger 与 Watchdog
- 章节：12（避免重复无效操作）、9（SICA 的监督者检测循环和停滞）。
- 可写：`Core/Resilience/FailedCallLedger.cs`、`Core/Runtime/Watchdog.cs`
- 接口：
  ```csharp
  public sealed class FailedCallLedger
  {
      public bool HasFailedBefore(string toolName, string canonicalArgumentsJson);
      public void RecordFailure(string toolName, string canonicalArgumentsJson, string error);
      public string? GetPreviousError(string toolName, string canonicalArgumentsJson);
  }
  public enum WatchdogVerdict { Continue, Warn, Stop }
  public sealed record WatchdogDecision(WatchdogVerdict Verdict, string? Reason, string? Message);
  public sealed class Watchdog
  {
      public Watchdog(int warnAfterRepeats = 3, int stopAfterRepeats = 5, int stopAfterTurnsWithoutProgress = 6);
      public WatchdogDecision ObserveTurn(IReadOnlyList<(string ToolName, string CanonicalArguments, bool Success)> calls);
  }
  ```
- 行为：同 AC-16；另外：`Warn` 的 `Message` 为 `你已重复同一调用 <tool> <n> 次，请换一种方法或结束任务。`；`Stop` 的 `Reason` 为 `repeated_call` 或 `no_progress`；一个回合里没有任何工具调用不计入“无进展”（那是最终回答）。
- AC：AC-16、AC-20（相同失败）。预计 20 分钟。

### L-15 FileCheckpoint
- 章节：12（状态回滚）、18（检查点与回滚）。
- 可写：`Core/Resilience/FileCheckpoint.cs`
- 接口：
  ```csharp
  public sealed class FileCheckpoint
  {
      public FileCheckpoint(string backupDirectory);
      public Task SaveBeforeWriteAsync(string fullPath, CancellationToken cancellationToken);   // 每个文件只备份第一次
      public Task<IReadOnlyList<string>> RollbackAsync(CancellationToken cancellationToken);   // 返回恢复或删除的文件
      public void Commit();                                                                     // 清空记录，删除备份目录
  }
  ```
- 行为：同 AC-20 的“回滚”；原来不存在的文件回滚时删除；备份文件名用原路径的 SHA-256 前 16 位十六进制，另存 `manifest.json`（原路径 → 备份名或“原本不存在”）；回滚两次的第二次不做任何事。
- AC：AC-20。预计 20 分钟。

### L-16 ApprovalPolicy
- 章节：13（HITL 与 human-on-the-loop 策略）、18（工具使用限制）。
- 可写：`Core/Safety/ApprovalPolicy.cs`
- 接口：
  ```csharp
  public enum ApprovalDecision { Allow, Ask, Deny }
  public sealed class ApprovalPolicy
  {
      public ApprovalPolicy(ApprovalOptions options, bool autoApprove);
      public ApprovalDecision Decide(string toolName, ToolRisk risk, ToolArguments arguments);
      public void RememberAllowAlways(string toolName);
  }
  ```
- 行为：同 AC-21 的“审批”和反例；规则按配置顺序匹配，第一条命中生效；规则可选 `ArgumentContains`（如 `{"Tool":"run_command","ArgumentContains":"git push","Decision":"Deny"}`）；`ReadOnly` 无规则时 `Allow`；`Write`/`Execute`/`External` 无规则时用对应的默认值；`autoApprove` 把 `Ask` 变成 `Allow`，不影响 `Deny`。
- AC：AC-21。预计 15 分钟。

### C-05 AgentRuntime 与 ToolExecutor（cove）
- 理由：内核、并发、跨模块（0002 第 3 节第 2、4 条）。
- 文件（新建）：`Core/Runtime/RunModels.cs`（0001 第 3 节的运行时契约、`UnlimitedBudget`、`NoopHooks`）、`Core/Runtime/AgentRuntime.cs`、`Core/Runtime/ToolExecutor.cs`、`Core/Runtime/AgentRuntimeDependencies.cs`（依赖集合：模型、工具注册表、选项、钩子、预算、Trace、用户交互、路径解析器、时间、等待函数）。
- 内容：0001 第 4 节第 3 步全部；本卡先接入 L-11~L-16 的组件，护栏、记忆、预算、档位选择以接口或空实现占位，后续卡接入。
- 测试：`Tests/Acceptance/AC01_ReactObservationTests.cs`、`AC02_JsonActionRuntimeTests.cs`、`AC07_ParallelReadOnlyToolsTests.cs`、`AC16_WatchdogRuntimeTests.cs`、`AC20_RecoveryRuntimeTests.cs`、`AC21_ApprovalRuntimeTests.cs`。
- AC：AC-01、AC-02、AC-07（运行时部分）、AC-16、AC-20（运行时部分）、AC-21（审批部分）。

### L-17 RuleRouter 与 LlmRouter
- 章节：2。
- 准备（cove）：`Core/Routing/IRouter.cs`（`IRouter`、`RouteDecision(string Route, string Source, string? Reason)`）、`Core/Routing/CompositeRouter.cs`（先规则后 LLM，由 cove 写完）。
- 可写：`Core/Routing/RuleRouter.cs`、`Core/Routing/LlmRouter.cs`
- 接口：
  ```csharp
  public sealed class RuleRouter : IRouter
  {
      public RuleRouter(IEnumerable<(string Pattern, string Route)> rules);   // Pattern 为正则，忽略大小写
      public Task<RouteDecision?> RouteAsync(string input, CancellationToken cancellationToken);   // 未命中返回 null
  }
  public sealed class LlmRouter : IRouter
  {
      public LlmRouter(IChatModel model, IReadOnlyDictionary<string, string> routeDescriptions, string fallbackRoute);
      public Task<RouteDecision?> RouteAsync(string input, CancellationToken cancellationToken);   // 总是返回非 null
  }
  ```
- 行为：同 AC-06 的正例 1、2 和反例；LLM 提示词列出每个候选路由及说明，要求“只输出一个路由名”；回复先剥离 `<think>…</think>`、引号、句号和首尾空白，再转小写后与候选名（候选名也按小写比较）匹配；正则超时 100 ms（`RegexOptions` + 超时参数），超时视为未命中。
- AC：AC-06。预计 20 分钟。

### L-18 PromptChain
- 章节：1。
- 可写：`Core/Chains/PromptChain.cs`
- 接口：
  ```csharp
  public sealed record ChainStep(string Name, string PromptTemplate, Func<string, IReadOnlyList<string>>? Validate = null, bool JsonMode = false);
  public sealed record FunctionStep(string Name, Func<IReadOnlyDictionary<string, string>, string> Run);   // 确定性步骤
  public sealed record ChainResult(bool Success, IReadOnlyDictionary<string, string> Outputs, string? FailedStep, string? Error);
  public sealed class PromptChain
  {
      public PromptChain(IChatModel model, int maxAttemptsPerStep = 2);
      public PromptChain AddStep(ChainStep step);
      public PromptChain AddFunction(FunctionStep step);
      public Task<ChainResult> RunAsync(IReadOnlyDictionary<string, string> inputs, CancellationToken cancellationToken);
  }
  ```
- 行为：同 AC-05；模板变量可以引用输入和此前任何步骤的名字（`{{extract}}`）；用 `PromptTemplate` 渲染（L-09）；重试提示：`上一次输出未通过校验：<错误>。请修正后重新输出。`；`FunctionStep` 抛异常 → 该步失败；步骤名重复 → `AddStep` 抛 `ArgumentException`。
- AC：AC-05。预计 20 分钟。

### L-19 ReflectionLoop 与 LlmCritic
- 章节：4（生产者-评审者）、11（目标作为评估基准）。
- 准备（cove）：`Core/Reflection/ICritic.cs`（`ICritic`、`CritiqueResult(bool Approved, IReadOnlyList<string> Issues, string? Reasoning)`）、`Core/Reflection/IProducer.cs`。
- 可写：`Core/Reflection/ReflectionLoop.cs`、`Core/Reflection/LlmCritic.cs`
- 接口：
  ```csharp
  public sealed record ReflectionResult(string FinalDraft, bool Approved, int Iterations, IReadOnlyList<string> OpenIssues, IReadOnlyList<CritiqueResult> History);
  public sealed class ReflectionLoop
  {
      public ReflectionLoop(IProducer producer, ICritic critic, int maxIterations = 3);
      public Task<ReflectionResult> RunAsync(string task, CancellationToken cancellationToken);
  }
  public sealed class LlmCritic : ICritic
  {
      public LlmCritic(IChatModel model, string criticRolePrompt);   // 例如“你是一名资深软件工程师，负责代码审查”
      public Task<CritiqueResult> CritiqueAsync(string task, string draft, CancellationToken cancellationToken);
  }
  ```
- 行为：同 AC-08；生产者第 n 轮（n ≥ 2）的输入 = 任务 + 上一版草稿 + `评审意见：` 列表；`LlmCritic` 要求 JSON `{"approved":bool,"issues":[string],"reasoning":string}`，解析用 `JsonExtraction`；`approved` 为真但 `issues` 非空时视为未通过。
- AC：AC-08。预计 20 分钟。

### L-20 Plan 模型操作与 PlanParser
- 章节：6。
- 准备（cove）：`Core/Planning/Plan.cs`（`Plan`、`PlanStep { Id, Description, DependsOn, AcceptanceCriteria, Status, Result, Error }`、`PlanStepStatus { Pending, InProgress, Done, Failed, Skipped }`，方法签名留给本卡）。
- 可写：`Core/Planning/Plan.cs`（只实现方法体）、`Core/Planning/PlanParser.cs`
- 接口：
  ```csharp
  // Plan 上的方法
  public IReadOnlyList<PlanStep> NextReadySteps();          // 依赖全部 Done 的 Pending 步骤，按 Id 顺序
  public void MarkDone(string stepId, string result);
  public void MarkFailed(string stepId, string error);
  public bool IsComplete { get; }                            // 全部 Done 或 Skipped
  public Plan ReplaceRemaining(IReadOnlyList<PlanStep> newSteps);   // 保留 Done 的步骤
  public string Render();                                    // 给模型看的计划文本，含状态标记 [x] [ ] [!]
  // PlanParser
  public static bool TryParse(JsonNode json, string goal, out Plan plan, out string error);
  ```
- 行为：同 AC-11 的正例、重规划（保留已完成步骤）和反例中的“依赖不存在、有环”；JSON 格式 `{"goal":"…","steps":[{"id":"1","description":"…","depends_on":[],"acceptance":["…"]}]}`，`acceptance` 可选（步骤自己的验收标准，即第 19 章的“子合约”，C-14 接入 `GoalMonitor`），解析到 `PlanStep.AcceptanceCriteria`；`id` 重复 → 错误；步骤数超过 20 → 错误。
- AC：AC-11。预计 25 分钟。

### L-21 LlmPlanner
- 章节：6（规划、用户审阅修改、重规划）。
- 可写：`Core/Planning/LlmPlanner.cs`
- 接口：
  ```csharp
  public sealed class LlmPlanner
  {
      public LlmPlanner(IChatModel model, PromptLibrary prompts, ITraceSink trace, string runId);
      public Task<Plan> CreatePlanAsync(string goal, IReadOnlyList<string> constraints, CancellationToken cancellationToken);
      public Task<Plan> ReplanAsync(Plan current, string failedStepId, string failureReason, CancellationToken cancellationToken);
  }
  ```
- 行为：同 AC-11 的反例中的“重试 1 次仍失败则退化为单步计划”，退化时写一条 `TraceKinds.Plan` 事件，`Data["event"] = "plan_fallback"`、`Data["error"]` 为最后一次的解析错误；用 `StructuredOutputRunner`（L-10）；提示词模板名 `planner`、`replanner`（变量 `goal`、`constraints`、`plan`、`failure`）；重规划请求的约束列表追加 `步骤 <id> 失败：<原因>`。
- AC：AC-11。预计 20 分钟。

### C-06 计划执行与路由接入（cove）
- 文件：`Core/Runtime/PlanRunner.cs`（计划审批、逐步执行：每步是一次子运行，输入含计划全文和当前步骤；失败后重规划，最多 `MaxReplans`）、修改 `Core/Runtime/AgentRuntime.cs`（路由结果选择工具子集和档位；`run --plan` 走 PlanRunner；固定工作流和规划模式由路由决定，对应书中“方法已知用工作流”的取舍）。
- 提示词文件：`agent/prompts/planner.md`、`replanner.md`、`router.md`（cove 写）。
- 测试：`AC11_PlanRunnerTests.cs`、`AC06_RoutingIntegrationTests.cs`。
- AC：AC-06、AC-11。

### C-07 CLI v1（cove）
- 文件：重写 `Cli/Program.cs` 为命令分发（`run`、`chat`、`plan`；无参数进入 `chat`）；新建 `Cli/ConsoleUserInteraction.cs`（审批提示 `[y]允许 / [n]拒绝 / [a]总是允许`，问答，通知）；新建 `Core/Llm/ReplayChatModel.cs`（读取 `--model-script` 文件，格式与 `ScriptedChatModel` 相同，脚本用完抛异常，CLI 转为退出码 2）。
- 修改：`AgentDemo.Cli.csproj` 把 `agent/prompts/**` 复制到输出目录；`AgentDemo.Tests.csproj` 加对 CLI 项目的引用（C-07 之后的 CLI 测试都依赖它，C-21 不再重复）。
- 测试：`Tests/Live/AC39_LiveSmokeTests.cs`（Live）；`Tests/Acceptance/AC38_CliReplayTests.cs` 的第一个用例（`run` 命令 + 回放）。
- 完成后：运行一次 AC-39，结果记入 0009。
- AC：AC-38（部分）、AC-39。

---

## M3 会话、状态、长期记忆、经验、上下文

### L-22 SessionState（状态作用域）
- 章节：8（ADK State 的 `user:`、`app:`、`temp:` 前缀）。
- 准备（cove）：`Core/Memory/SessionModels.cs`（`Session { Id, AppName, UserId, Events, LastUpdateTime }`、`SessionEvent { Id, Author, Timestamp, Content, StateDelta }`）、`Core/Memory/ISessionService.cs`。
- 可写：`Core/Memory/SessionState.cs`
- 接口：
  ```csharp
  public sealed class SessionState
  {
      public const string UserPrefix = "user:", AppPrefix = "app:", TempPrefix = "temp:";
      public SessionState(IReadOnlyDictionary<string, string> sessionScope, IReadOnlyDictionary<string, string> userScope, IReadOnlyDictionary<string, string> appScope);
      public string? Get(string key);                      // 按前缀到对应作用域取
      public IReadOnlyDictionary<string, string> View();   // 合并视图（带前缀的键）
      public SessionState ApplyDelta(IReadOnlyDictionary<string, string?> delta);   // 返回新对象；值为 null 表示删除
      public SessionState WithoutTemp();
      public IReadOnlyDictionary<string, string> SessionScope { get; }   // 不含 temp:
      public IReadOnlyDictionary<string, string> UserScope { get; }
      public IReadOnlyDictionary<string, string> AppScope { get; }
  }
  ```
- 行为：同 AC-13 的正例和反例（不可变：返回的字典是副本）；`user:lang` 在 `UserScope` 里存为 `lang`（去前缀），`View()` 里显示为 `user:lang`；`temp:` 值在 `ApplyDelta` 后可读，`WithoutTemp()` 后消失。
- AC：AC-13。预计 20 分钟。

### L-23 InMemorySessionService
- 可写：`Core/Memory/InMemorySessionService.cs`
- 接口（`ISessionService`）：`CreateAsync(appName, userId, sessionId?)`、`GetAsync(appName, userId, sessionId)`、`ListAsync(appName, userId)`、`AppendEventAsync(session, SessionEvent)`（应用 `StateDelta`，写入作用域，更新 `LastUpdateTime`，返回新的 `Session`）、`DeleteAsync(...)`、`GetStateAsync(session)`。
- 行为：同 AC-13；`sessionId` 为空时生成 GUID；重复创建同一 ID → `InvalidOperationException`；`temp:` 不落入存储；`ConcurrentDictionary` 保存，`AppendEventAsync` 对同一会话加锁（`lock` 一个按会话 ID 取的对象即可，cove 审查）。
- AC：AC-13。预计 20 分钟。

### L-24 JsonFileSessionService
- 可写：`Core/Memory/JsonFileSessionService.cs`
- 行为：与 L-23 相同的契约，存储位置见 0001 第 6 节；写文件先写 `<文件>.tmp` 再 `File.Move(overwrite: true)`；JSON 用缩进格式，`DateTimeOffset` 用 ISO 8601；读到损坏的文件 → 抛 `InvalidDataException`，信息含文件路径；同 AC-13 的“持久化”。
- 只读参考：`agent/src/AgentDemo.Core/Memory/InMemorySessionService.cs`（L-23）。
- AC：AC-13。预计 25 分钟。

### L-25 JsonMemoryStore（长期记忆）
- 章节：8（语义/情景/程序记忆；LangGraph Store 的命名空间 + 键）。
- 准备（cove）：`Core/Memory/MemoryModels.cs`（`MemoryKind { Semantic, Episodic, Procedural }`、`MemoryRecord { Namespace(string[]), Key, Value, Kind, CreatedAt, UpdatedAt, History }`、`MemorySearchHit(MemoryRecord Record, double Score)`）、`Core/Memory/IMemoryStore.cs`。
- 可写：`Core/Memory/JsonMemoryStore.cs`
- 接口：`PutAsync(namespace, key, value, kind)`、`GetAsync(namespace, key)`、`SearchAsync(namespace, query, topK, kind?)`、`DeleteAsync(namespace, key)`、`ListAsync(namespace)`；构造参数是文件路径和 `TimeProvider`。
- 行为：同 AC-14 的正例和冲突；搜索分数 = 查询与“键 + 值”的 `TextTokenizer.UniqueTokens` 交集大小 / 查询词数；分数 0 不返回；同分按 `UpdatedAt` 新的在前；命名空间比较逐段精确匹配；`History` 最多保留 10 条。
- AC：AC-14。预计 25 分钟。

### L-26 MemoryTools
- 章节：8、附录 E（记忆工具跨会话）。
- 可写：`Core/Tools/Builtin/MemoryTools.cs`（两个类：`SaveMemoryTool`、`RecallMemoryTool`）
- 行为：`save_memory {"key","value","kind"}`，命名空间 `(userId, "memories")`（`userId` 从 `context.State` 的 `user:id` 取，缺省 `local`）；`kind = procedural` 时调用 `context.User.RequestApprovalAsync`，拒绝 → `DeniedByUser`；`recall_memory {"query","top_k"}` 返回 `- [kind] key: value`（每行一条），无结果返回 `没有相关记忆`；同 AC-14 的“程序记忆”。
- AC：AC-14。预计 20 分钟。

### L-27 MemoryExtractor
- 章节：8（Memory Bank：从对话中异步提取事实，整合解决矛盾）。
- 可写：`Core/Memory/MemoryExtractor.cs`
- 接口：`public MemoryExtractor(IChatModel model, IMemoryStore store, PromptLibrary prompts, ITraceSink trace, string runId)`；`public Task<int> ExtractAndStoreAsync(IReadOnlyList<SessionEvent> events, string userId, CancellationToken cancellationToken)`（返回存入条数）。
- 行为：同 AC-14 的“提取”；回复无法解析时写一条 `TraceKinds.Memory` 事件，`Data["event"] = "extract_failed"`，返回 0；提示词模板名 `memory_extractor`；只发最近 20 条事件；`kind` 缺省 `semantic`；值与已有记录相同则不写（不产生历史）。
- AC：AC-14。预计 20 分钟。

### L-28 ExperienceStore
- 章节：9（基于记忆的学习：存储问题与成功方案，参考成功模式、避免已知陷阱）。
- 可写：`Core/Learning/ExperienceStore.cs`
- 接口：
  ```csharp
  public sealed record Experience(string Id, string Task, bool Success, IReadOnlyList<string> ToolsUsed, string Summary, string? Lesson, int Feedback, DateTimeOffset At);
  public sealed class ExperienceStore
  {
      public ExperienceStore(string filePath, TimeProvider timeProvider);
      public Task RecordAsync(Experience experience, CancellationToken cancellationToken);
      public Task<IReadOnlyList<Experience>> FindSimilarAsync(string task, int topK, double minSimilarity, CancellationToken cancellationToken);
      public Task SetFeedbackAsync(string experienceId, int feedback, CancellationToken cancellationToken);
      public static string FormatForPrompt(IReadOnlyList<Experience> experiences);
  }
  ```
- 行为：同 AC-15；相似度用 `TextTokenizer.UniqueTokens` 的 Jaccard；`FormatForPrompt` 分“成功经验”“失败教训”两组，每条一行 `- <任务>：<摘要>（工具：a, b）`；反馈为负的成功经验排在同分的正面经验之后。
- AC：AC-15。预计 20 分钟。

### L-29 ProjectInstructions
- 章节：附录 B/E（项目“记忆库”、约束文件注入）。
- 可写：`Core/Memory/ProjectInstructions.cs`
- 接口：`public static string? Load(string workspaceRoot, IReadOnlyList<string> fileNames, int maxCharacters = 8000)`。
- 行为：同 AC-42 的“项目说明”；按 `fileNames` 顺序取第一个存在的文件；截断时末尾加 `…（已截断，原文 N 字符）`；文件读失败返回 null。
- AC：AC-42。预计 10 分钟。

### L-30 ContextWindowPolicy
- 章节：8（短期记忆总结旧片段）、16（上下文修剪与摘要）。
- 可写：`Core/Memory/ContextWindowPolicy.cs`
- 接口：
  ```csharp
  public sealed class ContextWindowPolicy
  {
      public ContextWindowPolicy(int contextWindowTokens, double threshold, int keepRecentMessages = 4);
      public static int EstimateTokens(ChatMessage message);       // (内容长度 + 工具调用参数长度) / 2，向上取整，至少 1
      public Task<IReadOnlyList<ChatMessage>> ApplyAsync(IReadOnlyList<ChatMessage> messages, Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<string>> summarize, CancellationToken cancellationToken);
  }
  ```
- 行为：同 AC-43；摘要消息角色 `User`，内容以 `[此前对话摘要] ` 开头；保留区如果以 `Tool` 消息开头，向前扩展到对应的助手消息；第一条系统消息永远保留。
- 只读参考：`agent/src/AgentDemo.Core/Engine/ContextManager.cs`（旧实现思路）。
- AC：AC-43。预计 20 分钟。

### C-08 记忆接入运行时与 CLI（cove）
- 内容：运行开始时加载会话历史、召回记忆（`MaxRecalledMemories`）、相似经验（`MaxExperienceExamples`）和项目说明，经 `SystemPromptBuilder` 注入；`PersonalizationHook : IAgentHooks`（第 13 章 `before_model` 回调的对应物）在 `BeforeModelAsync` 里把会话状态中 `user:` 作用域的 `name`、`preferences`、`language` 拼成一段“用户信息”追加到系统消息；每回合把用户输入、助手回复、工具结果作为 `SessionEvent` 追加；`chat` 结束时调用 `MemoryExtractor`；运行结束写经验；`ContextWindowPolicy` 接入回合循环（摘要函数用 `fast` 档位）；CLI `memory list`、`memory search`。
- 测试：`AC13_SessionIntegrationTests.cs`、`AC14_MemoryIntegrationTests.cs`、`AC15_ExperienceIntegrationTests.cs`、`AC21_PersonalizationHookTests.cs`（状态里有 `user:name = 小王` → 模型收到的系统消息含 `小王`）。
- AC：AC-13、AC-14、AC-15、AC-21（个性化）、AC-43（集成）。
- 里程碑结束：按 0002 第 7 节做里程碑 AI 审查后推送（M0~M10 每个里程碑都一样，下文不再重复）。
