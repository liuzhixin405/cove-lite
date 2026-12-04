# cl-eval 评测报告

> **本次评测作废**：无法判定的运行占 20.0%，超过 10%（0007 第 4 节）。以下数据仅供排查基础设施问题。

## 运行配置

| 项 | 值 |
|---|---|
| agent | command:["D:\\github\\cove-lite\\target-eval\\bin5\\cove-lite.exe","run","--workspace","{workdir}","--prompt-file","{prompt_file}","--data-dir","{data_dir}","--seed","{seed}","--window","{window}","--mode","eval","--non-interactive","--schema","flat"] |
| 运行器版本 | 0.1.0 |
| 档位 | 54k（55296 token） |
| 每任务重复次数 | 1 |
| 随机种子 | 1 |
| 任务数 | 5 |
| 任务目录 | D:\github\cove-lite\eval\tasks |
| 仓库配置 | D:\github\cove-lite\eval\repos.toml |
| agent 超时 | 按任务 timeout_minutes |
| 判定/检查命令超时 | 600 秒 |
| 额外环境变量 | CARGO_TARGET_DIR |
| 开始 / 结束（UTC） | 2026-12-04T09:15:54Z / 2026-12-04T09:46:00Z |
| 无法判定占比 | 20.0% |
| bootstrap | 按任务有放回重采样 1000 次，固定种子 0x5eedc0fe20261204 |

> 任务数 ≤ 8：小样本阶段只报告观察结果，不据此宣称显著性或选定参数默认值（0007 D3）。

## 汇总：结果

成功率 = 每个任务通过比例对任务取平均（不含无法判定的运行），括号内为 95% bootstrap 区间。耗时为通过运行的 agent 墙钟时间。

| 档位 | 任务 | 运行 | 通过 | 失败 | 无法判定 | 成功率 [95% CI] | 至少通过 1 次 | 全部通过 | 耗时中位数 (s) | 耗时 P90 (s) |
|---|---|---|---|---|---|---|---|---|---|---|
| 54k | 5 | 5 | 0 | 4 | 1 | 0.0% [0.0%, 0.0%] | 0.0% | 0.0% | — | — |

## 汇总：过程指标（来自 events.jsonl，缺失记为 —）

| 档位 | 有事件日志的运行 | 平均调用次数 | 平均输入 token | 平均输出 token | 单次最大输入 | 平均缓存命中率 | 格式错误 | edit 精确/忽略空白/失败 | stale_read | notes 附带率 | verify 附带率 |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 54k | 4 | 9.8 | 72531.5 | 286.2 | 11733 | 78.3% | 1 | 0/0/0 | 0 | 2.6% | 0.0% |

停止次数（按停止条件）：

- 54k：no_progress: 4

## 分组

组内任务数少于 5 时只报告计数。

### 档位 54k

| 类别 | 任务数 | 通过/有效运行 | 成功率 |
|---|---|---|---|
| bugfix | 2 | 0/2 | 样本少，仅计数 |
| feature | 2 | 0/1 | 样本少，仅计数 |
| test | 1 | 0/1 | 样本少，仅计数 |

| 改动文件数 | 任务数 | 通过/有效运行 | 成功率 |
|---|---|---|---|
| 1 | 2 | 0/2 | 样本少，仅计数 |
| 2-3 | 2 | 0/1 | 样本少，仅计数 |
| 4-5 | 1 | 0/1 | 样本少，仅计数 |

| 划分 | 任务数 | 通过/有效运行 | 成功率 |
|---|---|---|---|
| dev | 3 | 0/2 | 样本少，仅计数 |
| holdout | 2 | 0/2 | 样本少，仅计数 |

## 无法判定的运行

| 任务 | 档位 | 种子 | 原因 |
|---|---|---|---|
| cove-model-next | 54k | 1 | agent could not start: failed to start "D:\\github\\cove-lite\\target-eval\\bin5\\cove-lite.exe" in C:\WINDOWS\TEMP\cl-eval\cove-model-next-29008-310966900-6\wt: 拒绝访问。 (os error 5) |

## 失败的运行

| 任务 | 档位 | 种子 | agent 退出码 | 超时 | 失败的命令 | agent outcome | 最后阶段 | 最后停止原因 |
|---|---|---|---|---|---|---|---|---|
| cove-classify-rewrite-tests | 54k | 1 | 3 | 否 | judge: `cargo run --offline --quiet --manifest-path eval_mutants/Cargo.toml -- eval_mutants/mutants -- cargo test --offline --lib safety::permission` | stopped | stopped | no_progress |
| cove-critical-paths | 54k | 1 | 3 | 否 | judge: `cargo test --offline --test hidden_critical_paths` | stopped | stopped | no_progress |
| cove-live-output | 54k | 1 | 3 | 否 | judge: `cargo test --offline --test hidden_live_output` | stopped | stopped | no_progress |
| cove-trust-turn-minutes | 54k | 1 | 3 | 否 | judge: `cargo test --offline --test hidden_trust_turn_minutes` | stopped | stopped | no_progress |

每次运行的原始数据见 `results.json`，命令输出、diff 和事件日志见 `runs/<任务>/<档位>/<序号>-<种子>/`。
