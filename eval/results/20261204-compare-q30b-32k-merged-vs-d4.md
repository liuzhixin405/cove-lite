# cl-eval 配对对比

- A：`eval\results\20261204-q30b-flat-s1-merged`（agent `command:["D:\\github\\cove-lite\\target-eval\\bin5\\cove-lite.exe","run","--workspace","{workdir}","--prompt-file","{prompt_file}","--data-dir","{data_dir}","--seed","{seed}","--window","{window}","--mode","eval","--non-interactive","--schema","flat"]`）
- B：`eval\results\20261204-q30b-flat-s1-d4`（agent `command:["D:\\github\\cove-lite\\target-eval\\bin6\\cove-lite.exe","run","--workspace","{workdir}","--prompt-file","{prompt_file}","--data-dir","{data_dir}","--seed","{seed}","--window","{window}","--mode","eval","--non-interactive","--schema","flat"]`）
- 配对方式：任务 × 种子，只取两边都不是“无法判定”的组合；差值 = B − A；区间为按任务重采样的 bootstrap 95% 区间（1000 次，固定种子）。

## 档位 A=32k / B=32k

成功率差 B − A：**+0.0 个百分点** [+0.0, +0.0]，配对任务数 5。

| 任务 | 配对数 | A 通过率 | B 通过率 | 差 |
|---|---|---|---|---|
| cove-classify-rewrite-tests | 1 | 0.0% | 0.0% | +0.0 |
| cove-critical-paths | 1 | 0.0% | 0.0% | +0.0 |
| cove-live-output | 1 | 0.0% | 0.0% | +0.0 |
| cove-model-next | 1 | 0.0% | 0.0% | +0.0 |
| cove-trust-turn-minutes | 1 | 0.0% | 0.0% | +0.0 |
