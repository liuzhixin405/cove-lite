# cove-lite

面向小上下文本地模型（32k 起步，llama.cpp）的编码 agent。流程由程序控制，模型每一步只回答一个窄问题：

**澄清（可跳过）→ 定位 → 执行 ⇄ 步骤验证 → 整体验证 → 总结**

- 完成与否只由你配置的检查命令（build / test）判定，模型自己说完成不算数。
- 只有 `read`、`search`、`edit`（含按行编辑）、`write`（仅新建）和受限 `shell`。
- 每次改动前做检查点，可撤销、可恢复；不碰工作区以外的路径，从不 `git commit`。
- 只接 llama.cpp 的 OpenAI 兼容服务。

## 构建

```powershell
cargo build --release      # target\release\cove-lite.exe、cl-eval.exe
```

## 使用

先启动 llama.cpp 服务（默认 `http://127.0.0.1:8080`，`--base-url` 可改）。

```powershell
cove-lite run --workspace <仓库根> --prompt-file task.md `
  --check-test "cargo test --offline" --mode eval --non-interactive --execute-actions 30
cove-lite sessions --workspace <仓库根>      # 列出会话
cove-lite resume [ID] --note "补充信息"       # 停下后继续
cove-lite undo [ID]                           # 回退这次任务的改动
cove-lite drop ID                             # 删除会话
```

要点：

- **一定要配检查命令**（`--check-build` / `--check-test`，按 argv 执行，不经过 shell）。没配只能得到 `unverified`。
- `--mode ask|auto|eval`：`eval` 最严，只放行读和你配置的检查命令，无人值守时用。
- 状态在 `~/.cove-lite`（`--data-dir`、`COVE_LITE_DATA_DIR`），不写进工作区。
- 退出码：`0` passed，`2` unverified，`3` stopped，`1` 出错，`130` 被中断。
- 它不读 `AGENTS.md`；项目规则用 `--conventions` 或写进提示词。

完整选项见 `cove-lite --help`。

## 能做什么、不能做什么

评测过的范围很窄：Rust 仓库里小而明确的改动（bug 修复、2~5 个文件的小功能、补测试），模型 `qwen4-35b-a3b`、54k 窗口，5 个任务 5/5 通过，每个约 9~23 分钟。这套流程是照这 5 个任务逐轮加固出来的，不是盲测。

不做：问答和解释、从零创建项目、批量重命名、拆分大任务、联网、git 操作、装依赖、子代理和并行。详细清单、限额和证据见 [`skills/delegate-to-cove-lite/capabilities.md`](skills/delegate-to-cove-lite/capabilities.md)。

## 让 cove 自动判断是否委派

[`skills/`](skills/README.md) 里有给 cove 用的技能：动手改代码前判断任务复杂度，cove-lite 够得着的交给它，其余自己做。安装方法见该目录的 README。

## 仓库结构

| 目录 | 内容 |
|---|---|
| `crates/` | `cli`（命令行）、`stage`（阶段机）、`tools`、`state`（会话、检查点、撤销）、`safety`（权限、命令分级）、`model`（llama.cpp 客户端）、`budget`（上下文预算）、`infra`、`eval`（评测运行器 `cl-eval`） |
| `docs/design-final/` | 当前唯一的设计依据；`design`、`design2`~`design4` 是历史版本 |
| `eval/` | 评测任务（`tasks/`）、结果（`results/`）、模型探针（`probe/`） |
| `tools/probe/` | 探针脚本（Python） |
| `skills/` | 给 cove 用的技能 |
| `demo/` | cove-lite 自己生成的示例项目（`agent/`，.NET 8），不参与构建与发布，说明见 [`demo/README.md`](demo/README.md) |

## 开发约定

先写文档，再写代码：每一项设计和改动先在 `docs/design-final/` 写一份文档（模板和索引见该目录 README）。测试：`cargo test`。
