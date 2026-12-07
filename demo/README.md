# demo：cove-lite 生成的示例项目

这里放的是 **cove-lite 自己在本仓库里跑出来的产物**，不是 cove-lite 的源码，也不是手工写的参考实现：

- cove-lite 面向小上下文的本地模型（llama.cpp，32k 起步），主力场景是修 Rust 仓库里的小问题；
- `agent/` 是用它在 Rust 之外生成/修改一个 .NET 8 控制台 agent 的示例（下文简称示例项目），用来观察流程在别的语言、别的题面上产出什么；
- 它**不参与** `cargo build` / `cargo test`，也**不影响**发布流水线（`.github/workflows/release.yml` 只构建 `cove-lite` 和 `cl-eval`）。

因此：示例里的代码风格、命名、注释与 `crates/` 下的 Rust 约定无关，读的时候按“模型的产物”看，不要按本仓库的代码标准要求它。

## 示例项目：`agent/`（AgentDemo）

一个 .NET 8 控制台 agent：拼系统提示词 → 调 OpenAI 兼容接口 → 解析 JSON 动作 → 在注册的工具里执行 → 直到 `done` 结束。

| 路径 | 内容 |
|---|---|
| `agent/AgentDemo.sln` | 解决方案 |
| `agent/src/AgentDemo.Core/` | 引擎（`Engine/AgentLoop.cs`）、动作解析（`Parser/`）、工具（`Tools/`：read、write、search、edit、note、done）、模型与工作区服务（`Services/`） |
| `agent/src/AgentDemo.Cli/` | 入口 `Program.cs`、`ConsoleUserInterface.cs`、配置 `appsettings.json` |
| `agent/tests/AgentDemo.Tests/` | xUnit 测试（AgentLoop、工具、工作区、解析器等） |

生成/运行它时连接的模型服务写在 `agent/src/AgentDemo.Cli/appsettings.json`：默认 `http://localhost:8080/v1`，模型名 `qwen4-35b-a3b`（与 `eval/` 里评测用的模型一致）。这个文件只是示例配置，改成你自己的 llama.cpp 地址即可。

### 运行

需要 .NET 8 SDK（更高版本的 SDK 能编译 `net8.0` 目标）。

```bash
cd agent
dotnet build AgentDemo.sln        # 编译
dotnet test AgentDemo.sln         # 跑测试
cd src/AgentDemo.Cli && dotnet run   # 运行（先起好 llama.cpp 服务）
```

### 提交前修过的一处

`agent/src/AgentDemo.Core/Interfaces/IUserInterface.cs` 原本是**空文件**（只创建了文件、没写入内容），`IUserInterface` 类型不存在，整个解决方案编译失败（`CS0246: 未能找到类型或命名空间名"IUserInterface"`）。提交前按 `ConsoleUserInterface` 的实现和 `Program.cs` 的调用补全了接口成员（`Display`、`DisplayError`、`DisplaySuccess`、`PromptAsync`、`ConfirmAsync`、`ShowProgress`），文件里的 `<remarks>` 也写明了这一点。除此之外没有改示例逻辑。

修完实测（.NET SDK 10.0.402，目标 `net8.0`）：

```
dotnet build AgentDemo.sln   → 已成功生成，0 个警告、0 个错误
dotnet test  AgentDemo.sln   → 通过 64，失败 0
```

## 提交与忽略

示例项目**的源码全部提交**（`.cs`、`.csproj`、`.sln`、`.json`、`README.md`），以下内容由 `agent/.gitignore` 排除，不进仓库：

- `bin/`、`obj/`：构建产物，可以随时重新生成；
- `.vs/`、`*.user` 等：IDE 本地文件；
- `agent/src/AgentDemo.Cli/README.md`、`agent/src/AgentDemo.Cli/my_project/`、`agent/src/AgentDemo.Cli/project/`：早期运行把 CLI 目录当成 agent 工作区时留下的脚手架 README 和空目录，属于运行痕迹，不是示例代码。

仓库里没有保留这次生成的 cove-lite 会话记录（`~/.cove-lite` 状态数据没有随仓库保存），所以“哪一轮、哪次任务生成的”无从回溯；能确认的是这些文件由 cove-lite 的运行写入，配置见上面的 `appsettings.json`。
