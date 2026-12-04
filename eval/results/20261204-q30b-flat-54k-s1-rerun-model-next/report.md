# cl-eval 评测报告

> **本次评测作废**：无法判定的运行占 100.0%，超过 10%（0007 第 4 节）。以下数据仅供排查基础设施问题。

## 运行配置

| 项 | 值 |
|---|---|
| agent | command:["D:\\github\\cove-lite\\target-eval\\bin5-copy\\cove-lite.exe","run","--workspace","{workdir}","--prompt-file","{prompt_file}","--data-dir","{data_dir}","--seed","{seed}","--window","{window}","--mode","eval","--non-interactive","--schema","flat"] |
| 运行器版本 | 0.1.0 |
| 档位 | 54k（55296 token） |
| 每任务重复次数 | 1 |
| 随机种子 | 1 |
| 任务数 | 1 |
| 任务目录 | D:\github\cove-lite\eval\tasks |
| 仓库配置 | D:\github\cove-lite\eval\repos.toml |
| agent 超时 | 按任务 timeout_minutes |
| 判定/检查命令超时 | 600 秒 |
| 额外环境变量 | CARGO_TARGET_DIR |
| 开始 / 结束（UTC） | 2026-12-04T09:46:14Z / 2026-12-04T09:47:45Z |
| 无法判定占比 | 100.0% |
| bootstrap | 按任务有放回重采样 1000 次，固定种子 0x5eedc0fe20261204 |

> 任务数 ≤ 8：小样本阶段只报告观察结果，不据此宣称显著性或选定参数默认值（0007 D3）。

## 汇总：结果

成功率 = 每个任务通过比例对任务取平均（不含无法判定的运行），括号内为 95% bootstrap 区间。耗时为通过运行的 agent 墙钟时间。

| 档位 | 任务 | 运行 | 通过 | 失败 | 无法判定 | 成功率 [95% CI] | 至少通过 1 次 | 全部通过 | 耗时中位数 (s) | 耗时 P90 (s) |
|---|---|---|---|---|---|---|---|---|---|---|
| 54k | 1 | 1 | 0 | 0 | 1 | — | — | — | — | — |

## 汇总：过程指标（来自 events.jsonl，缺失记为 —）

| 档位 | 有事件日志的运行 | 平均调用次数 | 平均输入 token | 平均输出 token | 单次最大输入 | 平均缓存命中率 | 格式错误 | edit 精确/忽略空白/失败 | stale_read | notes 附带率 | verify 附带率 |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 54k | 0 | — | — | — | — | — | — | —/—/— | — | — | — |

## 分组

组内任务数少于 5 时只报告计数。

### 档位 54k

| 类别 | 任务数 | 通过/有效运行 | 成功率 |
|---|---|---|---|
| feature | 1 | 0/0 | 样本少，仅计数 |

| 改动文件数 | 任务数 | 通过/有效运行 | 成功率 |
|---|---|---|---|
| 2-3 | 1 | 0/0 | 样本少，仅计数 |

| 划分 | 任务数 | 通过/有效运行 | 成功率 |
|---|---|---|---|
| dev | 1 | 0/0 | 样本少，仅计数 |

## 无法判定的运行

| 任务 | 档位 | 种子 | 原因 |
|---|---|---|---|
| cove-model-next | 54k | 1 | agent could not start: failed to start "D:\\github\\cove-lite\\target-eval\\bin5-copy\\cove-lite.exe" in C:\WINDOWS\TEMP\cl-eval\cove-model-next-50712-092403900-0\wt: 拒绝访问。 (os error 5) |

## 失败的运行

无。

每次运行的原始数据见 `results.json`，命令输出、diff 和事件日志见 `runs/<任务>/<档位>/<序号>-<种子>/`。
