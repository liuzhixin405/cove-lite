# demo：cove 和 cove-lite 合作完成的示例项目

这里放的是用 cove（云端模型的编码智能体）和 cove-lite（本地小模型的编码智能体）**在本仓库里实际跑出来的产物**，不是 cove-lite 的源码：

- cove-lite 面向小上下文的本地模型（llama.cpp，32k 起步），主力场景是修 Rust 仓库里的小问题；
- 示例项目是用它们在 Rust 之外完成的一个 .NET 8 控制台智能体（下文简称示例项目），用来观察流程在别的语言、别的题面上能做到什么；
- 它**不参与** `cargo build` / `cargo test`，也**不影响**发布流水线（`.github/workflows/release.yml` 只构建 `cove-lite` 和 `cl-eval`）。

因此：示例里的代码风格、命名、注释与 `crates/` 下的 Rust 约定无关。

## 示例项目：AgentDemo（已移到独立仓库）

示例项目的代码和 README 已于 2026-12-14 移到独立仓库 [`liuzhixin405/agent-csharp`](https://github.com/liuzhixin405/agent-csharp)，本目录只保留设计与过程文档（见下文 [`docs/`](docs/)）。下面提到的示例项目文件路径都相对该仓库的根目录。

一个覆盖《智能体设计模式》一书 21 章模式（见 0001 的“目标”一节）的命令行编码智能体：模型调用、工具（读写文件、搜索、命令执行、计算器……）、规划、路由、反思、多智能体团队、记忆、经验学习、MCP、A2A、RAG 与深度研究、护栏、人机协同、评估等。用法、命令和配置见 [`agent-csharp/README.md`](https://github.com/liuzhixin405/agent-csharp#readme)。

| 路径（在 `agent-csharp` 仓库内） | 内容 |
|---|---|
| `AgentDemo.sln` | 解决方案 |
| `src/AgentDemo.Core/` | 内核：`Runtime/`（运行时、计划、路由分发）、`Llm/`、`Tools/`、`Agents/`、`Memory/`、`Learning/`、`Rag/`、`Reasoning/`、`Safety/`、`Hitl/`、`Mcp/`、`A2a/`、`Evaluation/` 等 |
| `src/AgentDemo.Cli/` | 命令行：`CliApp`、各命令（`Commands/`）、配置 `appsettings.json` |
| `prompts/`、`teams/`、`evals/` | 提示词模板、团队配置、评估集 |
| `tests/AgentDemo.Tests/` | xUnit 测试，按验收标准命名（`Acceptance/ACnn_*.cs`）；`Category=Live` 的测试要连本机模型 |

模型服务写在 `src/AgentDemo.Cli/appsettings.json`：默认 `http://localhost:8080/v1`，模型名 `qwen4-35b-a3b`（与 `eval/` 里评测用的模型一致），`strong` 和 `fast` 两个档案。改成你自己的 llama.cpp 地址即可。

### 运行

需要 .NET 8 SDK（更高版本的 SDK 能编译 `net8.0` 目标）。

```bash
git clone https://github.com/liuzhixin405/agent-csharp
cd agent-csharp
dotnet build AgentDemo.sln                                                   # 编译
dotnet test tests/AgentDemo.Tests/AgentDemo.Tests.csproj --filter "Category!=Live"   # 离线测试（不需要模型）
dotnet run --project src/AgentDemo.Cli -- run "读 README.md 并用一句话总结"           # 运行（先起好 llama.cpp 服务）
```

## 是怎么做出来的

设计和过程文档在 [`docs/`](docs/)，按编号阅读。文档里的 `agent/...` 是示例项目移动前的路径，`agent/X` 对应 [`agent-csharp`](https://github.com/liuzhixin405/agent-csharp) 仓库里的 `X`（例如 `agent/src/...` → `src/...`），历史命令和记录按当时的位置保留：

| 文档 | 内容 |
|---|---|
| `0001-overall-design.md` | 总体设计：目标、范围、架构、契约、命令、数据目录、里程碑 |
| `0002-roles-and-boundaries.md` | cove 和 cove-lite 的分工、边界与流程 |
| `0003-pattern-mapping.md` | 书中每章的模式在代码里的对应 |
| `0004-acceptance-criteria.md` | 验收标准 AC-01～AC-47，每条对应可一条命令跑完的测试 |
| `0005`～`0007` | 任务卡：`L-nn` 交给 cove-lite，`C-nn` 由 cove 完成 |
| `0008-deferred.md` | 不做和暂缓的事（范围之外） |
| `0009-execution-log.md` | 执行记录：每张卡的执行者、会话、审查发现、偏差、验收对照 |

分工：cove 写设计、契约、骨架和测试，做集成和审查；cove-lite 按卡片在骨架里实现单个类（每张卡只许改卡片列出的文件，批处理脚本自动验证构建、测试并检查越权）。L-01～L-65 由 cove-lite 完成，L-66～L-76 实际由 cove 完成，原因见 0009。

最终结果（2026-12-13）：构建 0 警告；离线测试 2137 个全部通过；AC-01～AC-47 逐条通过；连本机模型的 Live 测试 3 个通过。

## 提交与忽略

示例项目**的源码全部提交**在 `agent-csharp` 仓库里（`.cs`、`.csproj`、`.sln`、`.json`、`.md`），以下内容由该仓库的 `.gitignore` 排除，不进仓库：

- `bin/`、`obj/`：构建产物，可以随时重新生成；
- `.vs/`、`*.user` 等：IDE 本地文件；
- `.agent/`：运行时数据目录（会话、记忆、trace、备份）；
- `src/AgentDemo.Cli/README.md`、`src/AgentDemo.Cli/my_project/`、`src/AgentDemo.Cli/project/`：早期运行把 CLI 目录当成工作区时留下的脚手架，属于运行痕迹，不是示例代码。

cove-lite 的会话记录在本机 `~/.cove-lite`，没有随仓库保存；0009 里记了每张卡的会话 ID。
