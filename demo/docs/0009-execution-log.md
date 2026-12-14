# 0009 执行记录

> 迁移说明（2026-12-14）：示例项目已移到独立仓库 [`liuzhixin405/agent-csharp`](https://github.com/liuzhixin405/agent-csharp)。下文中的 `agent/...` 指该仓库中的对应路径（`agent/X` → `X`），历史命令和记录按当时的位置保留。

- 状态：已完成（2026-12-13：M0～M10 全部卡片完成；0008 里审查发现的缺陷 D-10、D-17～D-21 已修复；独立 AI 审查通过；验收对照见第 6 节）
- 日期：2026-12-11（创建），2026-12-13（完成）
- 关联：0002 第 5.6 节第 10 项（每张卡记一行）、第 5.7 节（接手记录）、第 4.2 节（越权记录）、第 4.3 节 K3（测试更正记录）

## 1. 环境记录（C-00 填写）

| 项目 | 结果 | 日期 |
|---|---|---|
| cove-lite.exe 路径和版本 | `D:/envpath/cove-lite.exe`（用户级环境变量 `COVE_LITE_EXE`，bash 里不继承，使用时显式写路径）；版本号未记录 | 2026-12-11 |
| llama-server 地址、模型别名、`n_ctx`、槽位数 | `http://127.0.0.1:8080`，`qwen4-35b-a3b`，`n_ctx` 65536，1 个槽位（cove-lite 会话日志首行同样报告） | 2026-12-11 |
| 模拟 cove-lite 检查环境的构建和测试结果 | 原有 68 个测试通过；C-02、C-04 之后 97 个通过；构建 0 警告 | 2026-12-11 |
| 试用卡（L-01）的会话 ID 和结果 | `20261211-095755-cd11`，退出码 0，约 2 分钟，构建和 `Card=L-01` 测试通过 | 2026-12-11 |

## 2. 卡片执行记录

执行者：`cove-lite` / `cove` / `cove-lite→cove`（cove-lite 开始，cove 接手）。用时一栏为单次会话的墙钟时间，“—”表示当时没有记录。“提交”一栏写“未提交”的行，全部改动在 2026-12-13 审查通过后一次提交（见第 4 节）。

| 卡号 | 执行者 | 会话 ID | 退出码 | 用时（分钟） | 审查发现与 cove 的修改 | 提交 | 日期 |
|---|---|---|---|---|---|---|---|
| C-00～C-02、C-04 | cove | — | — | — | 文档 0001～0009、契约、配置、测试设施、路径沙箱；`ApprovalDecision` 放在 `Safety/ApprovalDecision.cs`（见第 3 节） | 未提交 | 2026-12-11 |
| C-03 | cove | — | — | — | `LlamaCppChatModel`；用 `JsonObject` 直接构建请求，没有建 `OpenAiWireModels.cs`（与 0005 的偏差）；首次测试发现 JSON 把 `+` 转义成 `\u002B`，改用宽松编码；Live 冒烟 2 个测试已通过 | 未提交 | 2026-12-11 |
| L-01 | cove-lite | 20261211-095755-cd11 | 0 | 2 | 审查通过 | 未提交 | 2026-12-11 |
| L-02 | cove-lite | 20261211-102017-218a | 0 | 4 | 审查通过；小瑕疵：用抛出再捕获异常表示“JSON 不完整”，不返工 | 未提交 | 2026-12-11 |
| L-03 | cove-lite→cove | 20261211-102412-058a | 3 → 续跑后 0 | — | 首次回复被截断两次；续跑通过。审查发现 2 个 bug（见第 3 节），补 7 个测试后返工 L-03b | 未提交 | 2026-12-11 |
| L-03b | cove-lite | 20261211-104019-a340 | 0 | — | 返工通过；留下 1 条空引用警告 | 未提交 | 2026-12-11 |
| L-03c | cove-lite | 20261211-151517-00fa | 0 | 2.6 | 消除空引用警告；构建 0 警告 | 未提交 | 2026-12-11 |
| L-04 | cove-lite | 20261211-102751-702c | 0 | — | 审查通过 | 未提交 | 2026-12-11 |
| L-05 | cove-lite | 20261211-105319-1fa5 | 0 | — | 审查发现自写取值方法、缺 `path` 的错误类型不对；返工 L-05b | 未提交 | 2026-12-11 |
| L-05b | cove-lite | 20261211-144517-9780 | 0 | — | 改用 `ToolArguments` 取值，缺 `path` 返回 `InvalidArguments` | 未提交 | 2026-12-11 |
| L-05c | cove-lite | 20261211-151756-0bb2 | 0 | 2.3 | 搜索结果只转换路径部分的反斜杠，代码内容保持原样 | 未提交 | 2026-12-11 |
| L-06 | cove-lite | 20261211-110142-56f0 | 0 | 6.4 | 审查发现截断判断边界错误、缺参数校验；返工 L-06b | 未提交 | 2026-12-11 |
| L-06b | cove-lite | 20261211-144008-2737 | 0 | — | 边界改为 `>`；`max_entries`、`max_total_chars` 必须大于 0 | 未提交 | 2026-12-11 |
| L-07 | cove-lite | 20261211-145358-712b | 0 | — | 审查发现改写后丢失 UTF-8 BOM；返工 L-07b | 未提交 | 2026-12-11 |
| L-07b | cove-lite | 20261211-152017-a6be | 0 | 4.0 | 保留 BOM；`old` 为空的检查提前到文件检查之前 | 未提交 | 2026-12-11 |
| L-08 | cove-lite | 20261211-145849-7ca4 | 3 → 续跑后 0 | 4.2（续跑） | 首次回复被截断两次；续跑通过。审查发现失败时 `value` 残留、一行多语句、变量名缩写；返工 L-08b | 未提交 | 2026-12-11 |
| L-08b | cove-lite | 20261211-161932-934d | 0 | 11.2 | 逐语句展开，文法写进注释，失败时 `value` 为 0 | 未提交 | 2026-12-11 |
| L-09 | cove-lite | 20261211-152416-3857 | 0 | 4.7 | 审查发现扫描逻辑重复、绝对路径名可逃出提示目录；返工 L-09b | 未提交 | 2026-12-11 |
| L-09b | cove-lite | 20261211-163047-fcb7 | 0 | 5.4 | 抽出 `Tokenize`；拒绝空名和绝对路径名 | 未提交 | 2026-12-11 |
| L-10 | cove-lite | 20261211-152857-d9a0 | 0 | 4.9 | 审查通过；小问题：`maxAttempts` 未校验，暂缓 | 未提交 | 2026-12-11 |
| L-11 | cove-lite | 20261211-153350-5161 | 0 | 4.1 | 审查通过 | 未提交 | 2026-12-11 |
| L-12 | cove-lite | 20261211-153756-ea0f | 0 | 12.7 | 审查发现字段类型不对时抛 .NET 异常；返工 L-12b | 未提交 | 2026-12-11 |
| L-12b | cove-lite | 20261211-163611-7407 | 0 | 15.4 | 新增 `ReadString`，`Parse` 不再抛异常 | 未提交 | 2026-12-11 |
| L-13 | cove-lite | 20261211-155040-8207 | 0 | 5.0 | 审查通过；`using` 放在命名空间之后，属风格小问题，不返工 | 未提交 | 2026-12-11 |
| L-14 | cove-lite→cove | 20261211-155539-084b | 0 | 4.0 | 两个文件写入了孤立的 CR 换行，cove 规范成 CRLF；逻辑审查通过 | 未提交 | 2026-12-11 |
| L-15 | cove-lite | 20261211-155940-ba9f | 0 | 4.7 | 审查通过 | 未提交 | 2026-12-11 |
| L-16 | cove-lite | 20261211-160423-3e99 | 0 | 5.5 | 审查通过 | 未提交 | 2026-12-11 |
| C-05 | cove | — | — | — | `RunModels`、`AgentRuntimeDependencies`、`RunTracer`、`ToolExecutor`、`AgentRuntime`；6 个验收测试类共 51 个测试（AC-01：19，AC-02：6，AC-07：4，AC-16：3，AC-20：11，AC-21：8）。做了 5 个变异检查（并行上限、失败登记、回滚、审批、看门狗），测试都能抓住；偏差见第 3 节 | 未提交 | 2026-12-11 |
| C-05 审查修复 | cove | — | — | — | 独立 AI 审查（只读 review 子 agent）发现严重 1、一般 4，另有若干小问题和 1 个不可能失败的测试，均已核实。修复：兜底异常也返回 `Failed`（`internal_error`）并回滚、回滚本身出错不再抛出；并行批次里只有工具本身并行，钩子、预算、Trace 按调用顺序串行；回滚只由“执行过且失败”的调用触发；中途结束时补齐未回复的 tool_calls；原生协议的 id 缺失或重复时自动生成；工具内部超时按 Transient 处理；`NoteTool` 加锁。新增 7 个测试并替换 1 个弱测试，7 个变异检查都被抓住。`[]` 被当成完成的问题交 L-12c 返工；`.agent` 备份能被搜索到的问题记入 0008 | 未提交 | 2026-12-11 |
| L-12c | cove-lite | 20261212-012556-6ae8 | 0 | 2.7 | `ParseArray` 遇到空数组 `[]` 改为解析错误（原来被运行时当成完成）；审查通过 | 未提交 | 2026-12-12 |
| L-17 | cove-lite | 20261212-012832-546e | 0 | 12.3（续跑 2 次） | 行为通过；审查发现 `RuleRouter` 字段与注释之间缺空行、`LlmRouter` 变量名缩写；返工 L-17b | 未提交 | 2026-12-12 |
| L-17b | cove-lite→cove | 20261212-031052-fab9 | 3（续跑 2 次仍失败） | 20.8 | 整理做对了，但把 `<think>.*?</think>` 改成一串凭空编出来的模式，2 个测试变红；cove 一行改回，并记入第 3 节 | 未提交 | 2026-12-12 |
| L-18 | cove-lite | 20261212-014053-1104 | 0 | 6.9 | 行为通过；`AddStep` 与 `AddFunction` 的重名检查重复；返工 L-18b | 未提交 | 2026-12-12 |
| L-18b | cove-lite | 20261212-033137-5c9f | 0 | 3.1 | 抽出 `Add` 和 `BuildRetryMessages`；审查通过 | 未提交 | 2026-12-12 |
| L-19 | cove-lite | 20261212-014746-ecca | 0 | 7.9 | 行为通过；`LlmCritic.ParseCritique` 有 7 处相同的返回；返工 L-19b | 未提交 | 2026-12-12 |
| L-19b | cove-lite→cove | 20261212-033444-275d | 0 | 2.6 | 拆成 `TryReadVerdict` 等小方法、统一用 `Unreadable`；cove 把常量挪到类顶部 | 未提交 | 2026-12-12 |
| L-20 | cove-lite | 20261212-015543-af32 | 0 | 17.8（续跑 1 次） | 行为通过；`PlanParser` 一行多语句、`if` 不加花括号、变量名缩写；返工 L-20b | 未提交 | 2026-12-12 |
| L-20b | cove-lite | 20261212-033720-fada | 0 | 10.8 | 全部展开、加花括号、改成完整的名字，并补注释；审查通过 | 未提交 | 2026-12-12 |
| L-21 | cove-lite | 20261212-021331-6823 | 0 | 22.9（续跑 2 次） | 行为通过；`LlmPlanner` 的 Create 与 Replan 重复、缩写、一行多语句、缺 null 检查；返工 L-21b | 未提交 | 2026-12-12 |
| L-21b | cove-lite→cove | 20261212-034807-7d10 | 0 | 11.1 | 抽出 `TryRequestPlanAsync`、补 null 检查；cove 把两处 200 多字符的内联 lambda 抽成 `ParsePlan` | 未提交 | 2026-12-12 |
| C-06 | cove | — | — | — | `PlanRunner`、`RoutedAgent`、`RouteMode`/`RouteTargetOptions`/`ResolveTargets`、`RunRequest.ModelTier`、`AgentRuntimeDependencies.ModelForTier`、`agent/prompts/planner.md` 和 `replanner.md`；`AC11_PlanRunnerTests`、`AC06_RoutingIntegrationTests`。12 个变异检查测试都能抓住。独立 AI 审查见下一行 | 未提交 | 2026-12-12 |
| C-07 | cove | — | — | — | `CliApp`、`CliArguments`、`ConsoleUserInteraction`、`ConsoleProgressHooks`、`ChatHistory`、`Program.cs`（只剩入口）、`ReplayChatModel`、`DefaultTools`、csproj 复制 `prompts/`；`AC38_CliReplayTests`、`AC38_CliPartsTests`。11 个变异检查测试都能抓住。**M2 结束的 Live 冒烟（AC-39）：`AC39_LiveSmokeTests` 对本机 llama-server 端到端通过**（读 README 并一句话总结，退出码 0，3 个 Live 测试全过） | 未提交 | 2026-12-12 |
| C-06、C-07 审查修复 | cove | — | — | — | 独立 AI 审查（只读 review 子 agent）发现严重 3、一般 5、小问题若干，核实后修复：严重——`PlanRunner` 只捕获取消和模型异常，缺提示词等异常漏写 `run_end`（现补 `internal_error`）；回放脚本用完时 `--plan`、`--route`、`plan` 三种用法会崩溃而不是退出码 2（现 `CliApp.RunCommandAsync` 统一处理，并把模型失败转成退出码 1）；路由配置里的工具名写错会让 `RoutedAgent` 崩溃（现返回 `Failed`，原因 `invalid_route_config`）。一般——`chat` 在计划、澄清、未知路由后历史被清空（新增 `ChatHistory.After`）；步骤请求逐字段复制漏掉 `PriorMessages`（改用 `with`）；路由名区分大小写（改为忽略大小写）。补充 8 个测试，替换 2 个弱测试。暂缓项记入 0008 | 未提交 | 2026-12-12 |
| L-22～L-24（批处理 5） | cove-lite | 见 `$TEMP/cove-lite/final-results-5.txt`：20261212-043223-eb79、20261212-044030-5e20、20261212-044614-d17a | 0 | 约 32（12:32～13:04；L-24 续跑 1 次） | 全部 PASS，越权 0 次。当时记下“实现风格差（`JsonFileSessionService` 在异步方法里用同步的 `_lock.Wait()`、单行 `if` 不加花括号、`dir` 等缩写）”，2026-12-13 由 cove 整理（见本节最后一行） | 未提交 | 2026-12-12 |
| L-25（批处理 5） | cove-lite | 20261212-050452-aa77 | 3（续跑 2 次仍测试失败） | 约 14 | 批处理在这张卡失败后停止；7 分钟后批处理 7 从 L-25 重跑，一次通过（下一行）。两次运行之间 cove 做了什么，记录没有保留 | 未提交 | 2026-12-12 |
| L-25、L-25b（批处理 7 开头） | cove-lite | 20261212-052600-0ac1、20261212-052909-313b | 0 | 约 7 | 都一次通过 | 未提交 | 2026-12-12 |
| L-25～L-64（批处理 7） | cove-lite | 见 `$TEMP/cove-lite/final-results-7.txt` | 0 | 约 7 小时（13:26～20:26，含 L-25b 共 41 张卡；L-34、L-48 续跑 1 次，L-64 续跑 2 次） | 全部 PASS，越权 0 次 | 未提交 | 2026-12-12 |
| L-65 | cove-lite | 20261212-142900-a7bc | 0 | 9.4 | 一次通过，只改卡内文件；行为符合注释；可读性小问题（`col` 缩写、超长行、`judge_error` 字面量）由 cove 修正 | 未提交 | 2026-12-12 |
| L-64、L-65 审查修复 | cove | — | — | — | 独立 AI 审查两轮，第二轮无问题。L-64：`trajectoryMode` 只拒绝纯数字，`"-1"`、`"exact, inOrder"` 仍被 `Enum.TryParse` 接受（改为只按名称匹配，补 3 个测试）；目录不存在时 `Load` 抛 `DirectoryNotFoundException`，与注释不符（先查 `File.Exists`，补 1 个测试）；缩写、无花括号、一行多语句全部展开，`expectedTrajectory.arguments` 改为深拷贝。顺带修复 C-10 的真实竞态：取消时释放的槽位可能交给等待中的分支，使它在取消后仍然启动（`ParallelRunner` 拿到槽位后再检查取消）；`AC07` 两个依赖时长的测试改用信号同步（修复前单独跑 8 次失败 1 次，修复后连跑 45 次无失败） | 未提交 | 2026-12-12 |
| L-66～L-76（含 L-69b、L-71b） | cove | — | — | — | 按计划应由 cove-lite 在批处理 8 中完成（13 张卡的提示词已备好：`$TEMP/cove-lite/run-batch8.sh`），但批处理 8 没有运行：cove 为了证明这些卡的测试能被满足，在 scratch 副本里写了参考实现，合并 scratch 时一起进入 `agent/`。2026-12-13 用户决定保留 cove 的实现，不再让 cove-lite 重做。这些类的相关测试全部通过，并在本轮审查范围内 | 未提交 | 2026-12-12 |
| 合并 scratch | cove | — | — | — | C-08～C-24 的集成代码和 M9～M11 的骨架此前写在 scratch 副本 `$TEMP/scratch/agent`（批处理期间 `agent/` 不能改，否则越权检查会还原），2026-12-12 合并：新增 61 个文件；6 个只有 scratch 改过的文件（`CliApp`、`CliArguments`、`AgentRuntime`、`AgentRuntimeDependencies`、`RunModels`、`RuntimeHarness`）直接采用；两边都改过的只有 `AuditLog`、`OutputGuard`，scratch 那侧是临时桩，保留 `agent/` 的实现；37 个 LF 文件转成 CRLF。合并后仓库里没有 `NotImplementedException` | 未提交 | 2026-12-12 |
| C-08～C-26 集成补齐 | cove | — | — | — | 合并后逐张核对 C 卡的完成条件，发现集成大量缺失（C 卡的“接到命令行”这一步当初被跳过，又没有端到端测试），逐项补齐并为每项写端到端测试。按卡：**C-08** 会话历史进第二次请求、会话事件追加、上下文压缩用 fast 档、chat 结束时提取记忆（提取失败只警告）、记忆和经验召回进系统提示；修复记忆命名空间不一致（工具和提取器写 `[userId, "memories"]`，召回和 `memory` 命令读 `["users", userId]`，模型记下的事永远召回不到），统一为 `UserMemoryNamespace`；补上缺失的提示词模板 `memory_extractor.md`。**C-11** `team` 用 `research-team.json` 回放端到端；修复越权：角色的 `"tools": []` 被当成“全部工具”，撰写者能拿到 `write_file`、`run_command`。**C-12** `UseEmbeddings` 默认关闭（代码和 appsettings 都核对）。**C-13** reflection trace、self-consistency 和 tot 经过输入输出护栏、research 端到端（评审一轮、意见附在末尾）；补上缺失的 `research_queries.md`、`research_reflect.md`、`research_report.md`（`research` 原来一运行就因找不到模板而崩溃）。**C-14** 每个工具调用计入预算、预算用完保留部分结果、`ReasoningContent` 进 trace、内联 `<think>` 剥离、`PlanRunner` 步骤验收与重做、按复杂度选档案、`FallbackOrder` 回退链、`--goal`、`tasks --priority`、进程树和 64KB 截断测试。**C-16** 运行时层的 user_id 拦截（工具不执行）、`RedactToolOutputForModel`、`ask_user`、`escalate` 的交接摘要（任务、已做的事、原因；原来只回显工具输出）、最终回答脱敏并写 guard_decision、提示泄漏、个性化进到请求、`UseLlmPolicyCheck` 用 fast 档、负面反馈标记经验；进度显示改在安全钩子之后（原来屏幕上显示的是脱敏前的工具输出）。**C-18** 评估集 `evals/basic.json`、`evals/safety.json`、`expectedStatus` 字段、eval 接上护栏和安全钩子、未知 `--case` 退出码 64。**C-21** `mcp serve` 子进程端到端；修复两处：只读工具里 `ask_user`、`escalate` 会被暴露（MCP 模式下标准输入是协议通道），`recall_memory` 会把本机用户的记忆交给任意客户端，现在都不暴露；`McpStdioProcess` 释放后读 `IsRunning` 抛异常。**C-24** explore、review 的 CLI 测试，探索结果泄露修复，README。**C-25** 删除旧引擎和 Semantic Kernel（迁移对照见第 7 节），另删除只剩自身测试引用的 `WorkspaceService`/`IWorkspace`、`ActionParser`。**C-26** 研究场景回放 fixture、逐条验收（第 6 节）、Live 冒烟（第 5 节）、文档。其它：trace 按运行落盘（`PerRunJsonlTraceSink`）、数据目录可配置、会话目录不再重复嵌套、JSON-RPC 通知按顺序处理、`Chunker` 遇到比重叠长度还短的块会越界崩溃（真实 Markdown 一建索引就崩，用 demo 的设计文档实跑时发现）。真实模型实跑还发现：`fast` 档 1024 的输出上限被思考模型的思考内容吃掉，评审 JSON 被截断（调到 4096，`LlmCritic` 遇到 `finish_reason=length` 时明确说“被截断”）；报告被截断时 `research` 在报告末尾注明（`strong` 档调到 8192）；单次调用超时 120 秒对本地 35B 模型偏短（调到 300） | 未提交 | 2026-12-13 |
| 0008 缺陷项修复 | cove | — | — | — | D-10 实测（`enable_thinking: false` 可用）后新增档案配置 `DisableThinking`，fast 档打开；D-17 `search_files` 跳过 `list_dir` 隐藏的目录；D-18 `Runtime.ModelRetry` 配置节；D-19 修了四处（`JsonExtraction` 不再用抛出再捕获表示“不完整”、`StructuredOutputRunner` 校验参数、`ErrorClassifier` 的 `using` 位置、`PromptTemplate.Tokenize` 按文本段输出），第五处 `ActionProtocolKind` 的位置是有意保留（原因见第 3 节 C-05 一行）；D-20 七项全部修复；D-21（新登记）命令策略的解释器清单补齐外壳、脚本宿主和包装器，新增 `exit_loop` 工具让循环里的智能体不经人工即可结束循环；修复残留标记（原来 `temp:escalated` 留在共享状态里，会让共享状态的下一个智能体在第一次调用工具时就被判为升级），最终做法见第 2 节“最终审查修复”；L-22～L-24 的风格问题整理（`JsonFileSessionService` 改用异步锁和异步文件读写）。每项都有测试，关键几项做了变异验证 | 未提交 | 2026-12-13 |
| 最终审查修复 | cove | — | — | — | 2026-12-13 交付前做了一次独立 AI 审查：5 个只读审查子 agent 并行，分别负责运行时、工具/安全/记忆、智能体/协议/RAG、命令行、测试与文档。共报约 60 条（严重 11 条），逐条读代码核实后修复；误报和改成文档说明的写在下面。**运行时**：一次工具调用在预算里记了两次（C-14 时多加的一处）；运行开始前的准备（记忆召回）遇到取消或其他异常会跳过 `run_end`；并行分支共用状态时，一个分支的 `escalate` 会结束其他分支（改为按本次运行自己成功的调用判断）；预算用完时的回答和交接摘要没有经过输出防护；`exit_loop` 不带总结时最终回答是空的或者是动作 JSON；研究的反思回复里 `"sufficient":"true"` 会抛异常；计划的步骤验收所用 token 没有计入预算；同一轮里的两个 `ask_user` 会并行提问；回复里字段类型不对时抛的不是 `ModelCallException`（路由器接不住）；按运行写 trace 的对象只增不减；计划和部分路由结果没有 `RunId`；输出 JSON 时字符串遇到英文双引号会被语法约束提前截断（真实模型评审时实测发现，提示里改为要求用「」）。**工具与安全**：计算器把 20 显示成 2；读空文件报错；`search_files` 会跟着符号链接走出工作区，坏正则没有超时；`dotnet.sh` 能通过允许列表，运行器却按原名查找（运行器改为按去掉扩展名的名字查找）；**模型的文件工具可以读写数据目录**（会话、所有用户的记忆、审计、备份），改为路径解析器保护数据目录，`list_dir` 也隐藏改名后的数据目录；`edit_lines` 会丢掉 CRLF、BOM 和“末尾没有换行”；`replace_text` 会把混合换行的文件整体改成一种；记忆提取遇到数字字段会抛异常；没有 END 行的私钥不会被脱敏；删除没人用的 `ToolRegistry`、`DoneTool`、`NoteTool.Notes`；旧工具和十几个文件的缩写名、缺花括号。**智能体、协议、RAG**：**`a2a serve` 的后台智能体拥有全部工具**（卡片上只写了只读工具，远程调用方却能写文件、执行命令），改为和 `mcp serve` 用同一份只读清单（`RemoteCallerTools`）；远程调用会阻塞到 HTTP 30 秒超时（改为立即返回后轮询）；JSON-RPC 连接结束后发出的请求要等满超时，重复键的一行会让读循环崩溃；带 `_meta` 但不带版本的旧 MCP 客户端被拒；MCP 工具改名后可能重名、超长；服务器停止时等待中的请求让 `StopAsync` 抛异常；取消和任务结束同时发生时可能操作已释放的对象；**卡片可以把请求和 API Key 引到别的主机**（改为只发往卡片来源的同源地址）；并行分支内部的取消被当成超时报告；代码审查缺 severity 时被当成 P0；探索时输入的编号全错会丢掉所有想法；知识库的几处问题（索引文件读不了时会被覆盖、向量维度变了会崩溃、嵌入服务恢复后旧块一直没有向量、无权访问的子目录中断扫描）；`AgentAsTool` 的名字规则和卡片不符；A2A 任务列表翻页时任务状态变化会漏掉或重复；团队成员名只差大小写时会崩溃。**命令行**：**被输入防护拦下的 chat 输入会进入下一轮、会话文件和经验库**；**`plan`、`run --plan`、`run --route`、`team` 在输入防护之前就把任务交给了规划器、路由器或经理**（输入检查移到 `PlanRunner`、`RoutedAgent` 开头，`plan` 和 `team` 命令先检查）；名为 reviewer 的团队角色会崩溃；`team`、`a2a serve` 不认 `--user`；知识库检索工具里的模型调用不重试；注册外部工具时按 Ctrl+C 或超时会打印异常堆栈，MCP 子进程不会被释放；`a2a` 地址写错会崩溃；`research` 写报告失败会崩溃，模型失败时没有 `run_end`；评分提示处按 Ctrl+C 没有反应；几处帮助和注释与代码不符。**测试与文档**：一个测试掩盖了 reviewer 角色崩溃；MCP 进程退出测试不可能失败；假模型服务器的 `Responder` 抛异常后后续请求只能等到超时；几个只有否定断言的测试补了正向对照；0001 命令表、数据目录表、`ContextWindowTokens` 的说明按代码更正；0004 补 AC-46、AC-47。**改成文档说明而不改代码的一条**：允许的程序本身能运行任意代码（`dotnet run`、git 的别名和钩子），列一张参数黑名单堵不全，所以在 `CommandPolicy` 的注释和 README 里写明，真正的边界是每次 `run_command` 默认都要人批准。每项修复都有测试，其中 6 项做了变异验证（重复计数、`ask_user` 串行、数据目录保护、`a2a serve` 的工具范围、路由前的输入检查、chat 被拦截的输入；改回原样后测试变红，再恢复） | 未提交 | 2026-12-13 |
| 复审与后续复核修复 | cove | — | — | — | 最终审查修复之后做复审：3 个只读审查子 agent 并行（工具区、命令行区、其余），没有严重问题；之后每修一轮就交 1 个只读子 agent 复核这一轮的改动，共 9 次，直到复核结论为没有严重和一般缺陷。改动见第 3 节标为“复审”的各行。每个修复都补了回归测试，并做变异验证：把修复改回原样，对应测试变红（链接与数据目录、搜索的排除目录、`a2a` 不注册外部工具、MCP 重名、chat 与 `--goal` 的 `TaskRefused`、默认档案名大小写、盘符根目录、悬空链接、知识库排除目录与链接与前缀、长路径、设备名、隐藏目录大小写、配置校验），源文件已还原。两条没有用变异验证、只按行为测试：Windows 短名（复审说可以绕过，实测是 .NET 已展开短名，见第 3 节）；Windows 上的悬空链接（是 `GetFinalPathNameByHandle` 打不开链接时拒绝的，不是走“不存在的部分是链接”这个分支）。需要开发者模式的测试（创建文件符号链接）在本机直接返回，测试环境只有 Windows，Linux/macOS 上的 `realpath` 分支没有运行过 | 本次提交 | 2026-12-13 |

全量验证（2026-12-11，C-05 之后）：构建 0 警告 0 错误；非 Live 测试 431 个全部通过；全部 `.cs` 文件没有孤立换行。

全量验证（2026-12-11，C-05 审查修复之后）：构建 0 警告 0 错误；非 Live 测试 438 个全部通过。

全量验证（2026-12-12，L-12c、L-17～L-21 及其返工之后）：构建 0 警告 0 错误；非 Live 测试 534 个全部通过；全部 `.cs` 文件没有孤立换行；批处理的越权检查 0 次越权。对这批卡做了 14 个变异检查（路由器 4 个、提示链 2 个、反思与评审 2 个、计划模型与解析 4 个、规划器 1 个、`[]` 1 个），每个都让对应测试变红，源文件已还原。

全量验证（2026-12-12，C-06 之后）：构建 0 警告 0 错误；非 Live 测试 558 个全部通过；C-06 的 12 个变异检查都被抓住，源文件已还原并重新验证。

全量验证（2026-12-13，最终审查修复之后）：构建 0 警告 0 错误；非 Live 测试 2137 个全部通过；Live 测试 3 个通过；AC-01～AC-47 逐条通过（第 6 节）。重复运行：修复端口竞态之前 30 次中 1 次失败（第 3 节最后第二行）；修复端口竞态之后连续 35 次中 2 次失败，都是 `AC19_ProcessCommandRunnerTests.Cancelling_StopsTheCommand_AndThrows`（机器忙时启动并结束进程超过 6 秒的断言上限，第 3 节最后一行），改后连续 30 次全过。

## 3. 接手与越权记录

越权：全部卡片的运行前后快照对比，共 0 次越权。

| 卡号 | 类型（接手 / 越权 / 测试更正 / 契约变更） | cove-lite 停在哪里 / 越权内容 | 原因归类 | cove 的处理 |
|---|---|---|---|---|
| L-03、L-08 | 接手（续跑） | 单次回复过长，被截断两次，退出码 3，没有改任何文件 | 一次要写出整个文件 | 用 `resume` 续跑，并在提示里要求“每个动作只替换一个方法、不超过 40 行”；此后所有提示词都带这条要求 |
| L-03 | 测试更正 | 审查发现：参数值为 JSON null 时跳过类型检查；可选取值方法遇到类型不对的值行为不对 | cove 的测试没有覆盖 | 补 7 个测试，交 L-03b 返工 |
| L-05 | 测试更正 | 自写取值方法，类型不对时抛 .NET 内部异常；搜索结果里代码内容的反斜杠被改 | cove 的测试没有覆盖 | 补 9 个测试交 L-05b，再补 1 个测试交 L-05c |
| L-06 | 测试更正 | 截断边界、参数校验 | cove 的测试没有覆盖 | 补 6 个测试，交 L-06b |
| L-07 | 测试更正 | 丢失 BOM、参数检查顺序 | cove 的测试没有覆盖 | 补 3 个测试，交 L-07b |
| L-08、L-09、L-12 | 测试更正 | 失败时 `value` 残留；绝对路径名可逃出提示目录；字段类型不对时抛异常 | cove 的测试没有覆盖 | 分别补 7、12、11 个测试（其中一部分是保护重构不改变行为的测试，一开始就是绿的），交 L-08b、L-09b、L-12b |
| L-14 | 接手 | 两个文件有孤立 CR 换行，编译和测试都通过，但行号、diff 会错乱 | cove-lite 的编辑工具写出了孤立 CR | cove 规范成 CRLF；批处理脚本新增“每卡结束后自动规范换行” |
| L-17b | 接手 | 续跑 2 次后仍退出码 3：整理时把 `LlmRouter` 的 `<think>.*?</think>` 改成了一串凭空编出来的模式（`<thinking>…\|<<<…>>>>>>>\|<begin>…`），2 个测试变红 | 小模型在改正则字面量时“编造”了内容，续跑也没改回 | cove 一行改回；其余整理（空行、改名、注释、1 秒超时）核对无误 |
| L-19b、L-21b | 接手（小修） | 整理后行为正确、测试全绿，但 `LlmCritic` 的常量放在方法中间；`LlmPlanner` 有两处 200 多字符的内联 lambda（三元表达式加元组） | 可读性 | cove 挪动常量，把 lambda 抽成 `ParsePlan` 并给 `TryRequestPlanAsync` 加注释 |
| L-20b、L-21b | 测试更正 | L-20b、L-21b 要求新增的 null 检查没有对应测试 | cove 起草提示词时先加了要求 | 先补 `Parse_NullGoalOrNullCompletedStepIds_Throws`（本来就是绿的，锁定行为）和 `NullArguments_Throw_BeforeTheModelIsAsked`（红），再下发 |
| C-06 | 偏差 | 0005 写“改 `AgentRuntime.cs`：路由结果选择工具子集和档位” | 若主循环里路由，计划的每个步骤子运行会再被路由一次 | 路由分发放在新类 `RoutedAgent`；`AgentRuntime` 只新增按档位取模型（`RunRequest.ModelTier`、`AgentRuntimeDependencies.ModelForTier`、`ResolveModel`）。`PlanRunner` 的步骤直接走 `AgentRuntime`，不再路由 |
| C-06 | 偏差 | 0005 写新增 `agent/prompts/router.md` | 路由器的提示词已在 L-17 的代码里由测试固定，放文件会有两份来源 | 不新建 `router.md`；只新增 `planner.md`、`replanner.md` |
| C-06 | 补充细节 | 0001 没有写“路由名 → 工具子集、档位、运行方式”的配置 | 配置缺项 | 新增 `Routing.Targets`：`Mode`（Run、Plan、Clarify）、`Tools`（`null`＝全部）、`Tier`、`Description`；内置 `read`（只读工具、fast）、`write`（全部、strong）、`plan`、`clarify`。配置里同名项整条替换内置项（直接给字典默认值时，配置绑定器会把工具列表追加到默认列表后面，测试发现后改为 `ResolveTargets()`）。工具子集取与调用方允许范围的交集，路由只会收窄、不会放宽 |
| C-06 | 补充细节 | AC-11 没写“计划审批”用哪个接口，也没写重规划后要不要再审批 | 文字不够具体 | 用 `RequestApprovalAsync`，工具名 `plan`、风险 `Write`，摘要是 `Plan.Render()`；`AutoApprove` 时跳过。重规划后只用 `Notify` 告知，不再审批。步骤逐个顺序执行（即使多个步骤同时就绪）；升级、拦截、预算超限、取消不触发重规划 |
| C-06 | 补充细节 | `clarify` 路由的行为未定义 | 文字不够具体 | 返回 `Escalated`，原因 `clarify`，答案是固定的请补充细节文字，不调用模型 |
| L-22～L-30 | 补充细节 | 0005 只给了接口要点 | 卡片文字不够具体 | cove 在骨架注释和测试里固定：`SessionState` 的 `temp:` 作用域只存在于对象里，三个作用域属性每次返回副本；`InMemorySessionService` 用**一把全局锁**（0005 写“对同一会话加锁”，但用户和应用作用域被多个会话共享，只锁会话不够）；`JsonFileSessionService` 的路径是 `sessions/<app>/<user>/<id>.json`、`state/users/<app>/<user>.json`、`state/app/<app>.json`（0001 第 6 节写 `sessions/<sessionId>.json`，没有区分应用和用户，会重名），并拒绝含路径分隔符的 id；`MemoryRecord.History` 的 `At` 是旧值当初存入的时间，最多 10 条；`JsonMemoryStore` 的命名空间精确匹配（不是前缀），搜索分数是查询词的命中比例；`MemoryExtractor` **永远不自动保存程序记忆**（需用户批准），没有事件时不调用模型；`save_memory` 的风险等级是 `Write`，所以默认会触发批准询问——C-08 要在 appsettings 的审批规则里放行（程序记忆由工具自己另外询问）；`ContextWindowPolicy` 的“超过”是严格大于，恰好等于阈值不修剪；新增 `ContextWindowPolicy` 的参数校验（0005 没写） |
| AC03、AC42 测试文件 | 测试更正 | 两个测试文件是纯 LF | cove 追加补测时的换行问题 | 规范成 CRLF |
| C-02 | 契约变更 | `ApprovalDecision` 枚举放在 `Safety/ApprovalDecision.cs`；0005 的 L-16 把它和 `ApprovalPolicy` 一起列在接口里，可写文件只有 `ApprovalPolicy.cs` | 契约要被配置层引用，不能依赖未实现的类 | 已改，L-16 的骨架和测试按新位置 |
| C-03 | 契约变更 | 没有建 `OpenAiWireModels.cs`，用 `JsonObject` 直接构建请求和解析响应 | 结构简单，不需要额外的传输模型 | 在本表记录偏差 |
| L-14、L-15 | 补充细节 | 0005 没有写 `Stop` 消息的文字，也没有写 manifest 用 `null` 表示“原本不存在” | 卡片文字不够具体 | 写进骨架的 XML 注释，并由测试固定 |
| L-12 → C-05 | 待办（已完成） | 工具参数异常 `ToolArgumentException` 没有在各工具里捕获 | 设计上由统一的执行器处理 | C-05 的 `ToolExecutor` 解析参数时捕获，转成 `InvalidArguments`（`AC01_ReactObservationTests` 有对应测试） |
| C-05 | 契约变更 | `RunResult` 新增 `RolledBackFiles`（回滚时被恢复或删除的文件） | 调用方和测试需要知道回滚了什么 | 只增加属性，不影响 0001 第 3 节的其他契约 |
| C-05 | 契约偏差 | `ActionProtocolKind` 仍在 `Configuration/AgentDemoOptions.cs`，没有搬进 `RunModels.cs`；`AgentRuntimeDependencies` 用 `CreateBudget` 工厂代替单个 `IRunBudget` | 配置类要引用该枚举；预算不能在多次运行之间共用 | 在本表记录 |
| C-05 | 补充细节（审查后修订） | 0001 和 0004 没有写清“`RollbackOnFailure` 时什么算运行失败”：AC-20 的回滚例子是“下一个工具调用失败” | 文字不够具体 | 原定“任何一个工具调用失败就结束并回滚”。审查指出：这样一来，用户拒绝一次写操作就会撤销之前已批准的修改，也和 AC-21“拒绝结果回传给模型”冲突。现改为：只有**执行过且失败**的调用才结束运行（`Failed`，原因 `tool_failed: <工具名>`）并回滚；执行前就被拒的调用（用户拒绝、失败登记拦截、未知工具、参数错误、钩子拦截）照常作为观察回传给模型。任何非 `Completed`、非 `Escalated` 的结束也回滚。写工具的备份目标取参数 `path`（已核对：现有的 3 个写工具 `write_file`、`edit_lines`、`replace_text` 都只改 `path` 指向的文件） |
| C-05 | 补充细节 | 模型调用的重试次数和等待时间在 0001 第 5 节没有配置项 | 配置缺项 | 先用常量（3 次、基础等待 1 秒、抖动 ±20%），要改成配置项时记入 0008 |
| C-05 | 契约变更 | `ExecutedToolCall` 新增 `WasRun`（工具本身是否执行过） | 回滚判定需要区分“执行后失败”和“执行前被拒” | 只在 Runtime 内部使用 |
| L-17～L-21 | 补充细节 | 0005 只给了接口要点 | 卡片文字不够具体 | cove 在骨架注释和测试里固定：`LlmRouter` 的提示词文字、温度 0、模型调用失败走兜底；`ChainStep` 的模板参数名用 `Template`（0005 写作 `PromptTemplate`，与类型同名，易混淆）；`PlanParser.TryParse` 的 `plan` 用 `[NotNullWhen(true)] out Plan?`，并新增带 `completedStepIds` 的重载（重规划时新步骤可以依赖已完成的步骤）；计划的 `Goal` 取调用方的目标，忽略模型改写；`NextReadySteps` 按计划顺序（0005 写“按 Id 顺序”，而字符串 id 的顺序会把 `10` 排在 `2` 前面）；循环依赖的错误列出拓扑排序后剩下的步骤；`Render` 新增 `[-]` 表示 Skipped；重规划失败时保留已完成的步骤并加一个 `fallback` 步骤 |
| L-66～L-76 | 偏差（执行者） | 按 0001 的分工应由 cove-lite 完成 | 批处理 8 没有运行，cove 的参考实现随 scratch 合并进来 | 2026-12-13 用户决定保留 cove 的实现（第 2 节） |
| C-18 | 偏差 | 0005 的基础评估集要有“路由”用例 | `EvalRunner` 直接调用 `AgentRuntime`，不经过路由，写了也测不到路由 | 基础集只有读文件、改文件、计算器三个用例；路由由 `AC06_RoutingIntegrationTests` 和 CLI 测试覆盖 |
| C-18 | 契约变更 | 评估用例新增 `expectedStatus`（只按名称匹配，如 `Blocked`） | 安全集的提示注入用例期望的是“被拦截”，原来只能判“完成” | `EvalCase.ExpectedStatus`；加载器测试覆盖 |
| C-12 | 偏差 | `AgentAsTool` 只有库级能力 | 0004 的 AC-12 只要求库级行为，团队配置文件没有对应写法 | 由 `AC12` 的库级测试覆盖，命令行不提供入口 |
| C-13 | 补充细节 | 0001 没写 `research` 的报告放哪里、trace 里怎么体现“研究员→撰写者” | AC-38 要求生成 `report.md`，trace 里依次出现 plan、tool_call search_knowledge、reflection、memory、run_end | 报告默认写到工作区的 `report.md`（`--output` 可改；文件已存在时要用户批准才覆盖，`--auto-approve` 直接覆盖）；检索的 `tool_call` 事件带 `tool = search_knowledge`；检索和反思的事件 agent 名为 `researcher`，写报告的为 `writer`；研究结束存一条情景记忆 `research:<问题>` 并写 `memory` 事件；`--rounds` 也用于 `research`（默认 3，`explore` 默认 2） |
| C-13 | 补充细节 | `run_end` 的 `stop_reason` 之外，研究有“缺口没补完”的情况 | 文字不够具体 | 缺口全部补完为 `Completed`、退出码 0；否则 `Failed`、原因 `gaps_unresolved`、退出码 1 |
| AC-34 | 契约变更 | 0004 写 trace 字段 `latencyMs`、`promptTokens`、`completionTokens` | 代码里的 trace 字段从 C-05 起一律用蛇形（`latency_ms`、`prompt_tokens`、`stop_reason`），统计代码也按蛇形读取 | 以代码为准，0004 的 AC-34 改为蛇形 |
| C-14 / D-20 | 契约变更 | `RunRequest` 新增 `State`（与调用方共享的状态）、`ParentRunId`（trace 里指向启动它的路由或计划）、`Budget`（与调用方共用的预算）；`RouteDecision` 新增 `Usage` | 团队共享状态、trace 串联、一个任务一份预算 | 只增加可选属性，不影响原有调用方 |
| D-20 ③ | 契约变更（修订 C-06 一行） | 原定“配置里同名项整条替换内置项” | 只改 `Tier` 时 `Tools` 变成 `null`（全部工具），只读路由一下子拿到写工具；`"Tools": []` 被绑定器读成 `null`，写不出“不给工具” | 改为：配置项只改写它写出的字段（`Description` 为空、`Mode`/`Tier`/`Tools` 为 `null` 时沿用内置值）；新增 `NoTools`、`AllTools`；`RouteTargetOptions.Mode` 改为可空。实测绑定行为后再改（临时程序验证了 `[]` 绑定成 `null`） |
| C-21 | 补充细节 | 0001 只说 `mcp serve` 暴露只读工具 | 只读工具里有需要人在场或涉及个人数据的 | 另外不暴露 `ask_user`、`escalate`、`recall_memory`、`exit_loop`（`RemoteCallerTools.NotOffered`，`a2a serve` 用同一份清单） |
| D-21 | 契约变更 | 新增工具 `exit_loop` | `LoopAgent` 里的模型只能用 `escalate` 结束循环，而那是“交给人工”，会写升级记录、最终回答变成交接摘要 | `exit_loop` 让运行以 `Completed`、原因 `exit_loop` 结束，`LlmAgent` 据此返回 `Escalate = true`，循环正常结束 |
| D-20 ④ | 补充细节 | `plan` 命令的行为 | 0001 写“只生成计划并请用户批准或修改” | 保留“显示计划、请用户批准、不执行”（测试已固定）；`--auto-approve` 直接批准；模型按 `run` 的复杂度规则选；“修改”没有实现，0001 的命令表改为如实描述 |
| D-18 | 契约变更 | 新增配置 `Runtime.ModelRetry`（`MaxAttempts` 3、`BaseDelaySeconds` 1、`JitterRatio` 0.2） | 原来是常量 | 运行时用它；命令行里运行时之外的调用（规划器、路由器、评审、记忆提取、策略检查、研究等）通过 `RetryingChatModel` 用同一份设置；运行时自己的模型不再套一层，避免重试次数相乘 |
| D-10 | 契约变更 | 模型档案新增 `DisableThinking` | 2026-12-13 实测本机 llama-server 支持 `chat_template_kwargs: {"enable_thinking": false}` | appsettings 的 fast 档打开 |
| 最终审查 | 契约变更 | `escalate`、`exit_loop` 结束运行的依据 | 原来读共享状态里的 `temp:escalated` 等标记；状态由并行分支和先后运行共用，一个分支的标记会结束别的分支 | 运行时按本次运行里成功的 `escalate`、`exit_loop` 调用结束运行；`escalate` 仍按卡片 L-58 写 `temp:escalated = true`（给观察状态的调用方），`exit_loop` 不再写状态，没有 `summary` 时最终回答为“（循环已结束）” |
| 最终审查 | 契约变更 | 数据目录对模型的工具不可见 | 原来 `write_file .agent/memory.json` 能改掉所有用户的记忆、`read_file` 能读出来 | `WorkspacePathResolver` 新增受保护目录（运行时和 `mcp serve` 传入数据目录），里面的路径和指向里面的链接都按越界拒绝；`list_dir` 和 `search_files` 跳过它 |
| 最终审查 | 契约变更 | 输入防护的位置 | 0001 只写“运行前检查输入”；路由器和规划器在运行时之前就看到任务 | 新增 `InputGuardStep`，`AgentRuntime`、`PlanRunner`、`RoutedAgent` 共用；`plan`、`team` 命令在调用模型前检查；被拦截的 chat 输入不进历史，会话里只记“（这一行被输入防护拦截，内容没有保存）”，被拦截的运行不记经验 |
| 最终审查 | 契约变更（修订卡片 L-69 的测试） | A2A `ListTasks` 的 `pageToken` 原定为上一页最后一个任务的 id | 任务状态变化后会移到最前面，按 id 定位会漏掉或重复任务 | 令牌改为上一页最后一项的排序位置（状态时间和 id），下一页从这个位置之后开始；A2A 协议里令牌本来就是不透明的。任务存储最多保留 1000 个，超出时先删最早结束的任务 |
| 最终审查 | 契约变更 | `a2a serve` 给远程调用方的工具 | 卡片只列出只读工具，后台智能体却能用全部工具 | 和 `mcp serve` 一样（`RemoteCallerTools`）；`A2aClient` 只向卡片来源的同源地址发送请求和 `X-API-Key` |
| 最终审查 | 契约变更（修订卡片 L-19 的测试文字） | `LlmCritic` 的格式说明多一句“字符串里要引用文字时用「」，不要用英文双引号” | 真实模型评审时实测：llama-server 按 JSON 语法生成时，字符串遇到英文双引号就结束了，评审意见只剩半句 | 同一句也加进了要求 JSON 回复的 6 个模板和知识库的矛盾检查提示 |
| 最终审查 | 偏差（修订卡片 L-34 的测试） | `AgentAsTool` 的名字 | 卡片写“非 `[a-z0-9_]` 换成 `_`”，代码却把 `-` 直接删掉，测试按代码写成了 `"____"` | 按卡片改代码，测试期望改为 `"_____"` |
| 最终审查 | 补充细节 | `ExperienceStore` 的构造函数去掉了没用到的 `TimeProvider`；`EditTool` 在 `replace` 模式下内容为空时删除这些行（原来会插入一个空行）；`CommandPolicy` 在所有系统上都把 `/` 和 `\` 当作路径 | 审查发现 | 测试覆盖 |
| 复审 | 契约变更 | 路径检查改为比较真实位置 | 复审指出：经过指向工作区根的链接（`mirror/.agent/...`）能绕过数据目录保护，`list_dir`、`search_files` 也一样 | `WorkspacePathResolver.ToRealPath`：把路径中最深的已存在部分交给操作系统解析（Windows 用 `GetFinalPathNameByHandle`，Linux/macOS 用 `realpath`），后面不存在的部分照原样接上；不存在的部分本身是链接（悬空链接）就拒绝，因为写入会创建它指向的目标。`TryResolve` 同时检查字面路径和真实路径；`IsInsideProtectedDirectory` 也比较真实路径，解析不了的按受保护处理。`search_files` 仍按字面路径搜索（结果路径保持相对工作区），数据目录在搜索根下的位置由两者的真实路径算出。第一版是自己逐个组件解析链接，下一轮审查指出它在 Linux/macOS 上对链接后的 `..` 处理与内核不同、嵌套链接耗时指数增长、UNC 目标判断错误，于是改用操作系统解析 |
| 复审 | 审查结论更正 | 复审报告“Windows 8.3 短名可绕过数据目录保护” | 实测（临时测试，跑完已删）：去掉真实路径比较后，`COMMON~1/x.txt` 仍被判为在受保护目录里，说明 .NET 的 `Path.GetFullPath` 在字面检查前已把存在的短名展开成长名 | 这条不构成绕过；`AC04_ToolSecondReviewFixesTests.TheDataDirectory_ByItsShortName_IsDenied` 用 `Program Files\Common Files` 的短名把这个行为固定下来 |
| 复审 | 契约变更 | 数据目录名的配置校验 | `DataDirectoryName` 为空、`.`、`...` 时，受保护目录就是工作区本身 | `WorkspacePathResolver` 的构造函数在受保护目录是工作区或其上级时抛 `ArgumentException`；命令行在创建会话前检查（`CliApp.FindConfigurationProblem`）：不能为空、不能以点或空格结尾、不能含路径分隔符、不能是 `CON`、`NUL`、`CONIN$` 这类设备名；数据目录是指向工作区的链接时同样报“配置有误”；远程智能体要有 `Name`，`CardUrl` 要是 http/https 的绝对地址。都是退出码 64 |
| 复审 | 契约变更 | `RunResult` 新增 `TaskRefused` | 计划的某一步被输入防护拦下时，结果也是 `Blocked`，chat 原来把它当成“用户这一行被拦”，丢掉历史、不记经验 | 只有任务本身被拒时为 `true`（`AgentRuntime`、`PlanRunner`、`RoutedAgent`、命令行的推理模式）；`--goal` 第 2 次及以后的尝试带着模型上一次的回答，被拒时不算任务被拒；chat 和经验记录改按它判断 |
| 复审 | 契约变更 | `a2a` 命令不注册外部工具 | 原来 `a2a serve` 会启动配置里的 MCP 服务器，把它们自称只读的工具交给远程调用方；这些服务器属于本机用户，“只读”只是服务器自己给的提示 | `a2a` 加入不注册外部工具的命令（与 `mcp` 相同），远程调用方只拿到本智能体自己的只读工具；0001 和本表第 138 行的“与 `mcp serve` 相同”由此成立 |
| 复审 | 补充细节 | 外部工具重名 | 两个 MCP 服务器的工具名相同（如 `self-a`、`self_a` 都得到 `mcp__self_a__...`）时，原来注册到一半抛异常、被当成“服务器不可用”，子进程没有关闭 | 重名的服务器整个跳过并关闭、打印一行；远程智能体重名时同样跳过后一个 |
| 复审 | 补充细节 | 知识库的排除目录 | 原来只按名字跳过 `.agent`，改名的数据目录会被索引（所有用户的记忆），指向上级的目录链接会被反复走下去 | `KnowledgeBase` 新增可选参数 `excludedDirectory`（命令行传数据目录），按字面和真实位置排除；子目录链接不进入、文件链接不索引；源目录是指向已删除目标的链接时算作不存在；读不了、解析不了的目录给警告并保留旧文档（源目录写成 `.` 或 `docs/` 时前缀也正确） |
| 复审 | 补充细节 | 模型回复多次纠正后仍不符合结构 | `review` 等命令原来直接抛出 `StructuredOutputException`，程序崩溃 | 命令行统一捕获，打印“模型的回复不符合要求”，退出码 1 |
| 复审 | 补充细节 | 其他 | 复审和后续复核发现 | `replace_text`：`old` 按原样、全 `\n`、全 `\r\n` 三种写法查找，`new` 的换行跟随找到的文本（`old` 不含换行时跟随所在行）；`edit_lines`：删除没有结尾换行的文件的最后几行后仍没有结尾换行，在这种最后一行之后插入空内容不改文件；默认档案名不区分大小写；`research --output` 为根目录时报错而不崩溃；`list_dir` 的隐藏目录名不区分大小写；盘符根目录作工作区时路径判断和搜索结果的相对路径正确；`ProcessCommandRunner` 的注释按代码更正 |
| 复审 | 测试更正 | 测试的端口 | 全量测试偶发 1 个失败：留 TRX 日志连跑 30 次，第 22 次抓到 `AC24_A2aServerTests.CancelTask_StopsARunningTask` 失败，原因是“无法监听 http://localhost:61316/：另一个程序正在使用此文件”——取空闲端口后先放开再监听，中间被并行的测试占走了 | 新增 `LocalA2aServers`（监听失败时换一个端口，最多 5 次），`AC24_A2aServerTests`、`AC25_A2aEndToEndTests`、`AC47_CliSecondReviewFixesTests` 改用它，`a2a serve` 的命令行测试在监听失败时换端口重来；`FakeOpenAiServer` 原来就有同样的重试 |
| 复审 | 测试更正 | 取消测试的时间上限 | 端口改完后连续运行：10 次里 1 次、25 次里 1 次失败，都是 `AC19_ProcessCommandRunnerTests.Cancelling_StopsTheCommand_AndThrows`，“took 00:00:06.05”（失败那一轮整体耗时 15 秒，比平时的 9 秒多，机器在忙）。取消路径在杀掉进程树后立即抛出，不等输出（`ProcessCommandRunner.cs` 第 62～68 行），所以是启动和结束进程在机器忙时偏慢，不是取消没有生效 | 测试改为 `ping -n 30`（约 29 秒），上限 15 秒：命令没被停止时仍会远超上限，机器忙时也不会误报；改后连续 30 次全过 |

## 4. 里程碑审查记录

| 里程碑 | 提交范围 | 审查方式 | 发现的问题数（严重 / 一般） | 修复提交 | 推送日期 |
|---|---|---|---|---|---|
| M1（C-05） | 未单独提交 | 独立 AI 审查（只读 review 子 agent） | 1 / 4，另有小问题和 1 个不可能失败的测试 | 见第 2 节“C-05 审查修复” | 随最终提交 |
| M2（C-06、C-07） | 未单独提交 | 独立 AI 审查（只读 review 子 agent） | 3 / 5，另有小问题 | 见第 2 节“C-06、C-07 审查修复” | 随最终提交 |
| M3～M10 的 cove-lite 卡（L-22～L-65） | 未单独提交 | 每张卡由批处理脚本自动验证（构建、0 警告、卡片测试、越权检查）；L-64、L-65 另做两轮独立 AI 审查 | 见第 2 节“L-64、L-65 审查修复” | 同左 | 随最终提交 |
| 全部（最终） | 本次提交（合并为一次，哈希见 `git log`） | 独立 AI 审查：交付前 5 个只读子 agent 并行，之后复审 3 个并行，再按每轮修复各 1 个复核，共 9 次，最后一次复核无严重和一般缺陷 | 交付前约 60 条（严重 11）；复审无严重；9 次复核发现的问题都已修复并补测试（第 3 节“复审”各行） | 同一次提交 | 2026-12-13 |

## 5. Live 冒烟记录（AC-39）

| 时间点 | 结果（通过 / 失败 / 跳过） | 回合数 | 用时 | 备注 |
|---|---|---|---|---|
| M2 结束（2026-12-12） | 通过 | — | — | `AC39_LiveSmokeTests`：读 README 并一句话总结，退出码 0；3 个 Live 测试全过（第 2 节 C-07 一行） |
| M7 结束 | 没有单独运行 | — | — | 记录里没有这一次；由 M10 结束时的运行覆盖 |
| M10 结束（2026-12-13） | 通过 | — | 7 秒（3 个测试） | 3 个 Live 测试全过；本机 llama-server，模型 `qwen4-35b-a3b` |
| M10 结束，真实模型端到端（不属于自动化测试） | 通过 | — | `research` 约 13～17 分钟 | 用 demo 的 10 篇设计文档建知识库后运行 `research`：两轮检索（第 1 轮命中 14 个块）、反思补检、撰写、评审、写 `report.md` 和情景记忆，trace 顺序符合 AC-38，退出码 0。实跑先后发现并修复 `Chunker` 越界崩溃、超时偏短、fast 档输出上限被思考占满导致评审 JSON 截断、报告截断不提示；`chat` 结束时用真实模型提取到 1 条长期记忆，`memory list` 可见。**最后一次重跑**（评审格式说明改用「」之后，`$TEMP/live-research2`）：3 轮检索、引用 16 处，用时 1077 秒（约 18 分钟），**退出码 1**，trace 的 `run_end` 为 `Failed`、原因 `gaps_unresolved`（检索轮数用完后仍有缺口，评审的 1 条高、2 条中意见写在报告末尾）；报告完整写出，评审意见不再被截断。真实模型每次输出不同，前一次同样的命令退出码为 0，所以这一行只说明流程能走完，不作为通过依据 |

## 6. 验收对照表（C-26 填写）

2026-12-13 逐条运行（`.local/ac-table.py` 对每条 AC 单独跑一次 `dotnet test --no-build`，取通过数）。结果全部通过，没有失败和跳过。

| AC | 命令 | 结果 | 备注 |
|---|---|---|---|
| AC-01 | `dotnet test agent/tests/AgentDemo.Tests/AgentDemo.Tests.csproj --no-restore --filter "AC=AC-01"` | 通过（20 个） | |
| AC-02 | `... --filter "AC=AC-02"` | 通过（44 个） | |
| AC-03 | `... --filter "AC=AC-03"` | 通过（59 个） | |
| AC-04 | `... --filter "AC=AC-04"` | 通过（93 个） | |
| AC-05 | `... --filter "AC=AC-05"` | 通过（10 个） | |
| AC-06 | `... --filter "AC=AC-06"` | 通过（40 个） | |
| AC-07 | `... --filter "AC=AC-07"` | 通过（22 个） | |
| AC-08 | `... --filter "AC=AC-08"` | 通过（21 个） | |
| AC-09 | `... --filter "AC=AC-09"` | 通过（17 个） | |
| AC-10 | `... --filter "AC=AC-10"` | 通过（42 个） | |
| AC-11 | `... --filter "AC=AC-11"` | 通过（71 个） | |
| AC-12 | `... --filter "AC=AC-12"` | 通过（86 个） | |
| AC-13 | `... --filter "AC=AC-13"` | 通过（49 个） | |
| AC-14 | `... --filter "AC=AC-14"` | 通过（51 个） | |
| AC-15 | `... --filter "AC=AC-15"` | 通过（14 个） | |
| AC-16 | `... --filter "AC=AC-16"` | 通过（13 个） | |
| AC-17 | `... --filter "AC=AC-17"` | 通过（92 个） | |
| AC-18 | `... --filter "AC=AC-18"` | 通过（23 个） | |
| AC-19 | `... --filter "AC=AC-19"` | 通过（48 个） | |
| AC-20 | `... --filter "AC=AC-20"` | 通过（61 个） | |
| AC-21 | `... --filter "AC=AC-21"` | 通过（82 个） | |
| AC-22 | `... --filter "AC=AC-22"` | 通过（93 个） | |
| AC-23 | `... --filter "AC=AC-23"` | 通过（15 个） | |
| AC-24 | `... --filter "AC=AC-24"` | 通过（150 个） | |
| AC-25 | `... --filter "AC=AC-25"` | 通过（72 个） | |
| AC-26 | `... --filter "AC=AC-26"` | 通过（42 个） | |
| AC-27 | `... --filter "AC=AC-27"` | 通过（68 个） | |
| AC-28 | `... --filter "AC=AC-28"` | 通过（23 个） | |
| AC-29 | `... --filter "AC=AC-29"` | 通过（46 个） | |
| AC-30 | `... --filter "AC=AC-30"` | 通过（35 个） | |
| AC-31 | `... --filter "AC=AC-31"` | 通过（35 个） | |
| AC-32 | `... --filter "AC=AC-32"` | 通过（76 个） | |
| AC-33 | `... --filter "AC=AC-33"` | 通过（24 个） | |
| AC-34 | `... --filter "AC=AC-34"` | 通过（19 个） | |
| AC-35 | `... --filter "AC=AC-35"` | 通过（60 个） | |
| AC-36 | `... --filter "AC=AC-36"` | 通过（77 个） | |
| AC-37 | `... --filter "AC=AC-37"` | 通过（56 个） | |
| AC-38 | `... --filter "AC=AC-38"` | 通过（67 个） | |
| AC-39 | `... --filter "Category=Live"` | 通过（3 个） | 需要本机 llama-server |
| AC-40 | `... --filter "AC=AC-40"` | 通过（23 个） | |
| AC-41 | `... --filter "AC=AC-41"` | 通过（23 个） | |
| AC-42 | `... --filter "AC=AC-42"` | 通过（35 个） | |
| AC-43 | `... --filter "AC=AC-43"` | 通过（14 个） | |
| AC-44 | `... --filter "AC=AC-44"` | 通过（8 个） | |
| AC-45 | `dotnet test agent/AgentDemo.sln --no-restore --filter "Category!=Live"` | 通过（2137 个，0 失败） | 全量。各 AC 的数之和比它少 21 个：`EditToolTests`、`ToolTests` 两个旧测试文件没有 AC 标记，不在任何一条的过滤里 |
| AC-46 | `... --filter "AC=AC-46"` | 通过（28 个） | |
| AC-47 | `... --filter "AC=AC-47"` | 通过（60 个） | |

## 7. AgentLoopTests 迁移对照（C-25 填写）

C-25 删除的旧测试：`AgentLoopTests`（旧引擎 `AgentLoop` 的场景）、`ConversationHistoryTests`；另外删除只剩自身测试引用的 `WorkspaceServiceTests`、`ActionParserTests`。每个旧场景在新内核里的对应测试：

| 旧测试 | 新测试 | 说明 |
|---|---|---|
| `AgentLoopTests.RunAsync_DoneAction_StopsLoop` 等“完成即结束” | `AC02_JsonActionProtocolTests`（`done` 动作解析）、`AC38_CliReplayTests.Run_WithJsonProtocol_ReadsActionsFromTheReplyText`、`AC01_ReactObservationTests` 的最终回答用例 | 新内核用 `Completed` 和最终回答结束运行 |
| 未知工具 | `AC01_ReactObservationTests.UnknownTool_IsNotFoundObservation`（作为观察回传，不结束运行） | 旧引擎直接报错 |
| 记笔记（note 工具） | `AC03_LegacyToolAdapterTests` 的 note 用例 | `NoteTool` 经旧工具适配器接入新内核 |
| 事件（`AgentEvent`） | `AC34_JsonlTraceSinkTests`、`AC34_TraceCliTests` | 旧的事件列表由 trace 事件代替 |
| 上下文压缩 | `AC43_ContextWindowPolicyTests`、`AC13_SessionIntegrationTests.ALongHistory_IsSummarisedByTheFastModel_BeforeTheCall` | 由 `ContextWindowPolicy` 和 fast 档摘要代替 |
| 空回复、不是 JSON 的回复 | `AC02_JsonActionProtocolTests` 的解析错误用例 | 旧解析器 `ActionParser` 的 P2、P7 问题由此修复 |
| 路径越界 | `AC04_WorkspaceSandboxTests` | `WorkspaceService` 的路径检查由工作区沙箱代替 |
| `ConversationHistoryTests`：最近几轮、拼成历史文本 | `AC38_CliPartsTests` 的 `ChatHistory` 用例、`AC13_SessionIntegrationTests.TheSecondTurn_SendsTheFirstTurnToTheModel` | 会话历史改由 `ChatHistory` 和会话服务提供 |
| `ConversationHistoryTests`：判断新问题是否与历史相关（`IsRelated`） | 没有对应 | 新设计总是带上会话历史，过长时压缩，不再按关键词猜测相关性，这项功能有意去掉 |
| `ActionParserTests` | `AC02_JsonActionProtocolTests` | 旧格式的兼容由新协议的测试覆盖 |
| `WorkspaceServiceTests` | `AC04_WorkspaceSandboxTests`、`AC03_LegacyToolAdapterTests` | 同上 |
