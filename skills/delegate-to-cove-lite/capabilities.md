# cove-lite 能力与证据

`delegate-to-cove-lite` 的参考资料：SKILL.md 第 4 节只放结论，这里放细节、数字和出处。

> 核对于 2026-12-06：cove-lite 提交 `b1238ec`，cove 0.9.3，本机 llama.cpp `b12977` 上的 `qwen4-35b-a3b`（`n_ctx` 55296）。
> cove-lite 的工具、限额、权限或评测结论变了，同步改这里和 SKILL.md 第 4 节（见末尾"维护"）。

## 1. 它是什么

- 一个 Rust 命令行程序：`cove-lite run | resume | sessions | undo | drop`（`crates/cli/src/args.rs`）。
- 只接 **llama.cpp** 的 OpenAI 兼容服务：默认 `http://127.0.0.1:8080`（`--base-url`），启动时读 `/props` 取 `n_ctx`；窗口最低 32k。服务要求密钥时用环境变量 `COVE_LITE_API_KEY`。
- 流程由程序控制，模型每次只回答一个窄问题：**澄清（可跳过）→ 定位 → 执行 ⇄ 步骤验证 → 整体验证 → 总结**。没有计划阶段：整个任务是一个隐式步骤（`crates/stage/src/engine.rs`）。
- "完成"只由程序判定：配置的检查命令全部通过，并且至少有一处净改动。模型自己说完成不算数。
- 状态在数据目录 `~/.cove-lite`（`--data-dir`、`COVE_LITE_DATA_DIR`）：`sessions/`、`locks/`、`projects/`。**从不往工作区写它自己的文件**，也从不 `git commit`。

## 2. 模型能用的动作（全部）

| 阶段 | 动作 |
|---|---|
| 澄清 | `define`（目标、验收标准、`files_hint`、`size`、`questions`） |
| 定位 | `search`、`read`、`note`、`done` |
| 执行 | `read`、`search`、`insert_lines`、`replace_lines`、`edit`、`write`、`shell`、`note`、`step_done` |

每个动作可带 `reason` 和最多 3 条 `notes`（记事实）；`edit`/`write`/行编辑可带 `verify`（`build` 或 `test:<过滤>`，改完立刻跑）和 `finish`（检查通过即结束步骤）。出处：`crates/model/src/actions.rs`、`crates/stage/src/prompts.rs`。

| 动作 | 能做什么 | 限制 |
|---|---|---|
| `read` | 读一个文件的行区间 | 每次默认 150 行（54k 窗口）；超过 300 字符的行被截断；UTF-8、GBK 可读，UTF-16 和二进制拒绝 |
| `search` | 正则搜索（装了 ripgrep 就用，否则内置遍历），遵守 `.gitignore` | 每个文件最多显示 5 行；命中太多只给每个文件的计数 |
| `edit` | 把一段**唯一**的原文换成新文本：先精确匹配，再忽略空白并按文件缩进重排 | 只能改读过的区域；读过之后文件变了会拒绝（`stale_read`）；只改 UTF-8；保留 BOM 和所在行的换行风格；歧义或不安全的匹配拒绝 |
| `insert_lines` / `replace_lines` | 按行号插入、替换 | 行号以最近一次读到的为准，要自下而上改；同样只改读过的区域 |
| `write` | **新建**文件，缺的父目录会建 | 不能覆盖已有文件；一次最多约 R/2 token（54k 窗口约 3.4k token，百来行），更大的要先写骨架再分段补；不能写 `.git/` 里；写被 `.gitignore` 忽略的路径要确认（无人值守即拒绝） |
| `shell` | 在工作区根目录跑一条命令，输出取头 1/3 + 尾 2/3，带退出码和耗时 | 见第 4 节；提示词明确要求构建和测试走 `verify`/`step_done`，不走 shell |
| 步骤/整体验证 | 程序自己按 argv 跑 `--check-build`、`--check-test` | 命令不经过 shell；子进程环境是白名单（见第 6 节） |

Rust 文件的专属机制（`crates/stage/src/test_first.rs`、`declared.rs`、`engine.rs`）：

- **语法守卫**：改动前能被 `syn` 解析、改动后解析不了的 `.rs` 文件，不写入，退回出错位置和附近几行。
- **测试先行**：检查命令是 `cargo test` 时才启用。先让模型写会失败的验收测试（RED），再实现（GREEN）。写不成会放弃该测试，并在总结里警告；测试一直失败而被删除的，结果记 `unverified`。
- **点名接口核对**：请求里用反引号写出的 `pub fn …` 签名、`pub` 字段，如果任务开始时不存在，整体验证时必须存在，否则当作验证失败，回修一轮（`declared.rs`）。

多语言的机制：

- **"和 X 一样处理"**（`analog.rs`）：请求里用反引号写出现有标识符 X 和新标识符 Y，并带"和/跟/与 X 一样""参照/仿照/像 X""like/same as X"之类的措辞，程序记下提到 X 的源码文件（排除测试，最多 12 个），整体验证时列出 X 出现而 Y 没出现的地方，提醒一次。
- **仓库地图**（`repomap.rs`）：用正则抽 Rust、Go、Python、TS/JS、C#、Java 的定义，按引用关系排序，最多 5000 个文件、每个 ≤ 1 MiB。
- **错误提取**（`verify.rs`）：认 cargo、Go、pytest、tsc、MSBuild（`Program.cs(12,5): error CS1002: …`，去掉末尾的 `[项目文件]`，警告不算）的输出格式，加一个通用的 `路径:行` 回退；其他格式回退到原始输出的头尾截取，反馈更粗。`dotnet test` 里失败测试的堆栈不在其中。
- **澄清环节**：请求不少于 25 字符，且含具体线索（路径、反引号、`::`、下划线、括号、带扩展名的文件名，或 test/error/fix/add/测试/修复/实现 这类词），又不是以问号结尾的短问句（不足 80 字符），就跳过澄清。需要澄清时，无人值守会把疑问记成假设继续。

## 3. 限额（54k 窗口，T≈29k，属 Medium 档）

出处：`crates/stage/src/config.rs`、`crates/budget/src/formula.rs`、`engine.rs`。

| 项 | 值 |
|---|---|
| 执行动作 | 默认 20；评测用 `--execute-actions 30`；`done.files` 里每多列 1 个文件 +5，最多 +6 个文件 |
| 定位动作 | 16 |
| 单步骤检查失败 | 3 次 |
| 整体验证失败回修 | 2 轮 |
| 模型调用总数 | 150 |
| 单个工具结果 | ≈ 3.6k token |
| 回复预留 R | ≈ 6.9k token；`write` 一次 ≤ R/2 |
| 评测中单次调用输入最大值 | ≈ 17k token |
| 停止条件 | 动作/调用上限；同一动作重复第 4 次（`loop`）；连续多个动作没有新事实、改动或检查结果（`no_progress`）；连续 2 次回复被截断；上下文溢出 |

窗口越小限额越紧：Small 档（T<24k）定位 12、执行 16、总调用 120。

## 4. 权限模式

出处：`crates/safety/src/permission.rs`。**无人值守时，所有"需要确认"都当作拒绝。**

| 模式 | 写文件 | 只读命令 | 构建/测试 | git、装包、未识别命令 | 危险命令 |
|---|---|---|---|---|---|
| `ask`（默认） | 允许 | 允许 | 问一次，可本会话放行 | 每次都问 | 拒绝 |
| `auto` | 允许 | 允许 | 允许 | 每次都问 | 拒绝 |
| `eval` | 允许 | 允许 | 只放行你配置的检查命令 | 拒绝 | 拒绝 |

- 另外：写被 `.gitignore` 忽略的文件、读敏感文件（`.env`、密钥）要确认，`eval` 下直接拒绝；`.git/` 下的文件任何模式都不能写；工作区之外的路径一律不可达（符号链接和 `..` 先解析再判断）。
- 委派用 `--mode eval --non-interactive`：评测跑的就是这一组，也是最严的一组。
- 所以无人值守时它**做不到**：`git` 的写操作、`npm install`/`cargo add`/`dotnet restore`、`rm`/`mv`、代码生成和格式化工具、联网命令。

## 5. 检查点、撤销、恢复

- 每次 `edit`/`write` 之前，先把目标文件备份到 `sessions/<ID>/checkpoints/`（临时文件 + fsync + rename），并记下前后哈希；崩溃后下次 `run`/`resume`/`undo` 先做恢复。
- 非只读 shell 前后各取一次 `git status` 快照，得到"被 shell 改动的文件"。**不是 git 仓库就没有基线，也没有这项记录**，撤销只保证 `edit`/`write` 的改动。
- `cove-lite undo [ID] [--step N] [--restore-shell-from-head]`：按相反顺序撤销；如果文件在任务之外被别人改过，**整个撤销被拒绝且什么都不动**，要手工处理。
- `cove-lite resume [ID] [--note "补充信息"]`：从停止处继续，计数器保留，限额续期（动作、回修轮数、检查失败数、调用数各续一份）；`--note` 会作为用户事实加进上下文。`--mode`、`--execute-actions` 等运行选项不保存，`resume` 时要重新传；检查命令保存在会话里，不用重传。
- 同一工作区同时只能有一个会话（`locks/`，记录进程号和启动时间）。上一个进程崩了留下的陈旧锁，下一个命令会先对旧会话做恢复再接管。

## 6. 子进程环境

出处：`crates/infra/src/env.rs`。检查命令和 shell 只拿到：平台基础变量（`PATH`、`TEMP`、`USERPROFILE`、`LOCALAPPDATA`、`APPDATA`……）、工具链变量（`CARGO_HOME`、`RUSTUP_HOME`、`CARGO_TARGET_DIR`、`GOPATH`、`GOCACHE`、`GOPROXY`、`NODE_PATH`、`JAVA_HOME`、`SSL_CERT_FILE`……），以及 MSVC 的 `INCLUDE`/`LIB`。**没有代理变量**；名字含 `KEY`、`TOKEN`、`SECRET`、`PASSWORD`、`PASSWD`、`CREDENTIAL`、`AUTH` 的一律剔除。所以检查命令必须能离线、免凭据地跑。

## 7. 退出码与停止原因

退出码：`0` passed，`2` unverified，`3` stopped，`1` 出错，`130` 被中断。

`unverified` 的三种来源：没配检查命令；检查都通过了但没有净改动；验收测试一直失败而被删除。

| `stop_reason` | 含义 | 建议 |
|---|---|---|
| `action_limit` | 执行动作用完 | 做了一部分，看 diff 决定保留接手还是撤销 |
| `k_fix` | 同一步骤检查失败满 3 次 | 同上；失败原因在报告的 `Failing check` |
| `verify_all_rounds` | 整体验证回修 2 轮后仍失败 | 同上 |
| `no_progress` / `loop` | 绕圈或久无进展 | 同上 |
| `call_limit` | 模型调用满 150 次 | 任务对它太大，自己做 |
| `locate_no_facts` | 定位阶段一条事实都没记下 | 它没找到要改的地方，自己做 |
| `task_too_large` | 必需上下文放不进预算 | 任务太大，拆小或自己做 |
| `clarify_invalid` | 连续两次任务定义不合格 | 提示词不清，自己做 |
| `response_truncated` / `overflow` | 回复被截断 / 上下文溢出 | 自己做 |
| `check_unrunnable` | 配置的检查命令跑不起来 | 先自己跑一遍检查命令找原因 |

停止报告的格式：`STOPPED in stage <阶段>: <原因>`、`Last failures`、`Changes kept (not rolled back)`、`Failing check`、`Next: …`。成功时是 `Outcome: …`、`Changed files:`、`Checks:`、可能的 `Not done:` 和 `Warning:`，最后一行永远是 `session <ID>: <结果> (exit N)`。

退出码 1 的常见报错（写到 stderr，没有创建会话）：`cannot reach the llama.cpp server at <URL>: …`；`run` 遇到工作区被占：`workspace is in use by session <ID> (pid <PID>)`（`resume`、`undo` 里是 `workspace is locked by session …`）；`unknown option …`、`run needs --prompt TEXT or --prompt-file FILE`。

## 8. 评测证据

配置：`cove-lite run --mode eval --non-interactive --schema flat --execute-actions 30`，窗口 54k（55296），种子 1，每任务 1 次。任务是 cove 仓库（Rust）的 5 个真实历史提交，prompt 写得具体（点名文件、签名、行为和检查命令），用隐藏测试判定。详见 `eval/tasks/README.md`、`eval/results/*/report.md`。

`qwen4-35b-a3b` 最近一轮（`20261205-qwen4-final7-all-s1`）：**5/5 通过**。耗时取自 `results.json`；改动行数取自本机 `runs/<任务>/54k/0-1/agent.diff`（`runs/` 被 `.gitignore` 排除，不在仓库里）。

| 任务 | 类型 | 文件数 | agent 改动 | agent 耗时 |
|---|---|---|---|---|
| `cove-classify-rewrite-tests` | 补测试 | 1 | +40 | 533 s |
| `cove-critical-paths` | bugfix（安全检查） | 2 | +40 −13 | 620 s |
| `cove-model-next` | 小功能 | 2 | +49 −1 | 672 s |
| `cove-trust-turn-minutes` | bugfix（信任检查） | 1 | +193 −1（含测试） | 1051 s |
| `cove-live-output` | 小功能（配置项） | agent 改 3、参考答案 5 | +32 | 1402 s |

平均每个任务约 29 次模型调用、24 万输入 token（缓存命中 77%）、4.6k 输出 token；agent 耗时中位 11 分钟，P90 21 分钟；加上检查命令的编译，一个任务从开始到结束 12~24 分钟。

**这个数字要打折看：**

- **样本极小**：5 个任务、1 个种子；0007 的口径是"≤ 8 个任务只报告观察，不下结论"。
- **不是盲测**：同一个模型的三轮全量评测依次是 4/5、3/5、5/5，每轮之间都根据上一轮的失败改了流程（点名接口核对、"和 X 一样处理"、RED 时限、缺 `path` 补全等，见 `docs/design-final/0003-stage-machine.md` 的"三种兜底"）。最后一轮 5/5 是在针对这 5 个任务加固之后取得的；标为 holdout 的 `cove-live-output` 正是这几轮加固的主要对象。
- **换模型就掉**：`qwen3-coder-30b-a3b` 在同一套流程上是 0/5 到 1/5（多轮，停在 `action_limit`、`loop`）。
- **全是 Rust、全是 cove 仓库、全是 `cargo test`**：测试先行、语法守卫、点名接口核对都只对 Rust 生效。
- **`passed` 不等于对**：`cove-live-output` 通过了隐藏测试，但它自己的总结里有 `[analog] live_output like show_reasoning - failed`，并警告三条验收测试"没有干净的失败记录"。任务点明"和 `show_reasoning` 一样处理"，没处理到的地方它自己都标出来了。

## 9. 本机真实使用里看到的（2026-12-05~13）

会话记录（`~/.cove-lite/sessions`，5 个会话）：

- 让它"介绍一下这个项目"（3 次）：没有任何改动；走完的两次用了 18~23 次模型调用，结果 `unverified`。**问答不是它的活。**
- "在 `D:\github\demo` 创建一个 C# 的 agent 项目"，工作区却是 cove-lite 自己的目录：模型先写 `D:\github\demo\Agent.csproj`，被工作区边界拒绝（`outside_workspace`），随后改写到工作区里，在 cove-lite 仓库根目录留下了 `Agent.csproj`、`Program.cs` 等文件。**别的目录它够不着，却会悄悄写到身边。**另外，从零创建项目是绿地任务，不在评测范围内。
- 这 5 个会话都没配检查命令，结果都是 `unverified`。**检查命令是它的完成标准**，要由调用方传进去。

写技能时按 SKILL.md 的命令实际跑了一次（临时 Rust 仓库，1 个文件；提示词是修一个单位换算 bug、加 `d` 单位、单位大小写不敏感、溢出返回 `Err`、补三个测试；`--mode eval --non-interactive --execute-actions 30 --check-test "cargo test --offline"`，同一块 GPU 上还有别人的会话在跑）：

- 约 5 分钟、十几次模型调用，退出码 0，`Outcome: passed`，改动 `src/lib.rs +15 −2`；`undo` 把文件原样还原。
- **漏了一条要求，但 `passed`、总结还说做到了**：溢出那条，它只补了一个测试（`parse_duration("99999999999999999999s")`），这个数连 `u64` 都装不下，解析阶段本来就返回 `Err`；真正会溢出的 `n * secs` 一行没改。另写一个 `"100000000000000000d"` 的测试，立刻 panic：`attempt to multiply with overflow`。总结里的警告其实指出了问题：`overflow (passed before any implementation; never seen failing)`。
- 教训：提示词里的每条要求要配具体输入和期望输出；收到 `passed` 后要逐条对照要求审查 diff，不能只看检查结果和总结。
- 验证这条教训：同一个任务，把每条要求改写成"输入 → 期望输出"（溢出那条写成 `parse_duration("100000000000000000d")` 返回 `Err`，并说明现在会 panic），再跑一次（约 7.5 分钟，GPU 被别人占着，每次调用更慢）：这次用 `checked_mul`/`checked_add` 做了溢出保护，测试用的就是提示词里的输入，所有要求都满足；另外写的"加法溢出""原有错误信息不变"测试也都通过。**只是一次对比，说明方向，不说明概率**，审查照样不能省。
- 另一次是命令经过两层 shell（PowerShell 调 `bash -c`），`--conventions` 里的分号截断了命令，`--mode eval`、`--data-dir`、`--base-url` 都悄悄丢了，它照样启动了一个 `ask` 模式的会话。所以 SKILL.md 要求核对开头的 `mode eval, non-interactive`。

### C# 项目的批处理（2026-12-11～13，`demo/agent`）

不是评测，是一次真实交付：cove 把一个 C# 智能体项目拆成 L 系列卡，每张卡先写好骨架和先红测试，交给 cove-lite 用批处理脚本无人值守串行跑（`qwen4-35b-a3b`，`n_ctx` 65536）。逐卡记录在 `demo/docs/0009-execution-log.md` 第 2、3 节。

- **规模**：cove-lite 独立完成 36 行记录（含返工卡），开始后由 cove 接手 5 行（L-03、L-14、L-17b、L-19b、L-21b）。批处理 7 一次跑了 41 张卡（L-25～L-64 加 L-25b），约 7 小时全部 PASS，越权 0 次。
- **续跑**：L-03、L-08 首次回复被截断两次（退出码 3），续跑并在提示词里加“每个动作只替换一个方法、不超过 40 行”后通过，此后不再出现。L-17、L-21、L-64 都是第二次续跑后才通过；L-17b、L-25 续跑 2 次仍失败。
- **测试全绿但边界错**：L-03、L-05～L-09、L-12 审查时发现边界错误（null、参数校验、截断边界、失败时值残留），都是 cove 的先红测试没覆盖，补测试后返工。
- **风格**：一行多条语句、if 不加花括号、变量名缩写反复出现，测试发现不了，靠审查和整理型返工。
- **整理型返工改了字面量**：L-17b 只要求改名、加空行，它把 `<think>.*?</think>` 改成一串凭空编出来的模式，续跑也没改回。
- **孤立 CR**：L-14 写出的两个文件有孤立的 CR，编译和测试都通过；之后批处理脚本每卡结束自动规范换行。2026-12-13 起 `edit`、`insert_lines`、`replace_lines` 把模型新文本里多余的 `\r`（单独出现，或在 `\n` 前重复）当作一个换行，`write` 让新文件只用一种换行（`crates/tools/src/edit.rs` 的 `model_text_to_lf`）。
- **集成**：各卡的类测试全绿，但“接到命令行”这一步没有卡负责，后期由 cove 补齐并写端到端测试；交付前的独立 AI 审查报约 60 条（严重 11 条），多是跨卡的集成和安全问题。
- **C# 的构建错误**：当时 MSBuild 的 `Program.cs(12,5): error CS1002: …` 不被提取，cove-lite 收到的是原始输出的头尾截取。2026-12-13 起 `crates/tools/src/verify.rs` 的 `MSBUILD` 能提取。

## 10. 外推区：能用，但没评测过

- **非 Rust 语言**：工具、仓库地图、错误提取（Go、pytest、tsc、MSBuild）都支持，但没有任何评测，也没有测试先行和语法守卫。
- **非 cargo 的测试命令 + 按用例过滤**：`verify: "test:<过滤>"` 只是把过滤条件追加成命令的最后一个参数（cargo 会加在 `--` 后面）。`pytest` 追加一个参数没问题；`dotnet test`、`go test` 追加一个裸参数可能是非法用法，白白消耗一次检查失败。非 cargo 的项目，传整体检查命令，并在提示词里写明"验证用不带过滤的 `test`"。
- **其他模型**：评测过两个，只有 `qwen4-35b-a3b` 通过；`qwen3-coder-30b-a3b` 不行。
- **32k 窗口**：设计目标，评测里没有成功的记录（9B、30B 在 32k 都是 0/5）。
- **大仓库**：仓库地图最多 5000 个文件；更大的仓库定位会更吃力。
- **新建文件很多的任务**：`write` 一次有上限，没有评测。

## 11. 维护

下面这些变了，就回头改本文件和 SKILL.md 第 4 节：

| 变化 | 看哪里 |
|---|---|
| 动作、工具、限制 | `crates/model/src/actions.rs`、`crates/tools/src/*.rs`、`crates/stage/src/prompts.rs` |
| 限额、阶段 | `crates/stage/src/config.rs`、`engine.rs`、`docs/design-final/0003-stage-machine.md` |
| 权限 | `crates/safety/src/permission.rs`、`classify.rs` |
| 命令行选项、退出码 | `crates/cli/src/args.rs`、`main.rs` |
| 评测结论、已验证的模型 | `eval/results/*/report.md`、`eval/tasks/README.md` |
| cove 的 shell 工具时限、技能格式 | cove 仓库 `docs/reference.md`（"Shell 时限"、"Skills"） |

新的评测（尤其是盲测、非 Rust、别的模型）出来后，把对应项从第 10 节挪到第 8 节，并更新 SKILL.md 里"已验证模型"一行。
