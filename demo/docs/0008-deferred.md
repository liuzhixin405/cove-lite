# 0008 暂缓与不做的事项

> 迁移说明（2026-12-14）：示例项目已移到独立仓库 [`liuzhixin405/agent-csharp`](https://github.com/liuzhixin405/agent-csharp)。下文中的 `agent/...` 指该仓库中的对应路径（`agent/X` → `X`），历史命令和记录按当时的位置保留。

- 状态：已确认（2026-12-13：项目完成时整理。“不做”和“暂缓”两节是设计时定下的范围之外的事，不是本项目没做完的工作；审查中发现、原先记在这里的缺陷 D-10、D-17～D-20 和后来登记的 D-21 已全部修复，移到最后一节）
- 日期：2026-12-11（创建），2026-12-13（整理）
- 关联：0001（范围）、0003（每章的“不做”标注）
- 规则：本文所列事项只记录，不写代码（用户偏好：暂缓的优化记进文档，不改代码）。要把某项转为“要做”，需要用户明确同意（0002 第 4.3 节 K6），然后在 0001 的范围和决策记录里补一条，再写新卡。

## 不做（超出本项目定位）

| 编号 | 事项 | 书中位置 | 理由 |
|---|---|---|---|
| N1 | GUI、计算机和浏览器操控，多模态实时交互 | 附录 B | 本机模型是纯文本模型；本项目是命令行编码智能体 |
| N2 | 无代码平台、可视化界面、连接器市场 | 附录 D | 与项目定位无关 |
| N3 | 模型训练（PPO、DPO、监督微调） | 第 9 章 | 属于模型训练层，不属于智能体编排 |
| N4 | SICA 式自我修改源码并自动采纳 | 第 9 章 | 安全风险大，与“写入需批准”冲突；保留“评估集比较配置变体”作为替代 |
| N5 | 执行模型生成的任意代码（PAL 的代码解释器） | 第 5、17 章 | 需要沙箱或容器，本机没有；用确定性的 `calculator` 和白名单 `run_command` 代替 |

## 暂缓（以后可以做，属于范围扩展）

| 编号 | 事项 | 书中位置 | 现状和前提 | 做的时候大致怎么做 |
|---|---|---|---|---|
| D-01 | 嵌入路由、嵌入记忆检索、嵌入相似度评估 | 第 2、8、19 章 | 本机 llama-server 没开 `--embeddings`（2026-12-11 实测返回 501）；接口 `IEmbedder` 已预留 | 用户以 `--embeddings` 另起一个嵌入模型服务后，把 `Rag.UseEmbeddings` 打开；路由、记忆、评估各加一个基于 `IEmbedder` 的实现 |
| D-02 | MCP Streamable HTTP 传输与认证 | 第 10 章 | 只实现 stdio | `JsonRpcConnection` 之上加 HTTP 传输；按规范实现 OAuth 授权流程 |
| D-03 | MCP 新版的服务端主动消息（`subscriptions/listen`、多轮 `InputRequiredResult`） | 第 10 章 | 客户端遇到 `resultType` 不是 `complete` 时返回“不支持”的错误 | 按 2026-07-28 规范的多轮请求机制实现 |
| D-04 | A2A 流式（`SendStreamingMessage`、`SubscribeToTask`，SSE）和推送通知 | 第 15 章 | 服务端对这些方法返回 `-32004`，卡片声明 `streaming: false`、`pushNotifications: false` | `HttpListener` 输出 `text/event-stream`；推送用 `HttpClient` 回调并做来源校验 |
| D-05 | A2A 的 gRPC 和 HTTP+JSON/REST 绑定、Agent Card 签名（JWS）、扩展卡片 | 第 15 章 | 只做 JSON-RPC | REST 绑定按规范 11 节；签名需要 JCS 规范化（RFC 8785）和密钥管理 |
| D-06 | GraphRAG（知识图谱检索） | 第 14 章 | 只有 BM25 和可选向量 | 先做实体关系抽取，再做图上的多跳检索 |
| D-07 | 外部网页搜索工具 | 第 5、14、17 章 | 本机联网情况不稳定（之前的记录：huggingface.co 连接被重置）；深度研究只用本地知识库 | 加一个 `web_search` 工具，结果经过护栏和来源标注 |
| D-08 | APE / DSPy 式自动提示优化、MASS 多智能体系统搜索 | 第 17 章、附录 A | 评估集和 `BaselineComparer` 已能手动比较提示变体 | 在评估集上自动生成提示变体、打分、选最好的；人工确认后才替换 |
| D-09 | 辩论图（GoD） | 第 17 章 | 只做线性辩论（CoD） | 论点为节点、支持和反驳为边，选最稳健的论点簇 |
| D-11 | 多个真实模型（不同服务）同时作为档位 | 第 16 章 | 用户选择只接本机 llama.cpp；配置已支持多个档位指向不同地址 | 起第二个 llama-server，档位指过去即可，不需要改代码 |
| D-12 | 自动提交（Aider 式“改完通过检查就提交”）和 pre-commit 钩子 | 附录 E、G | 提交属于不可逆操作，需要用户掌握 | `--auto-commit` 选项，提交前必须审批；钩子脚本放在 `agent/scripts/`，默认不安装 |
| D-13 | 容器或沙箱隔离运行命令 | 第 9、18 章、附录 E | 本机没有容器环境 | `run_command` 加一个容器执行器 |
| D-14 | 并发模型调用 | 第 3 章 | 本机服务只有 1 个槽位（`total_slots = 1`） | 服务开多个槽位（`-np`）后，把 `ParallelRunner` 的并发上限调大即可 |
| D-15 | 主动资源预测、节能策略、学习型资源分配 | 第 16 章 | 只做规则 + 统计 | 用 `ModelSelector.GetRoutingStats()` 的历史数据训练简单的选择策略 |
| D-16 | 结构化用户画像（字段定义、从对话中更新画像的规则、画像冲突处理） | 第 13 章、附录 A | 基础的个性化已做：C-08 的 `PersonalizationHook` 把 `user:` 状态里的姓名、偏好、语言注入系统消息 | 增加画像的结构化字段和更新规则，复用 `MemoryExtractor` |

## 已解决（2026-12-13）

原来记在“暂缓”里的这几项不是范围扩展，而是审查发现的缺陷或没做完的小事。按用户“交付时不留没做完的事”的要求，已全部修复，每项都有测试（记录见 0009 第 2 节“0008 缺陷项修复”和第 3 节）。

| 编号 | 原来的事项 | 怎么解决的 |
|---|---|---|
| D-10 | 关闭思考的请求参数没有实测 | 实测本机 llama-server 支持 `chat_template_kwargs: {"enable_thinking": false}`（不再输出思考，一个数字的回答从 25 个 token 降到 2 个）；新增档案配置 `DisableThinking`，appsettings 的 fast 档打开 |
| D-17 | `search_files` 能搜到 `.agent/` 里的备份 | `search_files` 遍历时跳过 `ListDirTool.HiddenDirectoryNames`（`.agent`、`.git`、`bin`、`obj`） |
| D-18 | 模型调用重试参数是常量 | 新增 `Runtime.ModelRetry` 配置节；运行时之外的模型调用通过 `RetryingChatModel` 用同一份设置 |
| D-19 | 小的代码质量问题 | 修了四处（`JsonExtraction` 不再用异常表示“不完整”、`StructuredOutputRunner` 校验参数、`ErrorClassifier` 的 `using` 位置、`PromptTemplate.Tokenize` 按文本段输出）；`ActionProtocolKind` 留在配置文件是有意的（配置类引用它，0009 第 3 节 C-05） |
| D-20 | C-06、C-07 审查中暂缓的七项 | ① 一个计划（以及一次路由）只有一份预算，规划器和路由器的 token 计入预算和 `Usage`；② 规划器带重试，命令行里的路由器、评审等也带重试；③ 路由配置项只改写写出的字段，新增 `NoTools`、`AllTools`；④ `plan` 支持 `--auto-approve`、按复杂度选模型、审批请求与 `PlanRunner` 共用；⑤ 等待输入时 Ctrl+C 立即生效，被取消的 `chat` 退出码为 1；⑥ 路由和计划的子运行在 `run_start` 里写 `parent_run_id`；⑦ 回放脚本的 `error` 不是数字时报格式错误 |
| D-21 | （新登记）命令策略的解释器清单偏窄；循环里的智能体只能用 `escalate` 结束循环；`temp:` 里的结束标记会残留 | 清单补上 `zsh`、`fish` 等外壳、`wscript`、`cscript`、`mshta` 和 `env`、`wsl`、`busybox`；新增 `exit_loop` 工具；运行时只按本次运行自己成功的 `escalate`、`exit_loop` 调用结束运行，不再读共享状态里的标记（最终审查时改：原来的做法是清除标记，但并行分支共用状态时仍会互相结束） |
