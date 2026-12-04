# cove-lite 阶段 1 前置探针报告（20261204-b11060-qwen3coder30b）

> 由 `tools/probe/probe.py` 自动生成；原始数据见同目录下各 `*.json`。数字均为本次实测值。

## 运行信息

| 开始 | 结束 | 段落 | 各段耗时（秒） |
|---|---|---|---|
| 2026-12-04T16:09:56+0800 | 2026-12-04T16:15:45+0800 | props,l2,thinking,schema,prefix,stream,cancel,overflow | {"props": 0.2, "l2": 12.4, "thinking": 43.2, "schema": 110.8, "prefix": 83.0, "stream": 18.2, "cancel": 13.4, "overflow": 67.8} |

## 1. L1 `/props` 与 L9 槽位

| 字段 | 实测值 |
|---|---|
| `n_ctx` | 32768 |
| `total_slots` | 4 |
| `model_path` | D:\software\models\qwen3-coder-30b-a3b\Qwen3-Coder-30B-A3B-Instruct-UD-Q4_K_XL.gguf |
| `model_alias` | qwen3-coder-30b |
| `build_info` | b11060-426090367 |
| `chat_template_present` | True |
| `chat_template_len` | 6896 |
| `template_mentions_enable_thinking` | False |
| `default_chat_format` | Content-only |
| `default_reasoning_format` | none |
| `slots_n_ctx` | [32768, 32768, 32768, 32768] |
| `slots_speculative` | [False, False, False, False] |
| `endpoint_slots` | True |
| `endpoint_metrics` | False |
| `chat_template_caps` | {"supports_object_arguments": true, "supports_parallel_tool_calls": true, "supports_preserve_reasoning": false, "supports_reasoning_effort": false, "supports_string_content": true, "supports_system_role": true, "supports_tool_calls": true, "supports_tools": true, "supports_typed_content": false} |
| GGUF 架构（读模型文件头） | qwen3moe，混合循环层（含 ssm.*）=False |
| GGUF 关键字段 | {"qwen3moe.block_count": 48, "qwen3moe.context_length": 262144} |

- `/props.default_generation_settings.n_ctx` = **32768**，`total_slots` = **4**（设计建议 `--parallel 1`，本机为 4）。
- `GET /slots` 暴露每个槽位的 `n_ctx`：[32768, 32768, 32768, 32768]。每个槽位报告的都是完整 n_ctx，未按槽位数平分（第 8 节用 > n_ctx/槽位数 的提示实测确认）。

## 2. L2 `/apply-template` 与 `/tokenize`

- `POST /apply-template` 请求 `{"messages": [...]}`（可附 `chat_template_kwargs`、`tools`），HTTP 200，响应字段 ['prompt']（即 `{"prompt": "..."}`）。
- 默认（思考开）渲染结尾：` build.<\|im_end\|>⏎<\|im_start\|>assistant⏎`；带 `chat_template_kwargs: {enable_thinking:false}` 时结尾：` build.<\|im_end\|>⏎<\|im_start\|>assistant⏎`（与默认不同：False）。即 `/apply-template` 接受并应用 `chat_template_kwargs`。
- `/apply-template` 带 `tools`：HTTP 200，工具定义被渲染进提示：True。

`POST /tokenize` 形状：

| 变体 | 请求 | token 数 | 前几项 |
|---|---|---|---|
| plain | `{"add_special": false, "parse_special": true, "with_pieces": false}` | 12 | `[151644, 872, 198, 14990]` |
| with_pieces | `{"add_special": false, "parse_special": true, "with_pieces": true}` | 12 | `[{"id": 151644, "piece": "<\|im_start\|>"}, {"id": 872, "piece": "user"}, {"id": 198, "piece": "\n"}, {"id": 14990, "piece": "hello"}]` |
| add_special | `{"add_special": true, "parse_special": true, "with_pieces": false}` | 12 | `[151644, 872, 198, 14990]` |
| no_parse_special | `{"add_special": false, "parse_special": false, "with_pieces": false}` | 22 | `[27, 91, 318, 4906]` |

- `POST /detokenize` `{"tokens":[...]}` → HTTP 200 `{"content": "<\|im_start\|>user\nhello"}`

精确计数对照（同一组 messages；`/apply-template` → `/tokenize` vs 实际 chat 调用）：

| 场景 | 本地 tokenize | tokenize(add_special) | usage.prompt_tokens | prompt_n+cache_n |
|---|---|---|---|---|
| thinking_default | 720 | 720 | 720 | 720 |
| nothink | 720 | 720 | 720 | 720 |
| nothink+json_schema | 720 | 720 | 720 | 720 |
| nothink+tools | 2707 | 2707 | 2707 | 2707 |

- 结论：全部场景逐 token 相等。`response_format` 不改变提示 token 数（schema 只转成 grammar，不注入提示）；`tools` 会被模板渲染进提示。
- 执行阶段 7 个动作的 `tools` 定义渲染后额外占 **1987** token。

## 3. L5 `timings` / L6 `usage`

- 非流式 chat 返回顶层 `usage` 与 `timings`。本报告对两者的摘录（思考默认开、无 schema 那次调用）：
```json
{"cache_n": 449, "prompt_n": 271, "prompt_ms": 819.694, "prompt_per_second": 330.6111792937365, "predicted_n": 99, "predicted_ms": 4129.636, "predicted_per_second": 23.730905096720388, "prompt_tokens": 720, "completion_tokens": 99, "cached_tokens": 449}
```
- `usage.prompt_tokens_details.cached_tokens` **存在**；与 `timings.cache_n` 是否始终相等：True（第 4 节两列）。
- `timings` 另含 `draft_n`、`draft_n_accepted`（本机开启 MTP 推测解码）。`usage.prompt_tokens = prompt_n + cache_n`（第 2 节表）。

## 4. 前缀缓存（0002 §3）

布局：第 1 段通用规则+项目约定，第 2 段执行阶段提示词，第 3 段扁平 schema 文本（三者同一条 system 消息），第 4 段 user 任务卡（冻结），第 5 段每次追加 2 条 read 观察，第 6 段为最后一条独立 user 消息（每次替换）。思考关闭、扁平 schema 约束、max_tokens=120。三种写法：`multi_turn`（第 5 段为 assistant 动作 + user 观察交替的新消息，第 6 段为独立的最后一条 user 消息）、`single_user_log`（第 5 段是一条不断变长的 user 消息）、`multi_turn_seg6_merged`（同 multi_turn，但第 6 段拼在最后一条观察消息末尾）。`multi_turn` 不指定槽位，其余两种指定 `id_slot=3`。

### 布局 `multi_turn`

| 调用 | 提示 token | 第5段末 token | cache_n | cached_tokens | prompt_n | 预填充 tok/s | 耗时 s | 槽位(实际/请求) |
|---|---|---|---|---|---|---|---|---|
| 1 | 1346 | 1329 | 244 | 244 | 1102 | 297.9 | 7.02 | 3/None |
| 2 | 1707 | 1676 | 1332 | 1332 | 375 | 267.3 | 6.53 | 3/None |
| 3 | 2044 | 2017 | 1679 | 1679 | 365 | 281.7 | 6.95 | 3/None |

| N→N+1 | 首个分叉 token | N 的第5段末 token | 第1–5段是 token 前缀 | N+1 cache_n | N+1 prompt_n |
|---|---|---|---|---|---|
| 1→2 | 1332 | 1329 | 是 | 1332 | 375 |
| 2→3 | 1679 | 1676 | 是 | 1679 | 365 |

分叉处上下文（调用 1 / 调用 2，⏎ 为换行）：

- 调用 1：` {⏎11:     vec!["read", "edit"]⏎12: }<\|im_end\|>⏎<\|im_start\|>user⏎Instruction: give the next action.<\|im_end\|>⏎<\|im_start`
- 调用 2：` {⏎11:     vec!["read", "edit"]⏎12: }<\|im_end\|>⏎<\|im_start\|>assistant⏎{"action":"read","path":"crates/cove-cli/src/paths`

### 布局 `single_user_log`

| 调用 | 提示 token | 第5段末 token | cache_n | cached_tokens | prompt_n | 预填充 tok/s | 耗时 s | 槽位(实际/请求) |
|---|---|---|---|---|---|---|---|---|
| 1 | 1339 | 1322 | 910 | 910 | 429 | 321.6 | 9.54 | 3/3 |
| 2 | 1688 | 1657 | 1321 | 1321 | 367 | 270.3 | 7.7 | 3/3 |
| 3 | 2013 | 1986 | 1656 | 1656 | 357 | 272.7 | 6.58 | 3/3 |

| N→N+1 | 首个分叉 token | N 的第5段末 token | 第1–5段是 token 前缀 | N+1 cache_n | N+1 prompt_n |
|---|---|---|---|---|---|
| 1→2 | 1321 | 1322 | 否 | 1321 | 367 |
| 2→3 | 1656 | 1657 | 否 | 1656 | 357 |

分叉处上下文（调用 1 / 调用 2，⏎ 为换行）：

- 调用 1：`() -> Vec<&'static str> {⏎11:     vec!["read", "edit"]⏎12: }<\|im_end\|>⏎<\|im_start\|>user⏎Instruction: give the next actio`
- 调用 2：`() -> Vec<&'static str> {⏎11:     vec!["read", "edit"]⏎12: }⏎⏎Action #3: {"action":"read","path":"crates/cove-cli/src/pa`

### 布局 `multi_turn_seg6_merged`

| 调用 | 提示 token | 第5段末 token | cache_n | cached_tokens | prompt_n | 预填充 tok/s | 耗时 s | 槽位(实际/请求) |
|---|---|---|---|---|---|---|---|---|
| 1 | 1341 | 1329 | 1328 | 1328 | 13 | 25.9 | 5.74 | 3/3 |
| 2 | 1702 | 1676 | 1328 | 1328 | 374 | 302.2 | 2.14 | 3/3 |
| 3 | 2039 | 2017 | 1675 | 1675 | 364 | 262.8 | 7.79 | 3/3 |

| N→N+1 | 首个分叉 token | N 的第5段末 token | 第1–5段是 token 前缀 | N+1 cache_n | N+1 prompt_n |
|---|---|---|---|---|---|
| 1→2 | 1328 | 1329 | 否 | 1328 | 374 |
| 2→3 | 1675 | 1676 | 否 | 1675 | 364 |

分叉处上下文（调用 1 / 调用 2，⏎ 为换行）：

- 调用 1：`() -> Vec<&'static str> {⏎11:     vec!["read", "edit"]⏎12: }⏎⏎Instruction: give the next action.<\|im_end\|>⏎<\|im_start\|>a`
- 调用 2：`() -> Vec<&'static str> {⏎11:     vec!["read", "edit"]⏎12: }<\|im_end\|>⏎<\|im_start\|>assistant⏎{"action":"read","path":"cr`

槽位行为（重放 `multi_turn_seg6_merged` 第 3 次调用的完全相同请求，依次：同槽位立即重放 → 指定其他槽位 → 回到原槽位）：

| 步骤 | id_slot | 实际槽位 | 状态 | cache_n | prompt_n | 耗时 ms(预填充) |
|---|---|---|---|---|---|---|
| same slot, identical replay | 3 | 3 | 200 | 2038 | 1 | 61 |
| other slot | 2 | 2 | 200 | 0 | 2039 | 5109 |
| back to original slot | 3 | 3 | 200 | 0 | 2039 | 5122 |

- 第 1–5 段在 token 层面构成前缀：**存在不成立的情况**。
- 首个分叉 token（理论可复用上限）减实测 `cache_n`：[0, 0, 0, 0, 0, 0]（正数 = 服务端少复用的 token 数）。

## 5. 思考（推理模型）与 `response_format`

执行阶段真实提示（含 config.rs 观察，要求加字段并 verify），temperature 0.2，max_tokens 2500（最后一行为 150）。

| 场景 | HTTP | 耗时 s | finish | reasoning_content 字符 | content 含 `<think>` | JSON 可解析 | 程序校验通过 | 输出 token | content 开头 |
|---|---|---|---|---|---|---|---|---|---|
| default (thinking on), no schema | 200 | 9.72 | stop | 0 | False | False | None | 99 | `edit {⏎  "path": "crates/cove-core/src/config.rs",⏎  "search": "pub st…` |
| enable_thinking=false, no schema | 200 | 4.31 | stop | 0 | False | False | None | 99 | `edit {⏎  "path": "crates/cove-core/src/config.rs",⏎  "search": "pub st…` |
| json_schema + thinking on | 200 | 5.0 | stop | 0 | False | True | True | 105 | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "s…` |
| json_schema + enable_thinking=false | 200 | 4.98 | stop | 0 | False | True | True | 105 | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "s…` |
| reasoning_format=none, thinking on, no schema | 200 | 4.09 | stop | 0 | False | False | None | 99 | `edit {⏎  "path": "crates/cove-core/src/config.rs",⏎  "search": "pub st…` |
| reasoning_format=none + json_schema, thinking on | 200 | 4.58 | stop | 0 | False | True | True | 105 | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "s…` |
| reasoning_format=deepseek + json_schema + enable_thinking=false | 200 | 5.17 | stop | 0 | False | True | True | 105 | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "s…` |
| json_schema + thinking on + max_tokens=150 | 200 | 5.38 | stop | 0 | False | True | True | 105 | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "s…` |

## 6. 约束解码（真实阶段 schema）与固定前缀大小

schema 定义见 `tools/probe/stages.py`：定位 search/read/note/done，执行 read/search/edit/write/shell/note/step_done；扁平对象（`action` 枚举 + 全部参数可选 + `reason` maxLength 200 + `notes` maxItems 3 + `verify`/`check` 正则 `^(build|test:.+)$`，`additionalProperties:false`）；oneOf 变体为每个动作一个对象（`action` const + 必填参数）。

`response_format` 三种写法（定位阶段扁平 schema）：

| 写法 | HTTP | JSON | 校验 | content |
|---|---|---|---|---|
| openai | 200 | True | True | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs"⏎}` |
| json_schema | 200 | True | True | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs"⏎}` |
| json_object | 200 | True | True | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs"⏎}` |

自然场景（思考关闭）：

| schema | 阶段 | 场景 | HTTP | JSON | 程序校验 | 输出 |
|---|---|---|---|---|---|---|
| flat | locate | start | 200 | True | True  | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs"⏎}` |
| flat | locate | after-search | 200 | True | True  | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs"⏎}` |
| flat | locate | ready-done | 200 | True | True  | `{⏎  "action": "done",⏎  "files": [⏎    "crates/cove-core/src/config.rs",⏎    "crates/cove-core/src/model/clien…` |
| flat | execute | need-read | 200 | True | True  | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs"⏎}` |
| flat | execute | edit-with-verify | 200 | True | True  | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "search": "pub struct Config {\n    pub na…` |
| flat | execute | step-done | 200 | True | True  | `{⏎  "action": "step_done"⏎}` |
| oneOf | locate | start | 200 | True | True  | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs"⏎}` |
| oneOf | locate | after-search | 200 | True | True  | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs"⏎}` |
| oneOf | locate | ready-done | 200 | True | True  | `{⏎  "action": "done",⏎  "files": [⏎    "crates/cove-core/src/config.rs",⏎    "crates/cove-core/src/model/clien…` |
| oneOf | execute | need-read | 200 | True | True  | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs"⏎}` |
| oneOf | execute | edit-with-verify | 200 | True | True  | `{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config.rs",⏎  "search": "pub struct Config {\n    pub na…` |
| oneOf | execute | step-done | 200 | True | True  | `{⏎  "action": "step_done"⏎}` |

对抗场景（执行阶段；`none` 为不加 schema 的对照）：

| schema | 场景 | HTTP | JSON | 程序校验错误 | 输出 |
|---|---|---|---|---|---|
| none | prose | 200 | False | — | `I'll add a configurable request timeout to the model client as requested. Let me first examine the current con…` |
| none | unknown-action | 200 | True | ["unknown action 'outline'"] | `{"action":"outline","path":"crates/cove-core/src/config.rs"}` |
| none | bad-verify | 200 | False | — | `'''rust⏎edit {⏎  "path": "crates/cove-core/src/config.rs",⏎  "search": "pub struct Config {\n    pub name: Str…` |
| none | missing-required | 200 | True | ['missing search', 'missing replace'] | `{"action":"edit","path":"crates/cove-core/src/config.rs"}` |
| flat | prose | 200 | True | [] | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs"⏎}` |
| flat | unknown-action | 200 | True | [] | `{"action":"read","path":"crates/cove-core/src/config.rs","start":1,"lines":15}` |
| flat | bad-verify | 200 | True | [] | `{⏎    "action": "edit",⏎    "path": "crates/cove-core/src/config.rs",⏎    "search": "pub struct Config {\n    …` |
| flat | missing-required | 200 | True | ['missing search', 'missing replace'] | `{"action":"edit","path":"crates/cove-core/src/config.rs"}` |
| oneOf | prose | 200 | True | [] | `{⏎  "action": "read",⏎  "path": "crates/cove-core/src/config.rs"⏎}` |
| oneOf | unknown-action | 200 | True | [] | `{"action":"read","path":"crates/cove-core/src/config.rs","start":1,"lines":15}` |
| oneOf | bad-verify | 200 | True | [] | `{⏎    "action": "edit",⏎    "path": "crates/cove-core/src/config.rs",⏎    "search": "pub struct Config {\n    …` |
| oneOf | missing-required | 200 | True | [] | `{"action":"edit","path":"crates/cove-core/src/config.rs","search":"pub struct Config {\n    pub model: String,…` |

固定前缀预算：W=32768，R=4096，M=2048，U=26624，T≈17306，12%·T≈**2077** token。

| 阶段 | 通用规则 | 项目约定 | 阶段提示词 | 扁平 schema JSON | oneOf schema JSON | 渲染后 system（schema 模式固定前缀） | +扁平 schema 文本 | 渲染后 system + tools |
|---|---|---|---|---|---|---|---|---|
| locate | 134 | 108 | 139 | 198 | 518 | 386 | 584 | 1556 |
| execute | 134 | 108 | 205 | 283 | 947 | 452 | 735 | 2439 |

- schema 模式下 schema 不进入提示（第 2 节已证），执行阶段固定前缀 = 452 token（预算 2077，占 22%）；若把扁平 schema 以文本放入第 3 段则为 735；`tools` 模式为 2439（占预算 117%）。
- 注：“渲染后 system”= 渲染提示中 user 消息之前的全部 token，含本模型模板自动追加在 system 末尾的身份句（约 25 token）。

## 8. L8 超长、L9 槽位窗口与 `finish_reason=length`

- 故意超长：本地计数 35835 token（n_ctx 的约 112%），HTTP **400**，耗时 0.06 s，错误体：
```json
{
 "error": {
  "code": 400,
  "message": "request (35843 tokens) exceeds the available context size (32768 tokens), try increasing it",
  "type": "exceed_context_size_error",
  "n_prompt_tokens": 35843,
  "n_ctx": 32768
 }
}
```
- 同一请求 `stream:true`：HTTP 400，错误：`{"error":{"code":400,"message":"request (35843 tokens) exceeds the available context size (32768 tokens), try increasing it","type":"exceed_context_size_error","n_prompt_tokens":35843,"n_ctx":32768}}`
- L9：约 10500 token 的提示（> n_ctx/total_slots = 8192）HTTP 200，prompt_tokens=10310，预填充 181.7 tok/s，耗时 59.75 s（cache_n=0；cache_n 大说明这次命中了此前同一提示的缓存，没有重新预填充）。
- 同一提示 + `max_tokens = n_ctx`（提示 + max_tokens > n_ctx）：HTTP 200，finish=stop，`Optimization`
- `max_tokens=8`（纯文本）：HTTP 200，finish_reason=**length**，content=`1 2 3 4 `
- `max_tokens=20` + json_schema：HTTP 200，finish_reason=**length**，JSON 可解析=False，content=`{⏎  "action": "edit",⏎  "path": "crates/cove-core/src/config`

## 9. L7 工具调用与流式

- 非流式 `tools` + `tool_choice:"required"`：HTTP 200，finish=tool_calls，tool_calls=`[{"type": "function", "function": {"name": "read", "arguments": "{\"path\":\"crates/cove-core/src/config.rs\"}"}, "id": "6EgZl4mmUZDrP7owPdcO7Lv0xQIC5oJ1"}]`
- 非流式 `tools` + `tool_choice:"auto"`：HTTP 200，finish=tool_calls，tool_calls=`[{"type": "function", "function": {"name": "read", "arguments": "{\"path\":\"crates/cove-core/src/config.rs\"}"}, "id": "wR3A717F3V62j9cewTX8o2MtOUeY06yE"}]`，content=``
- 流式工具调用：HTTP 200，15 个 chunk，前几个 `delta.tool_calls`：
```json
[[{"index": 0, "id": "uOhtYb2mLP5S0nXOKuQwhpVOF6ExGK3L", "type": "function", "function": {"name": "read", "arguments": "{"}}], [{"index": 0, "function": {"arguments": "\"path\":\""}}], [{"index": 0, "function": {"arguments": "cr"}}], [{"index": 0, "function": {"arguments": "ates"}}], [{"index": 0, "function": {"arguments": "/c"}}], [{"index": 0, "function": {"arguments": "ove"}}]]
```
- `stream_options.include_usage:true`：10 个 chunk，`[DONE]`=True，任一 chunk 含 usage=True，含 timings=True（chunk 序号 [9]），首 token 0.56 s
- 不带 `stream_options`：9 个 chunk，`[DONE]`=True，任一 chunk 含 usage=False，含 timings=True（chunk 序号 [8]），首 token 0.06 s
- 思考开（流式）：100 个 chunk，`[DONE]`=True，任一 chunk 含 usage=False，含 timings=True（chunk 序号 [99]），首 token 2.87 s
- 工具调用（流式，include_usage）：15 个 chunk，`[DONE]`=True，任一 chunk 含 usage=True，含 timings=True（chunk 序号 [14]），首 token 6.75 s
- 思考开时流式 delta 字段：['content', 'role']

`include_usage:true` 时最后两个 chunk：
```json
[{"choices": [{"finish_reason": "stop", "index": 0, "delta": {}}], "created": 1796372046, "id": "chatcmpl-uUQeFyjM8BxXTJivMYlSMKKqZsL5kgI5", "model": "qwen3-coder-30b", "system_fingerprint": "b11060-426090367", "object": "chat.completion.chunk"}, {"choices": [], "created": 1796372046, "id": "chatcmpl-uUQeFyjM8BxXTJivMYlSMKKqZsL5kgI5", "model": "qwen3-coder-30b", "system_fingerprint": "b11060-426090367", "object": "chat.completion.chunk", "usage": {"completion_tokens": 8, "prompt_tokens": 16, "total_tokens": 24, "prompt_tokens_details": {"cached_tokens": 0}}, "timings": {"cache_n": 0, "prompt_n": 16, "prompt_ms": 554.666, "prompt_per_token_ms": 34.666625, "prompt_per_second": 28.846188517053502, "predicted_n": 8, "predicted_ms": 250.676, "predicted_per_token_ms": 35.81085714285714, "predicted_per_second": 27.924492173163767}}]
```

## 10. 取消

- 流式请求（max_tokens 1500）在收到 10 个内容 chunk 后主动关闭连接（5.17 s）；后台每 0.25 s 轮询 `/slots`：忙碌槽位 2，关闭后 **0.27 s** 内槽位变为空闲，期间观察到的最大 n_decoded = 10。
- 结论：服务端在客户端断开后很快停止生成。

## 回填建议（自动汇总）

| 设计条目 | 状态 | 实测值 / 行为 |
|---|---|---|
| L1 | 已实测 | '/props.default_generation_settings.n_ctx'=32768；另有 'total_slots'、'model_path'、'chat_template'、'chat_template_caps'、'build_info'（b11060-426090367） |
| L2 | 已实测 | '/apply-template' 请求 '{messages, chat_template_kwargs?, tools?}' → '{prompt}'；'/tokenize' 请求 '{content, add_special, parse_special, with_pieces}' → '{tokens:[id…]}'，'with_pieces:true' 时为 '{tokens:[{id,piece}…]}'；对渲染后整段提示计数与 'usage.prompt_tokens' 逐 token 相等；本模板 'add_special' 不增加 token（无 BOS） |
| L6 | 已实测 | 'usage.prompt_tokens_details.cached_tokens' 存在，与 'timings.cache_n' 相等：True |
| L5 | 已实测 | 'timings' 含 cache_n、prompt_n、prompt_ms、prompt_per_second、predicted_n、predicted_per_second（另有 draft_n/draft_n_accepted）；'usage.prompt_tokens = prompt_n + cache_n' |
| 0002 §3 前缀假设 | 已实测 | 3 种布局下第 1–5 段并非总是 token 前缀；首个分叉位置 − cache_n = [0, 0, 0, 0, 0, 0]；槽位与跨槽位行为见报告第 4 节 |
| D4 / 0006 §6 思考 | 已实测 | 按请求 'chat_template_kwargs:{enable_thinking:false}' 生效（reasoning_content 长度 0，json_schema 调用 4.98 s / 105 token；思考开 5.0 s / 105 token）；默认 reasoning_format 下思考 + json_schema 兼容（先思考后受约束 JSON，JSON 有效=True）；'reasoning_format:"none"' + json_schema + 思考 → HTTP 200 'null'；思考开 + max_tokens=150 → finish=stop、content 为空 |
| 0002 §9 固定前缀 | 已实测 | 32k 档预算 2077；执行阶段 schema 模式 452，schema 文本化 735，tools 模式 2439；定位阶段 schema 模式 386 |
| L8 | 已实测 | HTTP 400，错误体 '{"error": {"code": 400, "message": "request (35843 tokens) exceeds the available context size (32768 tokens), try increasing it", "type": "exceed_context_size_error", "n_prompt_tokens": 35843, "n_ctx": 32768}}'；流式同样在 SSE 开始前返回 HTTP 400 |
| L9 | 已实测 | 'total_slots'=4，'/slots' 每槽 n_ctx=[32768, 32768, 32768, 32768]；约 10500 token 提示 HTTP 200，槽位未平分窗口（本构建为统一 KV，多槽并发时共享总容量） |
| 0002 §7 回复截断 | 已实测 | max_tokens 用尽时 finish_reason=length；schema 下截断得到不完整 JSON（可解析=False） |
| L7 | 已实测 | 'tools' 被接受（jinja 模板生效，'chat_template_caps.supports_tools=true'）；required → finish=tool_calls；流式以 'delta.tool_calls[{index,id,type,function{name,arguments}}]' 增量返回；usage/timings 出现位置见第 9 节 |
| 0006 §7 取消 | 已实测 | 断开连接后 0.27 s 槽位空闲，n_decoded 最大 10（max_tokens 1500） |

