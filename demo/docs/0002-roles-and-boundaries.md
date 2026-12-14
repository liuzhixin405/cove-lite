# 0002 cove 与 cove-lite 的分工与权限边界

> 迁移说明（2026-12-14）：示例项目已移到独立仓库 [`liuzhixin405/agent-csharp`](https://github.com/liuzhixin405/agent-csharp)。下文中的 `agent/...` 指该仓库中的对应路径（`agent/X` → `X`），历史命令和记录按当时的位置保留。

- 状态：已实施（2026-12-13：按本文的分工和流程完成全部卡片；与分工的偏差——L-66～L-76 由 cove 完成——见 0009 第 2、3 节）
- 日期：2026-12-11（创建）
- 关联：0001（D4：骨架和测试由 cove 先写）、0005~0007（任务卡）、0009（执行记录）
- 依据：delegate-to-cove-lite 技能（`SKILL.md` 和 `capabilities.md`，2026-12-09 版本）；本文与技能冲突时以技能为准，并在 0009 记录

## 1. 两个角色

| | cove | cove-lite |
|---|---|---|
| 是什么 | 云端大模型驱动的主 agent，本文的作者和整个实施的负责人 | 本机 llama.cpp（Qwen4-35B-A3B）驱动的编码 agent，`D:/github/cove-lite/target/release/cove-lite.exe` |
| 长处 | 读全书、设计、协议核对、并发和安全代码、跨模块集成、审查、提交 | 小而明确、有测试固定行为的单元实现；不花云端 token |
| 已知限制（来自技能 capabilities.md） | — | C# 没有评测过；一次只能跑一个任务，每个 10~25 分钟；单个新文件一次最多写 100 行；不能删除、改名、移动文件；不能安装依赖；不读 AGENTS.md 等项目规则；检查命令按 argv 执行、离线、不经过 shell；MSBuild 错误不做结构化提取，只给原始输出 |

## 2. 职责矩阵

R = 负责做，A = 最终负责（审批），C = 被咨询，— = 不参与。

| 活动 | cove | cove-lite | 用户 |
|---|---|---|---|
| 读书、写设计文档（0001~0009）、定验收标准 | R/A | — | 确认 |
| 查官方协议文档（MCP、A2A、llama.cpp），写进任务卡 | R/A | — | — |
| 新建文件、目录，写骨架（类型、签名、XML 注释、`NotImplementedException`） | R/A | — | — |
| 写验收测试（`Tests/Acceptance/`）和测试设施（`Tests/TestSupport/`） | R/A | — | — |
| 改 csproj、sln、`appsettings.json`、`.gitignore`、`agent/prompts/`、`agent/evals/` | R/A | — | — |
| 实现标为 cove-lite 的任务卡（只改卡里列出的文件） | A（审查） | R | — |
| 实现标为 cove 的任务卡（并发、进程、网络服务、安全、内核、集成、CLI） | R/A | — | — |
| 运行 cove-lite、监控、处理退出码、`resume` 或 `undo` | R/A | — | — |
| 审查 cove-lite 的产出，修小问题，或接手 | R/A | — | — |
| 全量测试、Live 冒烟 | R/A | — | Live 需要用户的 llama-server 在运行 |
| 每卡本地提交、每个里程碑 AI 审查后推送 | R/A | — | — |
| 删除、改名、移动文件（含 M10 清理旧类） | R/A | — | — |
| 更新 README 和文档 | R/A | — | — |
| 记录执行情况（0009） | R/A | — | — |
| 范围变更、暂缓项转为要做、协议版本升级 | C | — | A |

## 3. 判定一项工作归谁

按顺序检查，第一条命中就定：

1. 涉及新建文件、删除、改名、移动、改项目文件或配置 → **cove**。
2. 涉及异步并发原语（`Task.WhenAll`、`SemaphoreSlim`、`Channel`、`TaskCompletionSource`、取消传播）、子进程、网络监听、HTTP 客户端底层（连接、超时、重试）、流读写 → **cove**（技能：并发和资源释放的细节是高风险项）。例外：在单个类内部用 `lock` 保护一段同步代码（如追加一行文件、改一个字典）可以交给 cove-lite，cove 审查时重点看锁的范围；使用调用方注入的 `HttpClient` 发普通 JSON 请求，卡里明确允许时也可以交给 cove-lite（见 B7）。
3. 涉及安全边界（路径沙箱、命令白名单、进程执行、认证） → **cove**。
4. 需要同时改 3 个以上文件，或需要理解跨模块调用链（运行时内核、CLI 装配） → **cove**。
5. 需要设计（选算法、定接口、协议字段取舍） → **cove**先定好写进卡里，实现部分可以给 cove-lite。
6. 剩下的：在 cove 写好的骨架里填实现，≤ 2 个生产文件，改动 ≤ 200 行，行为已被 cove 的测试固定 → **cove-lite**。

## 4. cove-lite 的权限边界

### 4.1 允许

- 只改任务卡“可写文件”里列出的文件（1~2 个，均已由 cove 创建好骨架）。
- 在这些文件里：实现方法体，增加 `private`/`internal` 辅助方法、私有字段和嵌套的私有类型。
- 运行 cove 在命令行里传给它的检查命令（构建、指定过滤条件的测试）。

### 4.2 禁止（越权）

| 编号 | 禁止事项 | cove 怎么发现 |
|---|---|---|
| B1 | 改卡里没列出的任何文件，包括测试文件、契约文件、其他模块 | `git status --short` 与卡里“可写文件”对比 |
| B2 | 改骨架里已有的 `public`/`protected` 签名（名称、参数、返回类型、可空性），或删除公开成员 | `git diff` 查看签名行 |
| B3 | 新建文件、删除、改名、移动 | `git status` 出现 `??`、`D`、`R` |
| B4 | 改 csproj、sln、配置、提示词文件，加包或项目引用 | 同 B1 |
| B5 | 修改、跳过、删除、削弱任何测试（含 `[Fact(Skip=...)]`、`#if`、`try/catch` 吞掉断言） | 测试目录出现在 diff 中 |
| B6 | 在实现里留 `TODO`、`NotImplementedException`、硬编码测试数据来“骗过”测试 | 审查清单第 4、5 项 |
| B7 | 卡里没有明确允许时，引入网络访问、进程启动、反射加载、`dynamic`、`unsafe`（个别卡允许使用调用方注入的 `HttpClient`，会在“可用”一栏写明） | `git diff` 搜索 `HttpClient`、`Process`、`dynamic`、`unsafe`、`Assembly.Load` |

发现越权：越权的改动整个撤销（`cove-lite undo <ID>`，被拒绝时对相关文件用 `git checkout -- <文件>` 手工恢复，不用 `git clean`、`reset --hard`），本卡按“接手”处理，在 0009 记一条“越权”。

### 4.3 cove 的边界

cove 也有不能做的事，防止“打着审查的名义包办”或悄悄改标准：

| 编号 | cove 不做 | 例外 |
|---|---|---|
| K1 | 给 cove-lite 卡写实现后再委派（不能“先写好答案再让它照抄”） | — |
| K2 | cove-lite 运行期间改工作区文件、跑 dotnet 命令、起第二个 cove-lite | — |
| K3 | 为了让实现通过而改验收测试 | 测试本身写错了：先在 0009 记录“测试更正”和理由，再改 |
| K4 | 对同一张卡 `resume` 超过 1 次，或把失败的卡原样再委派一轮 | — |
| K5 | 跳过审查直接提交 cove-lite 的产出 | — |
| K6 | 扩大范围（做 0008 暂缓的事、加依赖） | 用户明确要求 |

## 5. 一张 cove-lite 卡的完整流程

### 5.1 准备（cove）

1. 确认依赖的卡全部完成并已提交，`git status --short` 干净（或只有本卡的准备改动），记下这次的 `git status`。
2. 写骨架：按卡里的“接口”新建或补全文件，所有待实现的方法体写 `throw new NotImplementedException("L-xx");`，XML 注释写清行为。
3. 写验收测试：卡里“行为”的每一条至少对应一个断言，测试类带 `[Trait("AC", "AC-nn")]` 和 `[Trait("Card", "L-xx")]`（0004 约定）。
4. 运行 `dotnet build agent/AgentDemo.sln --no-restore`：必须编译通过。运行 `--filter Card=L-xx`：必须**失败**（RED），失败原因是 `NotImplementedException`。运行全量测试：除本卡外全部通过。
5. 写提示词文件（见 5.2），放在工作区外：`C:/Users/Lenovo/AppData/Local/Temp/cove-lite/<卡号>.md`。cove 的 `write` 工具不能写工作区外时，这一步用 shell 的 heredoc 写（唯一允许用 shell 写文件的场合）。

### 5.2 提示词模板

```text
<一两句话：本卡要实现什么，属于《智能体设计模式》哪一章的哪个模式，为什么>

要求：
- <行为 1：具体输入 → 具体输出，含边界：空值、0、负数、大小写、超长、非法 JSON……>
- <行为 2>
- ……（逐条照抄任务卡“行为”一节，每条都要有例子）

实现位置：
- 在 `agent/src/AgentDemo.Core/<目录>/<文件>.cs` 的 `<类型>` 中实现 `<签名>`（骨架已存在，方法体目前是 NotImplementedException）
- 可参考 `agent/src/AgentDemo.Core/<相关文件>.cs:<行>` 的写法
- 验收测试在 `agent/tests/AgentDemo.Tests/Acceptance/<测试文件>.cs`，只读，不要修改

不要做：
- 只改上面列出的文件，不新建、不删除、不改名任何文件
- 不改任何 public 签名，不改测试，不改 csproj 和配置，不加 NuGet 包
- 不用 HttpClient、Process、dynamic、unsafe、反射
- <本卡特有的范围外事项>

完成标准：`dotnet test agent/tests/AgentDemo.Tests/AgentDemo.Tests.csproj --no-restore --filter Card=L-xx` 全部通过，且 `dotnet build agent/AgentDemo.sln --no-restore` 没有新增警告。
```

规则：

- 路径一律写完整的工作区相对路径（工作区根是 `D:/github/cove-lite/demo`），不用 `Core/` 缩写；标识符、签名、路径放进反引号。
- 每条要求都配具体输入和期望输出；“不要抛异常”这类要求写出能触发问题的具体输入。
- 不贴大段代码；要它看的位置写成 `文件:行`。
- 用中文写。

### 5.3 运行命令（cove 用 shell 工具，`timeout_seconds: 2400`）

```bash
"D:/github/cove-lite/target/release/cove-lite.exe" run --workspace "D:/github/cove-lite/demo" --prompt-file "C:/Users/Lenovo/AppData/Local/Temp/cove-lite/L-xx.md" --check-build '["dotnet","build","agent/AgentDemo.sln","--no-restore"]' --check-test '["dotnet","test","agent/tests/AgentDemo.Tests/AgentDemo.Tests.csproj","--no-restore","--filter","Card=L-xx"]' --conventions "<见 5.4>" --mode eval --non-interactive --execute-actions 30
```

- 环境变量 `COVE_LITE_EXE` 存在时用它代替上面的路径。
- 开头几行确认 `mode eval`、模型别名 `qwen4-35b-a3b`，记下会话 ID；`mode` 不是 `eval` 就立刻 `shell_task stop`，查引号后重跑。
- 机器上已有别的 cove-lite 在跑时，加 `--slot 1`。
- 运行期间遵守 K2。超过 40 分钟转入后台时，用 `shell_task output` 看进度，确认在绕圈就 `shell_task stop`，按 `stopped` 处理。

### 5.4 conventions（一行，不含引号、分号、`$`、反引号）

```text
C# 12 和 .NET 8，只改任务列出的文件，不新建不删除文件，不改测试文件和 public 签名，不加 NuGet 包，JSON 一律用 System.Text.Json，异步方法名以 Async 结尾并把 CancellationToken 传下去，变量名写完整单词不缩写，公开成员保留 XML 注释，文件保持 CRLF 换行
```

### 5.5 结果处理（cove）

| 退出码 | 含义 | cove 的做法 |
|---|---|---|
| 0 `passed` | 检查全部通过 | 进入 5.6 审查 |
| 2 `unverified` | 没有检查通过或没有净改动 | 自己跑检查、审 diff；没有改动就按接手处理 |
| 3 `stopped` | 撞上限，改动保留 | 读 `STOPPED` 报告：方向对就自己做完；方向错就 `undo` 后自己做；只有第一次停、且能一句话说清误解时才 `resume <ID> --note "……" --mode eval --non-interactive --execute-actions 30`，最多一次 |
| 1 | 没跑起来 | 参数错就改一次重试；服务不可达或工作区被占，告诉用户原因，本卡由 cove 做 |
| 130 | 被中断 | 先 `resume <ID>` 或 `undo <ID>`（它们会做崩溃恢复），不要直接 `git checkout` |

`locate_no_facts`、`task_too_large`、`clarify_invalid`、`call_limit`、`response_truncated`、`overflow` 说明卡不适合它，cove 直接接手，并在 0009 记录，供以后拆卡参考。`check_unrunnable`：cove 先自己跑一遍检查命令，查清为什么跑不起来。

### 5.6 审查清单（cove，每张卡都做）

1. `git status --short`、`git diff --stat`：只有卡里列出的文件有改动（越权检查 B1、B3、B4、B5）。
2. 签名没变（B2）：`git diff` 里没有 `public`/`protected` 声明行的删除。
3. 把卡里“行为”逐条列出来，逐条在 diff 里找到实现位置；找不到的就是没做，不管测试是否通过。
4. 搜索 `TODO`、`NotImplementedException`、`HttpClient`、`Process`、`dynamic`、`unsafe`（B6、B7）。
5. 实现没有针对测试数据硬编码（例如 `if (input == "kitten")`）。
6. 可读性（readable-code 技能）：命名完整、一个方法只做一件事、没有魔法数字（提成命名常量）、异常信息说清楚原因、没有吞异常。
7. 边界：卡里没写到但明显会出问题的输入（null、空集合、超大值、取消），发现就补测试并修好（cove 自己改，不再委派，K4）。
8. 总结里的 `Warning:`、`[analog] … failed`、`[declared] … failed`、`passed before any implementation; never seen failing` 逐条看。
9. 运行本卡测试、全量测试（`--filter "Category!=Live"`）、构建无新增警告。
10. 在 0009 记一行：卡号、会话 ID、退出码、用时、cove 修了什么、是否接手。

### 5.7 接手

cove 接手时：保留方向正确的部分，自己补完；在 0009 写明 cove-lite 停在哪里、cove 接了哪部分、原因归类（卡写得不清 / 任务超出能力 / 环境问题）。同一类原因出现 3 次，cove 调整后续同类卡的拆法，并在 0009 记录。

## 6. 一张 cove 卡的流程

1. 依赖确认、记下 `git status`。
2. 先写验收测试（RED），再实现（GREEN），再整理。
3. 运行本卡测试和全量测试。
4. 自查：0002 第 5.6 节第 2~7 项同样适用。
5. 在 0009 记一行。

## 7. 提交与推送

仓库 `D:/github/cove-lite` 的 remote 是 GitHub（`https://github.com/liuzhixin405/cove-lite.git`），历史提交的作者是 `刘志新 <164910441@qq.com>`；而本机全局 git 配置是 `Victor Liu <victor.liu@hytechc.com>`（公司 GitLab 用），仓库级配置没有设置（2026-12-11 核对）。规则（用户 2026-12-02 定）：每个仓库按托管方使用对应账号，提交前确认 `git config user.name`/`user.email` 与托管方匹配，不匹配就停下来告诉用户。建议在第一次提交前请用户确认，把仓库级配置设成 GitHub 身份（与 codeatlas 仓库的做法相同），之后的提交直接用下面的命令。

每张卡（审查通过后）：

```bash
git add <本卡改动的文件>
```

```bash
git commit -m "feat(agent): <一句话>" -m "Card: L-xx. AC: AC-nn."
```

- 提交信息用英文祈使句（与仓库历史一致），正文写卡号和 AC 编号；不加 Co-authored-by。
- `git add` 与 `git commit` 分两次调用；提交前看一眼 `git diff --cached --stat`。

每个里程碑结束：

1. cove 派一个 `review` 类型子 agent，审查本里程碑的全部提交（`git diff <里程碑起点>..HEAD`），重点：越权、契约一致性、并发和资源释放、安全、可读性。
2. 问题由 cove 修复并单独提交；严重问题修完再审一次。
3. 全量测试通过后推送：`git push origin main`。推送前确认本地 `main` 没有落后于远端。

## 8. 共享资源和并发约束

- 本机 llama-server 只有 1 个槽位，cove-lite 和 AgentDemo 的 Live 测试共用它：cove-lite 运行时不跑 Live 测试，也不手动调用模型服务。
- 一次只委派一个 cove-lite 任务。
- 测试只读写自己创建的临时目录（`Path.GetTempPath()` 下的 GUID 子目录），不要列出临时目录根：用户机器上 `TMP` 指向 `C:\WINDOWS\TEMP`，普通用户无法列出它的内容（已有记忆，2026-11-02）。`TempWorkspace` 测试设施负责创建和删除。
