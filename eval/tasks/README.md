# MVP 评测任务集

0007《评测集与基线》"最小评测阶段（MVP）"的第一批任务：5 个任务，全部来自 `D:/github/cove`（Rust）的真实历史提交。`codeatlas` 只有 10 个提交，每个都改动几十到几百个文件，不适合拆成小任务，所以这一批没有用它。

格式见 0007 第 1 节：每个任务目录里有 `task.toml`、`prompt.md`、`hidden/` 和 `patch.diff`，仓库别名在 `eval/repos.toml` 里定义。

## 任务一览

| id | 类别 | 文件数 | 划分 | 初始提交（`commit`） | 参考答案来源 | 判定命令（`judge`） |
|---|---|---|---|---|---|---|
| `cove-trust-turn-minutes` | bugfix | 1 | dev | `1b4224f3785b…` | `1b0cbd3` 原样 | `cargo test --offline --test hidden_trust_turn_minutes` |
| `cove-model-next` | feature | 2 | dev | `1b0cbd3f9c54…` | `4d939a3` 原样 | `cargo test --offline --test hidden_model_next` |
| `cove-classify-rewrite-tests` | test | 1 | dev | `d80cde88f4f1…` | 自己写的测试（`d80cde8` 加了函数但没加测试） | 变异判定，见下文 |
| `cove-critical-paths` | bugfix | 2 | holdout | `79f2dc8b84e0…` | `d80cde8` 的一部分（去掉了 `may_rewrite_sources` 和 `gates.rs`、`policy.rs` 的改动） | `cargo test --offline --test hidden_critical_paths` |
| `cove-live-output` | feature | 5 | holdout | `1a8a35a5fdc5…` | `1c6ea4c` 去掉 `docs/reference.md` | `cargo test --offline --test hidden_live_output` |

覆盖 0007 MVP 的要求：bugfix 2 个（隐藏测试都能复现问题）；跨 2 个文件的小功能 1 个（`cove-model-next`）；跨 3～5 个文件的任务 1 个（`cove-live-output`，5 个文件）；补测试任务 1 个（`cove-classify-rewrite-tests`）；holdout 2 个；全部可以在本机离线构建。

所有任务的 `setup` 都是 `cargo test --offline --lib --no-run`：既检查依赖缓存是否齐全（缺了就是"无法判定"），也预先编译好，agent 第一次跑 `check` 时会快一些。`check` 是 agent 也能看到的项目测试（`cargo test --offline --lib <模块>`，`cove-live-output` 还多一条 `cargo build --offline`）。

### 各任务说明

- **cove-trust-turn-minutes**：未受信任的 `.cove.json` 能把 `max_turn_minutes` 设成极大值，绕过信任检查。修复后只允许收紧（正数，并且不超过用户配置的值，用户没配时按默认 60），`commit_gate` 只有关掉才算安全。隐藏测试通过公开的 `config::trust::apply_project_config` 检查 `applied`、`ignored`、`unsupported` 三个列表。
- **cove-model-next**：新增 `/model next <main|fast|auto|名字>`，只为下一个任务指定模型。prompt 指定了公开方法 `ModelRouter::pin_next_task(&self, &str) -> Result<String, String>` 的签名，隐藏测试通过 `ModelPolicy::begin_task` 和 `model_for` 检查只生效一次、`auto` 取消指定、没有快速模型时报错。`commands/model.rs` 里的命令接线只由编译（`check`）覆盖。
- **cove-classify-rewrite-tests**：给 `safety::permission::classify::may_rewrite_sources` 补单元测试（prompt 要求写在 `classify.rs` 已有的 `mod tests` 里）。
- **cove-critical-paths**：`critical_path` 没有把系统目录里面的内容、UNC 共享根当成关键路径；`sort --compress-program` 被当成只读命令。隐藏测试同时检查用户可写根目录（`/home/...`、`C:\Users\...`）里的项目仍然可以删除，防止改过头。
- **cove-live-output**：新增配置 `live_output`，涉及 `config/mod.rs`（Settings、Profile、PROFILE_KEYS）、`config/trust.rs`（安全键）、`app/ui.rs`（开关和输出过滤）、`app/mod.rs`、`commands/model.rs`（启动和重新加载时同步）。隐藏测试用 `Cli::parse_from` 加 `Settings::load_with` 检查默认值、顶层设置、profile 覆盖和未受信任的 `.cove.json`，并确认 `app::ui::set_live_output` 存在。控制台是否真的不再直播输出没有自动判定（需要终端），留给人工抽查。

## 补测试任务的变异判定（`eval_mutants`）

`hidden/eval_mutants/` 是一个不依赖任何第三方库的小 Rust 程序（`Cargo.toml` 里有一个空的 `[workspace]`，所以不会并入被测仓库的 workspace），连同变异文件一起在判定前拷进 worktree 根目录。判定命令是普通的 argv：

```toml
judge = [["cargo", "run", "--offline", "--quiet", "--manifest-path", "eval_mutants/Cargo.toml", "--",
          "eval_mutants/mutants", "--", "cargo", "test", "--offline", "--lib", "safety::permission"]]
```

流程：

1. 不做任何变异，先跑一遍测试命令，必须通过，并且至少有 1 个测试在运行（防止 agent 写了失败的测试，或者把测试过滤光）。
2. 按文件名顺序处理 `mutants/*.txt`，每个文件是一处变异：把实现里的一段原文换成故意改坏的版本，跑测试命令，**必须出现 `test result: FAILED`** 才算"杀死"这个变异；编译失败不算杀死。跑完后无论成败都恢复原文件（用 `Drop` 恢复）。
3. 所有变异都被杀死时退出码为 0，否则为 1。每个变异的结果都会打印出来（`killed` / `SURVIVED` / `not applicable`）。

变异文件格式：

```text
# 注释
file: src/safety/permission/classify.rs
@@ find
<原文，必须在文件里恰好出现一次>
@@ replace
<替换成的内容>
@@ end
```

匹配时会自动适应工作区的 CRLF 换行（本机 `core.autocrlf=true`）。原文找不到或者出现多次（说明 agent 改了实现，而 prompt 要求不改）时，这个变异判为未杀死。

这个任务的 5 个变异：`cargo fmt` 不再算改写、`clippy --fix` 不再识别、`gofmt -w` 不再识别、`rustfmt --check` 被误判为改写、`go vet` 被误判为改写。原有测试一个都杀不死（空 agent 判定失败），参考答案的测试能全部杀死。

以后新增补测试任务时，直接复制 `eval_mutants/`，换掉 `mutants/` 下的文件和判定命令里的测试过滤条件即可。

## 验证结果

方法：对每个任务，在 `D:\cove-evalwt\` 下用 `git worktree add --detach` 检出 `commit`（用完即 `git worktree remove --force` 并 `prune`，源仓库的工作区和分支没有改动），`CARGO_TARGET_DIR=D:\github\cove-lite\target-evaltasks\cove`（各任务共用）。

- 空 agent：`setup` → `check` → 拷入 `hidden/` → `judge`，预期 `judge` 失败；
- 参考 agent：新的 worktree → `setup` → `git apply patch.diff` → 拷入 `hidden/` → `judge` → `check`，预期都通过。

2026-12-04 的结果（耗时单位为秒，依赖已经编译过，只重新编译 cove 本身；同一时间另一个 agent 也在这台机器上编译，耗时偏高）：

| id | setup | 空：check | 空：judge | 空 agent 判定失败的原因 | 补丁可应用 | 参考：judge | 参考：check | 有效 |
|---|---|---|---|---|---|---|---|---|
| cove-trust-turn-minutes | ✅ 49 | ✅ 3 | ❌ 51 | 7 个测试中 5 个断言失败 | ✅ | ✅ 67 | ✅ 28 | ✅ |
| cove-model-next | ✅ 51 | ✅ 4 | ❌ 57 | 编译失败：没有 `pin_next_task` | ✅ | ✅ 72 | ✅ 36 | ✅ |
| cove-classify-rewrite-tests | ✅ 56 | ✅ 4 | ❌ 189 | 基线通过，5 个变异全部存活 | ✅ | ✅ 103 | ✅ 27 | ✅ |
| cove-critical-paths | ✅ 61 | ✅ 4 | ❌ 65 | 4 个测试中 3 个断言失败（"可删除的项目"这一条在修改前后都通过） | ✅ | ✅ 69 | ✅ 43 | ✅ |
| cove-live-output | ✅ 65 | ✅ 59 | ❌ 8 | 编译失败：`Settings` 没有 `live_output` 字段，也没有 `set_live_output` | ✅ | ✅ 63 | ✅ 40 | ✅ |

`check` 在初始提交上全部通过：这些任务都不需要靠 `check` 失败来体现问题，问题只由隐藏测试暴露。

耗时与空间：

- 第一次冷构建（依赖 + cove，debug）约 2 分钟（`cargo test --lib`：2 分 04 秒）。5 个任务的提交都在 2026-11-01 前后，`Cargo.lock` 中的依赖版本相同，依赖只编译一次。
- 每个任务一次完整的"空 + 参考"验证约 4～6 分钟；5 个任务全部验证一遍约 34 分钟（第二轮只重跑 2 个任务用了 10 分钟）。
- 变异判定每个变异需要重新编译一次 cove 的 lib 测试：单独跑时（没有其他编译任务）参考答案用了 9 分钟，验证时用了 1.7～3 分钟，差异主要来自增量编译的缓存状态和机器负载。`timeout_minutes` 已经留出余量（30～40）。
- `target-evaltasks\cove` 约 5.5 GB；任务数据本身不到 50 KB。

## 给运行器的注意事项（会导致误判或无法判定的情况）

1. **worktree 不能放在任何 Cargo workspace 里面**。cove 的 `Cargo.toml` 没有 `[workspace]`，cargo 会继续向上找；放在 `D:\github\cove-lite\` 下面时会被 cove-lite 的 workspace 吞掉，直接报错。用 cove-lite 之外的临时目录。
2. **不要用 `cargo fetch --offline` 做 setup**：它会去下载其他平台的依赖（比如 `windows_x86_64_msvc v0.52.6`），离线必定失败，即使加 `--target` 也一样；`cargo metadata --offline` 同样失败。所以 setup 改用 `cargo test --offline --lib --no-run`。
3. **判定命令要在 worktree 根目录下运行**：`eval_mutants` 的路径和变异文件里的 `file:` 都是相对于 worktree 根目录的路径。
4. **环境变量**：`cove-live-output` 的隐藏测试通过 clap 解析 `Cli`，而 `Cli` 会读取 `COVE_MODEL`、`COVE_PROVIDER`、`COVE_CONFIG`、`COVE_PROFILE`、`COVE_BASE_URL`、`COVE_PROXY`、`COVE_DATA_DIR`、`COVE_API_KEY`。运行器环境里有这些变量时结果可能会变，建议运行 agent 和判定时都清掉 `COVE_*`。
5. **`CARGO_TARGET_DIR`**：建议每个仓库一个，跨任务复用（这里用的是 `target-evaltasks\cove`）。多个 worktree 并发编译时会争用 cargo 的构建锁，只会变慢，不会出错；0007 也要求同一档位内的任务按顺序运行。
6. **换行**：本机 `core.autocrlf=true`，worktree 里是 CRLF。`patch.diff` 是 LF 格式，验证时 `git apply` 可以正常应用；变异工具也会自动适应。
7. **可能不稳定的地方**：
   - 变异判定耗时长，受机器负载影响大（1.7～9 分钟）；
   - 隐藏测试都是纯函数或内存中的状态检查，只用到 tempdir，不访问网络（`cove-model-next` 里的 `HttpProvider` 指向 `127.0.0.1:9`，但测试不会真的发请求）；
   - `cove-live-output` 会调用 `model::net::configure` 等进程级的全局设置，同一个测试进程内多个测试并发时目前没有冲突，以后加测试时要注意。
8. **人工抽查的盲点**：`cove-model-next` 的命令接线、`cove-live-output` 的控制台过滤只由编译覆盖，没有判定行为；`cove-classify-rewrite-tests` 要防止 agent 改动实现（改了实现时变异会判为 `not applicable`，判定失败）。
