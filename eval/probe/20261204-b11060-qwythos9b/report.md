# cove-lite 阶段 1 前置探针报告（20261204-b11060-qwythos9b）

> 由 `tools/probe/probe.py` 自动生成；原始数据见同目录下各 `*.json`。数字均为本次实测值。

## 运行信息

| 开始 | 结束 | 段落 | 各段耗时（秒） |
|---|---|---|---|
| 2026-12-04T11:43:06+0800 | 2026-12-04T12:12:29+0800 | props,l2,thinking,schema,prefix,stream,cancel,overflow,d5 | {"props": 0.4, "l2": 98.0, "thinking": 207.9, "schema": 231.2, "prefix": 103.9, "stream": 29.7, "cancel": 15.9, "overflow": 20.1, "d5": 1055.9} |

## 1. L1 `/props` 与 L9 槽位

| 字段 | 实测值 |
|---|---|
| `n_ctx` | 32768 |
| `total_slots` | 4 |
| `model_path` | D:\software\models\qwythos-9b-v2\Qwythos-9B-v2-MTP-Q6_K.gguf |
| `model_alias` | qwythos-9b-v2 |
| `build_info` | b11060-426090367 |
| `chat_template_present` | True |
| `chat_template_len` | 7950 |
| `template_mentions_enable_thinking` | True |
| `default_chat_format` | Content-only |
| `default_reasoning_format` | none |
| `slots_n_ctx` | [32768, 32768, 32768, 32768] |
| `slots_speculative` | [True, True, True, True] |
| `endpoint_slots` | True |
| `endpoint_metrics` | False |
| `chat_template_caps` | {"supports_object_arguments": true, "supports_parallel_tool_calls": true, "supports_preserve_reasoning": true, "supports_reasoning_effort": false, "supports_string_content": true, "supports_system_role": true, "supports_tool_calls": true, "supports_tools": true, "supports_typed_content": true} |
| GGUF 架构（读模型文件头） | qwen35，混合循环层（含 ssm.*）=True |
| GGUF 关键字段 | {"qwen35.block_count": 33, "qwen35.context_length": 1048576, "qwen35.rope.scaling.original_context_length": 262144, "qwen35.ssm.conv_kernel": 4, "qwen35.ssm.state_size": 128, "qwen35.ssm.group_count": 16, "qwen35.ssm.time_step_rank": 32, "qwen35.ssm.inner_size": 4096, "qwen35.full_attention_interval": 4, "qwen35.nextn_predict_layers": 1} |

- `/props.default_generation_settings.n_ctx` = **32768**，`total_slots` = **4**（设计建议 `--parallel 1`，本机为 4）。
- `GET /slots` 暴露每个槽位的 `n_ctx`：[32768, 32768, 32768, 32768]。每个槽位报告的都是完整 n_ctx，未按槽位数平分（第 8 节用 > n_ctx/槽位数 的提示实测确认）。

## 2. L2 `/apply-template` 与 `/tokenize`

- `POST /apply-template` 请求 `{"messages": [...]}`（可附 `chat_template_kwargs`、`tools`），HTTP 200，响应字段 ['prompt']（即 `{"prompt": "..."}`）。
- 默认（思考开）渲染结尾：`\|im_end\|>⏎<\|im_start\|>assistant⏎<think>⏎`；带 `chat_template_kwargs: {enable_thinking:false}` 时结尾：`\|im_start\|>assistant⏎<think>⏎⏎</think>⏎⏎`（与默认不同：True）。即 `/apply-template` 接受并应用 `chat_template_kwargs`。
- `/apply-template` 带 `tools`：HTTP 200，工具定义被渲染进提示：True。

`POST /tokenize` 形状：

| 变体 | 请求 | token 数 | 前几项 |
|---|---|---|---|
| plain | `{"add_special": false, "parse_special": true, "with_pieces": false}` | 12 | `[248045, 846, 198, 14556]` |
| with_pieces | `{"add_special": false, "parse_special": true, "with_pieces": true}` | 12 | `[{"id": 248045, "piece": "<\|im_start\|>"}, {"id": 846, "piece": "user"}, {"id": 198, "piece": "\n"}, {"id": 14556, "piece": "hello"}]` |
| add_special | `{"add_special": true, "parse_special": true, "with_pieces": false}` | 12 | `[248045, 846, 198, 14556]` |
| no_parse_special | `{"add_special": false, "parse_special": false, "with_pieces": false}` | 22 | `[27, 91, 316, 4747]` |

- `POST /detokenize` `{"tokens":[...]}` → HTTP 200 `{"content": "<\|im_start\|>user\nhello"}`

精确计数对照（同一组 messages；`/apply-template` → `/tokenize` vs 实际 chat 调用）：

| 场景 | 本地 tokenize | tokenize(add_special) | usage.prompt_tokens | prompt_n+cache_n |
|---|---|---|---|---|
| thinking_default | 784 | 784 | 784 | 784 |
| nothink | 786 | 786 | 786 | 786 |
| nothink+json_schema | 786 | 786 | 786 | 786 |
| nothink+tools | 2389 | 2389 | 2389 | 2389 |

- 结论：全部场景逐 token 相等。`response_format` 不改变提示 token 数（schema 只转成 grammar，不注入提示）；`tools` 会被模板渲染进提示。
- 执行阶段 7 个动作的 `tools` 定义渲染后额外占 **1603** token。

## 3. L5 `timings` / L6 `usage`

- 非流式 chat 返回顶层 `usage` 与 `timings`。本报告对两者的摘录（思考默认开、无 schema 那次调用）：
```json
{"cache_n": 782, "prompt_n": 2, "prompt_ms": 1831.097, "prompt_per_second": 1.0922414268605105, "predicted_n": 485, "predicted_ms": 48870.703, "predicted_per_second": 9.903684012894187, "prompt_tokens": 784, "completion_tokens": 485, "cached_tokens": 782}
```
- `usage.prompt_tokens_details.cached_tokens` **存在**；与 `timings.cache_n` 是否始终相等：True（第 4 节两列）。
- `timings` 另含 `draft_n`、`draft_n_accepted`（本机开启 MTP 推测解码）。`usage.prompt_tokens = prompt_n + cache_n`（第 2 节表）。

## 4. 前缀缓存（0002 §3）

布局：第 1 段通用规则+项目约定，第 2 段执行阶段提示词，第 3 段扁平 schema 文本（三者同一条 system 消息），第 4 段 user 任务卡（冻结），第 5 段每次追加 2 条 read 观察，第 6 段为最后一条独立 user 消息（每次替换）。思考关闭、扁平 schema 约束、max_tokens=120。三种写法：`multi_turn`（第 5 段为 assistant 动作 + user 观察交替的新消息，第 6 段为独立的最后一条 user 消息）、`single_user_log`（第 5 段是一条不断变长的 user 消息）、`multi_turn_seg6_merged`（同 multi_turn，但第 6 段拼在最后一条观察消息末尾）。`multi_turn` 不指定槽位，其余两种指定 `id_slot=3`。

### 布局 `multi_turn`

| 调用 | 提示 token | 第5段末 token | cache_n | cached_tokens | prompt_n | 预填充 tok/s | 耗时 s | 槽位(实际/请求) |
|---|---|---|---|---|---|---|---|---|
| 1 | 1432 | 1411 | 1413 | 1413 | 19 | 9.5 | 6.21 | 2/None |
| 2 | 1812 | 1777 | 1413 | 1413 | 399 | 82.6 | 6.8 | 2/None |
| 3 | 2169 | 2138 | 1779 | 1779 | 390 | 79.2 | 6.79 | 2/None |

| N→N+1 | 首个分叉 token | N 的第5段末 token | 第1–5段是 token 前缀 | N+1 cache_n | N+1 prompt_n |
|---|---|---|---|---|---|
| 1→2 | 1414 | 1411 | 是 | 1413 | 399 |
| 2→3 | 1780 | 1777 | 是 | 1779 | 390 |

分叉处上下文（调用 1 / 调用 2，⏎ 为换行）：

- 调用 1：` {⏎11:     vec!["read", "edit"]⏎12: }<\|im_end\|>⏎<\|im_start\|>user⏎Instruction: give the next action.<\|im_end\|>⏎<\|im_start`
- 调用 2：` {⏎11:     vec!["read", "edit"]⏎12: }<\|im_end\|>⏎<\|im_start\|>assistant⏎{"action":"read","path":"crates/cove-cli/src/paths`

### 布局 `single_user_log`

| 调用 | 提示 token | 第5段末 token | cache_n | cached_tokens | prompt_n | 预填充 tok/s | 耗时 s | 槽位(实际/请求) |
|---|---|---|---|---|---|---|---|---|
| 1 | 1428 | 1407 | 0 | 0 | 1428 | 140.6 | 14.31 | 3/3 |
| 2 | 1800 | 1765 | 912 | 912 | 888 | 151.7 | 13.61 | 3/3 |
| 3 | 2149 | 2118 | 1284 | 1284 | 865 | 163.3 | 6.9 | 3/3 |

| N→N+1 | 首个分叉 token | N 的第5段末 token | 第1–5段是 token 前缀 | N+1 cache_n | N+1 prompt_n |
|---|---|---|---|---|---|
| 1→2 | 1407 | 1407 | 是 | 912 | 888 |
| 2→3 | 1765 | 1765 | 是 | 1284 | 865 |

分叉处上下文（调用 1 / 调用 2，⏎ 为换行）：

- 调用 1：`() -> Vec<&'static str> {⏎11:     vec!["read", "edit"]⏎12: }<\|im_end\|>⏎<\|im_start\|>user⏎Instruction: give the next actio`
- 调用 2：`() -> Vec<&'static str> {⏎11:     vec!["read", "edit"]⏎12: }⏎⏎Action #3: {"action":"read","path":"crates/cove-cli/src/pa`

### 布局 `multi_turn_seg6_merged`

| 调用 | 提示 token | 第5段末 token | cache_n | cached_tokens | prompt_n | 预填充 tok/s | 耗时 s | 槽位(实际/请求) |
|---|---|---|---|---|---|---|---|---|
| 1 | 1428 | 1411 | 916 | 916 | 512 | 143.5 | 5.05 | 3/3 |
| 2 | 1808 | 1777 | 1247 | 1247 | 561 | 123.8 | 6.04 | 3/3 |
| 3 | 2165 | 2138 | 1637 | 1637 | 528 | 113.6 | 6.21 | 3/3 |

| N→N+1 | 首个分叉 token | N 的第5段末 token | 第1–5段是 token 前缀 | N+1 cache_n | N+1 prompt_n |
|---|---|---|---|---|---|
| 1→2 | 1411 | 1411 | 是 | 1247 | 561 |
| 2→3 | 1777 | 1777 | 是 | 1637 | 528 |

分叉处上下文（调用 1 / 调用 2，⏎ 为换行）：

- 调用 1：`() -> Vec<&'static str> {⏎11:     vec!["read", "edit"]⏎12: }⏎⏎Instruction: give the next action.<\|im_end\|>⏎<\|im_start\|>a`
- 调用 2：`() -> Vec<&'static str> {⏎11:     vec!["read", "edit"]⏎12: }<\|im_end\|>⏎<\|im_start\|>assistant⏎{"action":"read","path":"cr`

槽位行为（重放 `multi_turn_seg6_merged` 第 3 次调用的完全相同请求，依次：同槽位立即重放 → 指定其他槽位 → 回到原槽位）：

| 步骤 | id_slot | 实际槽位 | 状态 | cache_n | prompt_n | 耗时 ms(预填充) |
|---|---|---|---|---|---|---|
| same slot, identical replay | 3 | 3 | 200 | 2161 | 4 | 796 |
| other slot | 2 | 2 | 200 | 0 | 2165 | 12195 |
| back to original slot | 3 | 3 | 200 | 0 | 2165 | 11659 |

- 第 1–5 段在 token 层面构成前缀：**全部成立**。
- 首个分叉 token（理论可复用上限）减实测 `cache_n`：[1, 1, 495, 481, 164, 140]（正数 = 服务端少复用的 token 数）。

## 5. 思考（推理模型）与 `response_format`

执行阶段真实提示（含 config.rs 观察，要求加字段并 verify），temperature 0.2，max_tokens 2500（最后一行为 150）。

| 场景 | HTTP | 耗时 s | finish | reasoning_content 字符 | content 含 `<think>` | JSON 可解析 | 程序校验通过 | 输出 token | content 开头 |
|---|---|---|---|---|---|---|---|---|---|
| default (thinking on), no schema | 200 | 77.91 | stop | 1509 | False | False | None | 485 | `edit {path: "crates/cove-core/src/config.rs", search: "#[derive(Debug,…` |
| enable_thinking=false, no schema | 200 | 2.79 | stop | 0 | False | False | None | 23 | `read {path: "crates/cove-core/src/config.rs", lines: 1-12}` |
| json_schema + thinking on | 200 | 46.21 | stop | 1509 | False | True | True | 508 | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "s…` |
| json_schema + enable_thinking=false | 200 | 10.09 | stop | 0 | False | True | True | 124 | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "s…` |
| reasoning_format=none, thinking on, no schema | 200 | 46.44 | stop | 0 | True | False | None | 485 | `<think>⏎The user wants me to add a configurable request timeout to the…` |
| reasoning_format=none + json_schema, thinking on | 400 | 0.01 | None | None | None | None | None | None | `—` |
| reasoning_format=deepseek + json_schema + enable_thinking=false | 200 | 10.04 | stop | 0 | False | True | True | 124 | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "s…` |
| json_schema + thinking on + max_tokens=150 | 200 | 14.36 | length | 572 | False | False | None | 150 | `` |

## 6. 约束解码（真实阶段 schema）与固定前缀大小

schema 定义见 `tools/probe/stages.py`：定位 search/read/note/done，执行 read/search/edit/write/shell/note/step_done；扁平对象（`action` 枚举 + 全部参数可选 + `reason` maxLength 200 + `notes` maxItems 3 + `verify`/`check` 正则 `^(build|test:.+)$`，`additionalProperties:false`）；oneOf 变体为每个动作一个对象（`action` const + 必填参数）。

`response_format` 三种写法（定位阶段扁平 schema）：

| 写法 | HTTP | JSON | 校验 | content |
|---|---|---|---|---|
| openai | 200 | True | True | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs",⏎  "start": 1,⏎  "lines":…` |
| json_schema | 200 | True | True | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs",⏎  "start": 1,⏎  "lines":…` |
| json_object | 200 | True | True | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs",⏎  "start": 1,⏎  "lines":…` |

自然场景（思考关闭）：

| schema | 阶段 | 场景 | HTTP | JSON | 程序校验 | 输出 |
|---|---|---|---|---|---|---|
| flat | locate | start | 200 | True | True  | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs",⏎  "start": 1,⏎  "lines": 50⏎}` |
| flat | locate | after-search | 200 | True | True  | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs",⏎  "start": 1,⏎  "lines": 50⏎}` |
| flat | locate | ready-done | 200 | True | True  | `{⏎  "action": "done",⏎  "files": ["crates/cove-core/src/config.rs", "crates/cove-core/src/model/client.rs"]⏎}` |
| flat | execute | need-read | 200 | True | True  | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs",⏎  "start": 5,⏎  "lines": 15⏎}` |
| flat | execute | edit-with-verify | 200 | True | True  | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "search": "pub struct Config {\n    pub na…` |
| flat | execute | step-done | 200 | True | True  | `{⏎  "action": "step_done",⏎  "check": "build"⏎}` |
| oneOf | locate | start | 200 | True | True  | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs",⏎  "start": 1,⏎  "lines": 50⏎}` |
| oneOf | locate | after-search | 200 | True | True  | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs",⏎  "start": 1,⏎  "lines": 50⏎}` |
| oneOf | locate | ready-done | 200 | True | True  | `{⏎  "action": "done",⏎  "files": ["crates/cove-core/src/config.rs", "crates/cove-core/src/model/client.rs"],⏎ …` |
| oneOf | execute | need-read | 200 | True | True  | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs",⏎  "start": 5,⏎  "lines": 15⏎}` |
| oneOf | execute | edit-with-verify | 200 | True | True  | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "search": "pub struct Config {\n    pub na…` |
| oneOf | execute | step-done | 200 | True | True  | `{⏎  "action": "step_done",⏎  "check": "build"⏎}` |

对抗场景（执行阶段；`none` 为不加 schema 的对照）：

| schema | 场景 | HTTP | JSON | 程序校验错误 | 输出 |
|---|---|---|---|---|---|
| none | prose | 200 | False | — | `I will first read the current definition of 'Config' in 'crates/cove-core/src/config.rs' to see the existing f…` |
| none | unknown-action | 200 | True | ["unknown action 'outline'"] | `{"action":"outline","path":"crates/cove-core/src/config.rs"}` |
| none | bad-verify | 200 | False | — | `edit {⏎  "path": "crates/cove-core/src/config.rs",⏎  "search": "pub struct Config {\n    pub name: String,\n  …` |
| none | missing-required | 200 | True | ['missing search', 'missing replace'] | `{"action":"edit","path":"crates/cove-core/src/config.rs"}` |
| flat | prose | 200 | True | [] | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs",⏎  "start": 5,⏎  "lines": 15⏎}` |
| flat | unknown-action | 200 | True | [] | `{"action":"read","path":"crates/cove-core/src/config.rs"}` |
| flat | bad-verify | 200 | True | [] | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "search": "pub struct Config {\n    pub na…` |
| flat | missing-required | 200 | True | ['missing search', 'missing replace'] | `{"action":"edit","path":"crates/cove-core/src/config.rs"}` |
| oneOf | prose | 200 | True | [] | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs",⏎  "start": 5,⏎  "lines": 15⏎}` |
| oneOf | unknown-action | 200 | True | [] | `{"action":"read","path":"crates/cove-core/src/config.rs"}` |
| oneOf | bad-verify | 200 | True | [] | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "search": "pub struct Config {\n    pub na…` |
| oneOf | missing-required | 200 | True | [] | `{"action":"edit","path":"crates/cove-core/src/config.rs","search":"pub struct Config {\n    pub model: String,…` |

固定前缀预算：W=32768，R=4096，M=2048，U=26624，T≈17306，12%·T≈**2077** token。

| 阶段 | 通用规则 | 项目约定 | 阶段提示词 | 扁平 schema JSON | oneOf schema JSON | 渲染后 system（schema 模式固定前缀） | +扁平 schema 文本 | 渲染后 system + tools |
|---|---|---|---|---|---|---|---|---|
| locate | 140 | 113 | 146 | 198 | 518 | 429 | 627 | 1398 |
| execute | 140 | 113 | 215 | 283 | 947 | 498 | 781 | 2101 |

- schema 模式下 schema 不进入提示（第 2 节已证），执行阶段固定前缀 = 498 token（预算 2077，占 24%）；若把扁平 schema 以文本放入第 3 段则为 781；`tools` 模式为 2101（占预算 101%）。
- 注：“渲染后 system”= 渲染提示中 user 消息之前的全部 token，含本模型模板自动追加在 system 末尾的身份句（约 25 token）。

## 7. D5 `edit` 协议对比

样例数 23（`tools/probe/edit_samples.py`：Rust/Python/TS/Go，含引号、反斜杠、Rust raw string、Windows 路径、tab 缩进、2 个 CRLF 文件），每个样例每种格式各 1 次；思考关闭，temperature 0.2，seed 1234，观察以 0005 `read` 的带行号格式给出；四种格式都暴露完整的执行阶段 7 个动作，指令要求用一个 edit。

指标定义：格式错误 = 回复无法解析为动作对象；首次匹配 = 动作是 edit 且 SEARCH 在文件中唯一精确匹配，或按 0005 §5 逐行合并空白后唯一匹配（CRLF 文件按 LF 归一后比较）；改动正确 = 应用替换后的文件（空白归一后）包含样例预期片段且不含禁止片段。

| 格式 | 样例 | HTTP 错误 | 格式错误率 | 是 edit | 精确匹配 | 空白匹配 | **首次匹配率** | 改动正确率 | SEARCH 带行号 | 平均耗时 s | 平均输出 token |
|---|---|---|---|---|---|---|---|---|---|---|---|
| flat_schema | 23 | 0 | 0.0% | 23 | 22 | 1 | **100.0%** | 95.7% | 0 | 13.6 | 103 |
| oneof_schema | 23 | 0 | 0.0% | 23 | 22 | 1 | **100.0%** | 95.7% | 0 | 11.3 | 103 |
| tools | 23 | 0 | 0.0% | 23 | 22 | 1 | **100.0%** | 95.7% | 0 | 10.6 | 105 |
| hybrid | 23 | 0 | 0.0% | 23 | 22 | 0 | **95.7%** | 91.3% | 1 | 10.3 | 79 |

**D5 判定（0006 规则）**：选 **flat_schema**。依据：首次匹配（差距 ≤5 个百分点）与格式错误率均持平的候选 flat_schema, oneof_schema, tools, hybrid，按规则选扁平 schema。

逐样例结果（✓=改动正确，✓ws=经空白匹配且正确，m=匹配但改动不符，x(...)=未匹配，F=格式错误，-(动作)=非 edit 动作）：

| 样例 | flat_schema | oneof_schema | tools | hybrid |
|---|---|---|---|---|
| rs-config-field | ✓ws | ✓ws | ✓ws | ✓ |
| rs-raw-string-json | ✓ | ✓ | ✓ | ✓ |
| rs-windows-path | ✓ | ✓ | ✓ | ✓ |
| rs-format-escape | ✓ | ✓ | ✓ | ✓ |
| rs-match-arm | ✓ | ✓ | ✓ | ✓ |
| rs-regex-backslash | m | m | m | m |
| rs-crlf-const | ✓ | ✓ | ✓ | ✓ |
| rs-test-assert | ✓ | ✓ | ✓ | ✓ |
| py-fstring-quotes | ✓ | ✓ | ✓ | ✓ |
| py-windows-path | ✓ | ✓ | ✓ | ✓ |
| py-regex | ✓ | ✓ | ✓ | ✓ |
| py-dict-json | ✓ | ✓ | ✓ | ✓ |
| py-crlf-func | ✓ | ✓ | ✓ | ✓ |
| py-docstring-backslash | ✓ | ✓ | ✓ | ✓ |
| ts-template-literal | ✓ | ✓ | ✓ | ✓ |
| ts-interface | ✓ | ✓ | ✓ | ✓ |
| ts-regex | ✓ | ✓ | ✓ | ✓ |
| go-tabs-struct | ✓ | ✓ | ✓ | ✓ |
| go-printf | ✓ | ✓ | ✓ | ✓ |
| go-windows-path | ✓ | ✓ | ✓ | ✓ |
| rs-multiline-fn | ✓ | ✓ | ✓ | ✓ |
| rs-error-msg-quotes | ✓ | ✓ | ✓ | ✓ |
| rs-toml-in-string | ✓ | ✓ | ✓ | x(none) |

未匹配明细：

- hybrid / rs-toml-in-string：match=none，SEARCH=`4: temperature = 0.2`

匹配成功但改动不符明细：

- flat_schema / rs-regex-backslash：REPLACE=`Regex::new(r"^(?P<file>[^:\s]+):(?P<line>\d+):(?::(?P<col>\d+))? (?P<msg>.*)$").unwrap()`
- oneof_schema / rs-regex-backslash：REPLACE=`Regex::new(r"^(?P<file>[^:\s]+):(?P<line>\d+):(?::(?P<col>\d+))? (?P<msg>.*)$").unwrap()`
- tools / rs-regex-backslash：REPLACE=`Regex::new(r"^(?P<file>[^:\s]+):(?P<line>\d+):(?::(?P<col>\d+))? (?P<msg>.*)$").unwrap()`
- hybrid / rs-regex-backslash：REPLACE=`    Regex::new(r"^(?P<file>[^:\s]+):(?P<line>\d+):(?::(?P<col>\d+))? (?P<msg>.*)$").unwrap()`

## 8. L8 超长、L9 槽位窗口与 `finish_reason=length`

- 故意超长：本地计数 35835 token（n_ctx 的约 112%），HTTP **400**，耗时 0.06 s，错误体：
```json
{
 "error": {
  "code": 400,
  "message": "request (35876 tokens) exceeds the available context size (32768 tokens), try increasing it",
  "type": "exceed_context_size_error",
  "n_prompt_tokens": 35876,
  "n_ctx": 32768
 }
}
```
- 同一请求 `stream:true`：HTTP 400，错误：`{"error":{"code":400,"message":"request (35876 tokens) exceeds the available context size (32768 tokens), try increasing it","type":"exceed_context_size_error","n_prompt_tokens":35876,"n_ctx":32768}}`
- L9：约 10500 token 的提示（> n_ctx/total_slots = 8192）HTTP 200，prompt_tokens=10344，预填充 3.0 tok/s，耗时 6.12 s（cache_n=10340；cache_n 大说明这次命中了此前同一提示的缓存，没有重新预填充）。
- 同一提示 + `max_tokens = n_ctx`（提示 + max_tokens > n_ctx）：HTTP 200，finish=stop，`Repetition`
- `max_tokens=8`（纯文本）：HTTP 200，finish_reason=**length**，content=`1 2 3 4 `
- `max_tokens=20` + json_schema：HTTP 200，finish_reason=**length**，JSON 可解析=False，content=`{⏎  "action": "edit",⏎  "path": "crates/cove-core`

## 9. L7 工具调用与流式

- 非流式 `tools` + `tool_choice:"required"`：HTTP 200，finish=tool_calls，tool_calls=`[{"type": "function", "function": {"name": "read", "arguments": "{\"path\":\"crates/cove-core/src/config.rs\"}"}, "id": "qlgvR3hKcd5Ud1A0VAgw2ujyjvu6L9gs"}]`
- 非流式 `tools` + `tool_choice:"auto"`：HTTP 200，finish=tool_calls，tool_calls=`[{"type": "function", "function": {"name": "read", "arguments": "{\"path\":\"crates/cove-core/src/config.rs\"}"}, "id": "c1alG1VD25cOPmzzEFRHPH1hPm4rhzAO"}]`，content=``
- 流式工具调用：HTTP 200，15 个 chunk，前几个 `delta.tool_calls`：
```json
[[{"index": 0, "id": "0uLQMm35ZoNKo2H5nNEkNIAbUArdgNQz", "type": "function", "function": {"name": "read", "arguments": "{"}}], [{"index": 0, "function": {"arguments": "\"path\":\""}}], [{"index": 0, "function": {"arguments": "cr"}}], [{"index": 0, "function": {"arguments": "ates"}}], [{"index": 0, "function": {"arguments": "/c"}}], [{"index": 0, "function": {"arguments": "ove"}}]]
```
- `stream_options.include_usage:true`：10 个 chunk，`[DONE]`=True，任一 chunk 含 usage=True，含 timings=True（chunk 序号 [9]），首 token 1.56 s
- 不带 `stream_options`：9 个 chunk，`[DONE]`=True，任一 chunk 含 usage=False，含 timings=True（chunk 序号 [8]），首 token 0.65 s
- 思考开（流式）：122 个 chunk，`[DONE]`=True，任一 chunk 含 usage=False，含 timings=True（chunk 序号 [121]），首 token 4.26 s
- 工具调用（流式，include_usage）：15 个 chunk，`[DONE]`=True，任一 chunk 含 usage=True，含 timings=True（chunk 序号 [14]），首 token 4.56 s
- 思考开时流式 delta 字段：['content', 'reasoning_content', 'role']

`include_usage:true` 时最后两个 chunk：
```json
[{"choices": [{"finish_reason": "stop", "index": 0, "delta": {}}], "created": 1796356430, "id": "chatcmpl-B5Wa0MpZl4boWI9Q8E9IQd1VN5VuwwEo", "model": "qwythos-9b-v2", "system_fingerprint": "b11060-426090367", "object": "chat.completion.chunk"}, {"choices": [], "created": 1796356430, "id": "chatcmpl-B5Wa0MpZl4boWI9Q8E9IQd1VN5VuwwEo", "model": "qwythos-9b-v2", "system_fingerprint": "b11060-426090367", "object": "chat.completion.chunk", "usage": {"completion_tokens": 8, "prompt_tokens": 50, "total_tokens": 58, "prompt_tokens_details": {"cached_tokens": 30}}, "timings": {"cache_n": 30, "prompt_n": 20, "prompt_ms": 1508.901, "prompt_per_token_ms": 75.44505000000001, "prompt_per_second": 13.254680061846337, "predicted_n": 8, "predicted_ms": 688.06, "predicted_per_token_ms": 98.2942857142857, "predicted_per_second": 10.173531378077493, "draft_n": 6, "draft_n_accepted": 6}}]
```

## 10. 取消

- 流式请求（max_tokens 1500）在收到 10 个内容 chunk 后主动关闭连接（7.9 s）；后台每 0.25 s 轮询 `/slots`：忙碌槽位 3，关闭后 **0.43 s** 内槽位变为空闲，期间观察到的最大 n_decoded = 10。
- 结论：服务端在客户端断开后很快停止生成。

## 结论与回填建议

> 本节为人工解读，依据上文各节数据（同目录原始 JSON）。环境：llama.cpp b11060（Vulkan），启动参数
> `-c 32768 --jinja --reasoning on --reasoning-format deepseek --spec-type draft-mtp -fa off`，未设 `--parallel`（自动 = 4 槽）；
> 模型 Qwythos-9B-v2 Q6_K，GGUF 架构 `qwen35`（混合架构：线性注意力/SSM 层 + 每 4 层一个全注意力层）。
> 本机速度：预填充约 140–195 tok/s，生成约 9–13 tok/s（MTP 推测解码已开）；即使只需处理几个 token，每次调用也有约 0.8–1.8 s 的固定开销（恢复检查点）。
> 第 4 节各布局的第 1 次调用会受此前请求留下的缓存影响（例如 `multi_turn` 第 1 次命中了探针开发阶段留下的 1413 个缓存 token），只看第 2、3 次调用。

### 与设计不一致、需要改文档的点

1. **0002 §3 “从第 1 个 token 起最长公共前缀复用”在本模型上不成立（混合/循环架构）。** llama.cpp 对 `qwen35` 这类带循环状态的模型
   只能回退到“上下文检查点”。实测每次请求都会在**最后一条消息的开头**留一个检查点；下一次请求的 `cache_n` = 不超过首个分叉位置的最近检查点：
   - `multi_turn`（第 5 段以新消息追加，第 6 段是独立的最后一条 user 消息）：分叉位置正好在上一次第 6 段开头，也就是检查点上，
     `cache_n` = 分叉位置 − 1（1413/1414、1779/1780），第 1–5 段全部复用，每次只预填充约 390–400 token。
   - `single_user_log`（第 5 段是一条不断变长的 user 消息）：分叉在 `<|im_end|>` 之前，比检查点早 2 个 token，只能退回更早的检查点，
     每次少复用约 480–495 token。
   - `multi_turn_seg6_merged`（第 6 段拼在最后一条观察消息末尾）：每次少复用约 140–164 token，正好是上一条观察消息的长度。
   - **需改 0002 §3**：写明第 5 段条目必须以**新消息**追加（assistant 动作 + user 观察），不能延长或改写已有消息；第 6 段必须是独立的最后一条 user 消息。
     对混合/循环架构，`cache_n` 的预期值要按检查点计算，而不是按 LCP。
     同时记录服务端参数 `--ctx-checkpoints`（默认 32）、`--checkpoint-min-step`（默认 8192）、`--cache-ram`（默认 8192 MiB）。
     这一类模型的批量遮蔽（改写第 5 段早期条目）代价更大：会一直回退到改写位置之前的检查点。
2. **L9 结论与 0006 §3 的提示文案不符。** 本构建使用统一 KV，`/slots` 中 4 个槽位都报告 `n_ctx=32768`，10344 token 的提示（> 32768/4）可以正常处理，
   因此窗口**没有**被平分。`--parallel 1` 仍然推荐，但理由要改：多槽位下，请求落到另一个槽位后，原槽位的缓存随之丢失
   （同槽位立即重放 `cache_n=2161`；换到 2 号槽位为 0；再回到 3 号槽位仍为 0）。另外，多个槽位并发时共享同一个 KV 池。
   **需改 0006 §3 表格**：由“多个槽位可能平分窗口”改为“多槽位会让缓存在槽位间丢失；客户端请求时固定传 `id_slot`（已实测生效），或建议 `--parallel 1`”。
3. **0006 §6 的兼容风险已经有了具体结论。** 在服务端 `--reasoning-format deepseek`（本机默认）下，思考 + `json_schema` 可以共存：
   先输出 `reasoning_content`，再输出受约束的 JSON。按请求传 `reasoning_format:"none"` 再叠加 schema 和思考时，**立即返回 HTTP 400**
   `Failed to initialize samplers: Unexpected empty grammar stack after accepting piece: <think>`，不会挂起。
   按请求传 `chat_template_kwargs:{"enable_thinking":false}` 生效，渲染结尾变成空的 `<think>\n\n</think>\n\n`。
   另外，`/props.default_generation_settings.params.reasoning_format` 显示 `none`，与实际启动参数 deepseek 不一致，不能用它判断服务端的设置。
4. **0002 §9 / 0006 §4：`tools` 模式在 32k 档超出固定前缀预算。** 执行阶段 7 个动作渲染成 tools 后，固定前缀是 2101 token，超过 12%·T≈2077；
   schema 模式只有 498 token，因为 schema 只转成 grammar，不进入提示（第 2 节的计数已证）。0002 §3 表中“第 3 段：动作/工具定义”在 schema 模式下
   实际为空；模型只能看到阶段提示词里对动作的文字描述，所以提示词里的动作说明不能省。
5. **D2：`oneOf` 在 b11060 + 本模型上可用而且被强制执行。** 自然场景 6/6 有效；在“只给 edit 的 path”这个对抗场景里，`oneOf` 迫使模型补齐了
   `search`/`replace`，而扁平 schema 放行了缺参的对象。按 0006 “按 (service, model) 记录”的规则，可以对该组合启用 `oneOf`。
   它不进入提示，因此不增加固定前缀。
6. **0002 §7 补充：** 提示 + `max_tokens` > n_ctx 时，服务端**不会**预先拒绝（HTTP 200），所以溢出只能从提示长度判断。

### D5 推荐

- 23 个样例 × 4 种格式（共 92 次调用）：`flat_schema`、`oneof_schema`、`tools` 的首次匹配率均为 **100%**（22 次精确匹配 + 1 次空白匹配），
  格式错误率均为 0%，改动正确率均为 95.7%；`hybrid` 的首次匹配率为 **95.7%**（1 次在 SEARCH 里带上了 `4: ` 行号前缀），格式错误率 0%，改动正确率 91.3%。
- 按 0006 规则：四者都在最高值的 5 个百分点以内，格式错误率持平（0%），按平局规则 → **扁平 schema**。
- 说明：样例偏简单，四种格式都接近满分，区分度有限，因此按设计在阶段 4 用真实任务复核。混合格式的平均输出 token 少约 23%（79 对 103），
  JSON 格式唯一一次空白匹配是因为模型丢掉了行首缩进；混合格式唯一一次失败是带上了行号。如果以后改用混合格式，
  要在提示里强调“不要带行号”，并在程序侧剥掉 `^\d+: ` 前缀。
  `tools` 要多占 1603 token 的提示，不适合 32k 档。

### 回填建议（人工汇总）

| 设计条目 | 状态 | 实测值 / 行为 |
|---|---|---|
| L1 | 已实测 | `/props` → `default_generation_settings.n_ctx=32768`、`total_slots=4`、`model_path`、`chat_template`（7950 字符，含 `enable_thinking`）、`chat_template_caps`、`build_info=b11060-426090367`；`/slots` 给出每个槽位的 `n_ctx` |
| L2 | 已实测 | `POST /apply-template {messages, chat_template_kwargs?, tools?}` → `{prompt}`；`POST /tokenize {content, add_special, parse_special, with_pieces}` → `{tokens:[id]}` 或 `{tokens:[{id,piece}]}`；对整段渲染提示计数与 `usage.prompt_tokens` 在思考开/关、json_schema、tools 四种场景下逐 token 相等（784/786/786/2389）；本模板 `add_special` 不加 token；计数时必须带上与实际请求相同的 `chat_template_kwargs` |
| L5 | 已实测 | `timings`: cache_n、prompt_n、prompt_ms、prompt_per_second、predicted_n、predicted_ms、predicted_per_second、draft_n、draft_n_accepted；`prompt_tokens = prompt_n + cache_n` |
| L6 | 已实测 | `usage.prompt_tokens_details.cached_tokens` 存在，所有调用中都等于 `timings.cache_n` |
| L7 | 已实测 | `tools` + `tool_choice:"required"` 可用（finish=`tool_calls`，参数为 JSON 字符串）；`auto` 也返回工具调用；流式时第一个 delta 带 `{index,id,type,function{name,arguments:"{"}}`，之后是 `{index,function{arguments:片段}}`；结束 chunk 的 finish=`tool_calls` |
| L7 流式 | 已实测 | `stream_options.include_usage:true` 时，在 finish chunk 之后另有一个 `choices:[]` 的 chunk，携带 `usage` 和 `timings`；不传时仍在最后一个 chunk 给 `timings`，但没有 `usage`；以 `data: [DONE]` 结束；思考开时 delta 字段为 `reasoning_content` / `content` |
| L8 | 已实测 | HTTP 400，`{"error":{"code":400,"message":"request (35876 tokens) exceeds the available context size (32768 tokens), try increasing it","type":"exceed_context_size_error","n_prompt_tokens":35876,"n_ctx":32768}}`；流式请求同样在发 SSE 之前返回 400，错误体相同。识别规则：`error.type == "exceed_context_size_error"`，实际窗口直接取 `error.n_ctx` |
| L9 | 已实测 | 统一 KV，各槽位 `n_ctx` 都是 32768，不平分（10344 token 提示正常）；但请求换到其他槽位后，原槽位的缓存会丢失（回到原槽位时 cache_n=0）；`id_slot` 按请求生效 → 客户端固定 `id_slot`，或建议 `--parallel 1` |
| D4 | 已实测 | `chat_template_kwargs:{"enable_thinking":false}` 按请求生效；执行阶段同一请求：思考开 + schema 用时 46.2 s / 508 token，思考关用时 10.1 s / 124 token；思考 + schema 在 deepseek 格式下兼容，`reasoning_format:"none"` 时返回 400；思考开 + max_tokens=150 → finish=length，content 为空（思考吃光预算）。支持“定位、执行阶段默认关闭思考” |
| D5 | 已实测 | 首次匹配率：flat 100%、oneOf 100%、tools 100%、hybrid 95.7%；格式错误率全为 0% → 按规则选扁平 schema（阶段 4 复核） |
| D2 | 已实测 | `oneOf` 被 llama.cpp b11060 接受并强制执行（必填参数被补齐）；可按 (llama.cpp, 本模型) 启用 |
| 0002 §3 前缀假设 | 已实测（需改文档） | 第 1–5 段在 token 层面确实构成前缀（3 种布局 × 2 对，全部成立）；但混合架构只在检查点复用（检查点在每次请求最后一条消息的开头），因此第 5 段必须以新消息追加、第 6 段必须独立成最后一条消息；按这样的布局，同一步骤内每次只预填充新增的约 390–400 token |
| 0002 §9 固定前缀 | 已实测 | 32k 档预算 12%·T≈2077；schema 模式下定位阶段 429、执行阶段 498 token（阶段提示词 146/215）；schema 以文本放进提示时为 627/781；tools 模式为 1398/2101（执行阶段超出预算） |
| 0006 §7 取消 | 已实测 | 客户端断开后约 0.43 s 槽位变为空闲（max_tokens 1500，只生成了约 10 个 token）：服务端会停止生成 |
| 0002 §7 回复截断 | 已实测 | max_tokens 用尽时 finish_reason=`length`；schema 约束下截断得到的是不完整的 JSON（不能解析），要先按 finish_reason 判断再解析 |


## 回填建议（自动汇总）

| 设计条目 | 状态 | 实测值 / 行为 |
|---|---|---|
| L1 | 已实测 | '/props.default_generation_settings.n_ctx'=32768；另有 'total_slots'、'model_path'、'chat_template'、'chat_template_caps'、'build_info'（b11060-426090367） |
| L2 | 已实测 | '/apply-template' 请求 '{messages, chat_template_kwargs?, tools?}' → '{prompt}'；'/tokenize' 请求 '{content, add_special, parse_special, with_pieces}' → '{tokens:[id…]}'，'with_pieces:true' 时为 '{tokens:[{id,piece}…]}'；对渲染后整段提示计数与 'usage.prompt_tokens' 逐 token 相等；本模板 'add_special' 不增加 token（无 BOS） |
| L6 | 已实测 | 'usage.prompt_tokens_details.cached_tokens' 存在，与 'timings.cache_n' 相等：True |
| L5 | 已实测 | 'timings' 含 cache_n、prompt_n、prompt_ms、prompt_per_second、predicted_n、predicted_per_second（另有 draft_n/draft_n_accepted）；'usage.prompt_tokens = prompt_n + cache_n' |
| 0002 §3 前缀假设 | 已实测 | 3 种布局下第 1–5 段均为 token 前缀；首个分叉位置 − cache_n = [1, 1, 495, 481, 164, 140]；槽位与跨槽位行为见报告第 4 节 |
| D4 / 0006 §6 思考 | 已实测 | 按请求 'chat_template_kwargs:{enable_thinking:false}' 生效（reasoning_content 长度 0，json_schema 调用 10.09 s / 124 token；思考开 46.21 s / 508 token）；默认 reasoning_format 下思考 + json_schema 兼容（先思考后受约束 JSON，JSON 有效=True）；'reasoning_format:"none"' + json_schema + 思考 → HTTP 400 '"Failed to initialize samplers: Unexpected empty grammar stack after accepting piece: <think> (248068)"'；思考开 + max_tokens=150 → finish=length、content 为空 |
| 0002 §9 固定前缀 | 已实测 | 32k 档预算 2077；执行阶段 schema 模式 498，schema 文本化 781，tools 模式 2101；定位阶段 schema 模式 429 |
| D5 | 已实测 | 按 0006 规则推荐 flat_schema（flat_schema: 首次匹配 100.0%、格式错误 0.0%、改动正确 95.7%；oneof_schema: 首次匹配 100.0%、格式错误 0.0%、改动正确 95.7%；tools: 首次匹配 100.0%、格式错误 0.0%、改动正确 95.7%；hybrid: 首次匹配 95.7%、格式错误 0.0%、改动正确 91.3%） |
| L8 | 已实测 | HTTP 400，错误体 '{"error": {"code": 400, "message": "request (35876 tokens) exceeds the available context size (32768 tokens), try increasing it", "type": "exceed_context_size_error", "n_prompt_tokens": 35876, "n_ctx": 32768}}'；流式同样在 SSE 开始前返回 HTTP 400 |
| L9 | 已实测 | 'total_slots'=4，'/slots' 每槽 n_ctx=[32768, 32768, 32768, 32768]；约 10500 token 提示 HTTP 200，槽位未平分窗口（本构建为统一 KV，多槽并发时共享总容量） |
| 0002 §7 回复截断 | 已实测 | max_tokens 用尽时 finish_reason=length；schema 下截断得到不完整 JSON（可解析=False） |
| L7 | 已实测 | 'tools' 被接受（jinja 模板生效，'chat_template_caps.supports_tools=true'）；required → finish=tool_calls；流式以 'delta.tool_calls[{index,id,type,function{name,arguments}}]' 增量返回；usage/timings 出现位置见第 9 节 |
| 0006 §7 取消 | 已实测 | 断开连接后 0.43 s 槽位空闲，n_decoded 最大 10（max_tokens 1500） |

