# 0006 模型接入

- 状态：草稿
- 日期：2026-12-04（创建）
- 关联：0001（D2 工具调用协议、D5 推理服务接口）、0002（计数、溢出、速度上限）、0003（动作协议）、0005（动作的参数）

## 背景

cove-lite 要接入的推理服务有 llama.cpp（llama-server）、Ollama、vLLM、LM Studio，以及提供 OpenAI 兼容接口的云端小模型。这些服务在以下几个方面各不相同：

- 窗口大小怎么查；
- 能不能数 token；
- 能不能约束输出格式；
- 工具调用是否可靠；
- 有没有缓存命中和速度数据；
- 超长时是报错还是静默截断。

本文规定统一的接入方式、启动时的能力探测、动作输出的三种模式，以及各个服务的差异处理。

## 现状与问题

下表中的"状态"一列：

- **已核实**：已逐字核对官方文档原文；
- **调研**：来自对官方文档的调研，实施前要逐条复核；
- **未找到**：官方文档里没有写，需要实测。

### llama.cpp（来源：https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md ）

| 编号 | 事实 | 状态 |
|---|---|---|
| L1 | `GET /props` 返回 `default_generation_settings.n_ctx`；`/completion` 的返回里也有 `generation_settings.n_ctx` | 已核实 |
| L2 | `POST /apply-template` 传 `messages`（可带 `chat_template_kwargs`、`tools`），返回 `{prompt}`；`POST /tokenize`（`content`、`add_special`、`parse_special`、`with_pieces`）。对渲染后的整段提示 tokenize，计数与 `usage.prompt_tokens` 逐 token 相等（4 种场景：784/786/786/2389）；`response_format` 不改变提示 token 数（schema 只转成 grammar），`tools` 会被渲染进提示 | 已实测（b11060） |
| L3 | `/v1/chat/completions` 的 `response_format` 支持 `{"type":"json_object","schema":…}`、`{"type":"json_schema","schema":…}`，以及 OpenAI 的 `{"type":"json_schema","json_schema":{name,strict,schema}}`。实测扁平和 `oneOf` 两种真实阶段 schema 都被严格约束；只有 `oneOf` 能强制各动作的必填参数 | 已核实；约束已实测 |
| L4 | `cache_prompt` 默认 true：复用上次请求的 KV 缓存，只处理不同的后缀；可能导致结果不完全确定。`--cache-reuse N` 默认 0，通过 KV shifting 复用分块。混合循环架构模型（如 `qwen35`）只能在“检查点”处复用，检查点位于每次请求最后一条消息的开头，见 0002 第 3 节 | 已核实；混合架构行为已实测 |
| L5 | chat 返回 `timings`：`cache_n`、`prompt_n`、`prompt_ms`、`prompt_per_second`、`predicted_n`、`predicted_per_second`，开启推测解码时另有 `draft_n`、`draft_n_accepted`；`usage.prompt_tokens = prompt_n + cache_n` | 已实测 |
| L6 | `usage.prompt_tokens_details.cached_tokens` 存在，且始终等于 `timings.cache_n` | 已实测 |
| L7 | `tools` + `tool_choice: "required"` 可用，流式工具调用以 `delta.tool_calls` 增量返回。带 `stream_options.include_usage` 时最后有一个 `choices: []` 的 chunk 携带 `usage` 和 `timings`；不带时最后一个 chunk 仍有 `timings`、没有 `usage` | 已实测 |
| L8 | 超长：HTTP 400，`{"error":{"code":400,"message":"request (N tokens) exceeds the available context size (M tokens), try increasing it","type":"exceed_context_size_error","n_prompt_tokens":N,"n_ctx":M}}`；流式请求在 SSE 开始前返回同样的 400。提示 + `max_tokens` 超过 `n_ctx` 时不预先拒绝（HTTP 200）；`max_tokens` 用尽时 `finish_reason = length`，schema 约束下得到不完整的 JSON | 已实测 |
| L9 | `--parallel 4` 时 `/slots` 中每个槽位的 `n_ctx` 都是完整的 32768，不平分（统一 KV，多槽并发时共享总容量）。请求换到别的槽位后原槽位的缓存丢失（再回来 `cache_n = 0`）；`id_slot` 按请求生效 | 已实测 |
| L10 | 客户端断开后约 0.43 秒槽位变为空闲，服务端停止生成 | 已实测 |
| L11 | 思考开关：按请求传 `chat_template_kwargs: {"enable_thinking": false}` 生效（同一执行阶段请求：思考开 46 秒 / 508 token，关 10 秒 / 124 token）。默认 `reasoning_format`（deepseek）下思考与 `json_schema` 共存：先思考，再输出受约束的 JSON；按请求传 `reasoning_format: "none"` 再叠加 schema 和思考时立即返回 HTTP 400。思考开且 `max_tokens` 过小时思考吃光预算、正文为空。`/props` 中显示的 `reasoning_format` 与服务端实际启动参数不一致，不能用它判断 | 已实测 |

### Ollama

| 编号 | 事实 | 状态 |
|---|---|---|
| O1 | 默认上下文按显存决定：小于 24 GiB 是 4k，24–48 GiB 是 32k，48 GiB 及以上是 256k。官方建议 agent 和编码工具至少设为 64000；可以用 `OLLAMA_CONTEXT_LENGTH` 设置；`ollama ps` 的 CONTEXT 列显示实际分配的窗口。来源 https://docs.ollama.com/context-length | 已核实 |
| O2 | FAQ 页写的默认值是 4096，与 O1 不一致（https://docs.ollama.com/faq ） | 调研 |
| O3 | `POST /api/show` 的 `model_info["<架构>.context_length"]` 是模型支持的最大窗口，不是实际分配的窗口 | 调研 |
| O4 | OpenAI 兼容接口不接受 `num_ctx`；原生 `/api/chat` 可以用 `options.num_ctx` 设置 | 调研 |
| O5 | 原生接口的 `format` 可以传 JSON schema；`/v1` 接受 `response_format`，但文档没说能不能带 schema | 调研 |
| O6 | 原生接口返回 `prompt_eval_count`、`eval_count` 和各项耗时（纳秒）；`/v1` 有没有缓存命中字段未找到 | 调研 |
| O7 | 没有 tokenize 接口；超长时的行为（报错还是截断）文档里没写 | 未找到 |

### vLLM

| 编号 | 事实 | 状态 |
|---|---|---|
| V1 | 自动前缀缓存只复用开头连续的完整块；每个块的哈希覆盖它之前的所有 token，提示中有一个 token 不同，该块及之后所有块都要重算。来源 https://docs.vllm.ai/en/latest/features/automatic_prefix_caching/ | 已核实 |
| V2 | v0.12.0 删除了 `guided_json` 等字段，改用 `structured_outputs`；也支持 `response_format` 的 `json_schema`。来源 https://docs.vllm.ai/en/latest/features/structured_outputs/ | 调研 |
| V3 | 工具调用必须启动 `--enable-auto-tool-choice` 和 `--tool-call-parser`；`tool_choice` 为 `required` 或指定函数名时走约束解码，保证能解析；为 `auto` 时从原始文本里解析，参数可能格式不对。来源 https://docs.vllm.ai/en/latest/features/tool_calling/ | 调研 |
| V4 | `/v1/models` 是否返回 `max_model_len`、`/tokenize` 的请求字段、前缀缓存是否默认开启 | 未找到 |
| V5 | `--enable-prompt-tokens-details`（默认关闭）开启后 `usage` 里才有 `prompt_tokens_details` | 调研 |

### LM Studio

| 编号 | 事实 | 状态 |
|---|---|---|
| S1 | `GET /api/v1/models` 返回 `max_context_length` 和 `loaded_instances[].config.context_length`（已加载实例的实际窗口），还有 `capabilities.trained_for_tool_use`。来源 https://lmstudio.ai/docs/developer/rest/list | 调研 |
| S2 | `/v1/chat/completions` 支持 `response_format` 的 `json_schema`；GGUF 模型用 llama.cpp 的 grammar，MLX 模型用 Outlines；文档提醒 7B 以下的模型不一定能做好结构化输出。来源 https://lmstudio.ai/docs/developer/openai-compat/structured-output | 调研 |
| S3 | 工具调用分两级：模型模板原生支持的（如 Qwen2.5、Llama 3.1/3.2），和用自定义提示词格式模拟的，后者效果看模型。来源 https://lmstudio.ai/docs/developer/openai-compat/tools | 调研 |
| S4 | tokenize、前缀缓存、缓存命中字段、超长时的行为 | 未找到 |

### 由此得出的问题

| 编号 | 问题 |
|---|---|
| P1 | 拿不到窗口大小，或者拿到的是模型支持的最大值而不是实际分配的值（O3、S1），会把 W 设大。Ollama 在常见显卡上的默认值只有 4k（O1），远小于模型支持的窗口 |
| P2 | 只有 llama.cpp 明确提供"套模板 + 计数"（L2），其余服务的计数都要靠估算加校准（0002 第 2 节） |
| P3 | 自由文本里的工具调用可能参数格式不对（V3），而约束解码在 4 个服务上都有对应能力（L3、O5、V2、S2），只是参数写法不同 |
| P4 | 超长时的行为在 4 个服务的文档里都没有写清楚（L8、O7、V4、S4），只能实测，并且要做好"静默截断"的识别（0002 第 7 节） |

## 目标

1. 用户只需配置 `base_url` 和 `model`，其余由启动时的能力探测决定。探测结果可以逐项手动覆盖。
2. 生效窗口取的是实际分配值。拿不到时，按保守值处理并提示用户。
3. 动作输出在支持约束解码的服务上 100% 可以解析；不支持的服务上，格式错误由校验加重试兜住，并计入统计。
4. 每次调用都记录服务端报告的 token 数、缓存命中和速度（有就记），供 0002 的校准和 0007 的统计使用。

## 范围

- 做：
  - OpenAI 兼容的 chat completions 客户端；
  - Ollama 原生 `/api/chat` 的适配；
  - 服务类型识别和能力探测；
  - 三种动作输出模式；
  - 流式、取消、重试、超时；
  - 用量和速度的采集；
  - 溢出识别；
  - 可选的强模型配置。
- 不做：
  - Anthropic、Gemini 等原生协议。理由：目标是小模型，云端小模型基本都提供 OpenAI 兼容接口；需要时再加。
  - 图片输入。理由：与 0002 的范围一致。
  - 由 cove-lite 自己启动和管理推理服务。理由：服务的部署方式各不相同，由用户自己启动；cove-lite 只负责连接，并在窗口不够时给出建议的启动参数。

## MVP 接入顺序与实测前置

### 实施顺序（从单服务探针起步）

1. **阶段 1 前置探针（写核心循环之前，1～2 小时）**：直接对本机 llama.cpp 和目标模型运行最小探测脚本，回填本文“调研/未找到”条目（`L2/L6/L7/L8/L9`），并实测以下高风险兼容点：
   - **推理模型 `<think>` 与 `response_format` 兼容性**：开启 `json_schema` 约束解码时，验证 `reasoning_format` 与 `<think>` 块是否冲突、阻断或死锁；同时验证按请求关闭思考的开关（例如 `chat_template_kwargs: {"enable_thinking": false}`，【待实测】）是否生效；
   - **执行阶段 `edit`/`write` 协议对比**：用包含多行代码、引号、反斜杠、Rust raw string / Windows 路径的真实样例（至少 20 个），对比 `schema`（扁平）、`schema`（`oneOf`）、原生 `tools`、“JSON 头 + fenced 正文”混合格式（第 4 节）四种写法的**首次匹配成功率**和格式错误率，不在实测前锁死协议（D5）；
   - **真实 schema 的约束有效性**：用定位、执行阶段的完整动作 schema（不是只有一个枚举字段的玩具 schema）发请求，确认输出确实被约束；
   - **固定前缀实际大小**：用 `/apply-template` + `/tokenize` 测出各阶段“提示词 + schema”的 token 数，32k 档执行阶段超过 2k 时按 0002 第 9 节精简；
   - **前缀缓存**：连续两次同步骤调用渲染后的 token 序列是否构成前缀，`timings.cache_n` 是否与预期一致（0002 第 3 节）；
   - **超长错误体**：故意超长一次，记录实际的 HTTP 状态和错误文本，作为第 8 节的“已实测模式”。
2. **MVP 接入 llama.cpp OpenAI 兼容接口**：HTTP 流式和取消 → 动作输出解析与校验 → 窗口探测与精确计数 → 溢出识别 → 用量与 `timings.cache_n` 统计。
3. **【演进】后续扩展（阶段 6）**：Ollama 原生 `/api/chat`（第二个适配）→ vLLM 与 LM Studio → 可选强模型。通用 OpenAI 兼容适配可复用 llama.cpp 客户端，但不得把未实测字段标记为已支持。下文第 2、3 节中 llama.cpp 以外的服务、第 4 节的 `tools` 模式、第 10 节的强模型都属于这一步。

### 动作 schema 规则

- **MVP 只暴露已实现动作**：MVP 定位阶段允许 `search`、行范围 `read`、`note`、`done`（均支持可选 `notes`）；执行阶段允许 `read`、`search`、`edit`（含可选 `verify`、`finish`）、`write`（含可选 `verify`、`finish`）、受限 `shell`、`note`、`step_done`（均支持可选 `notes`）。`outline` 和按符号读取是【演进】，不进入 MVP schema。
- **禁止未实测即混用**：`oneOf` 联合 schema 仅在目标“服务 × 模型”组合通过兼容性测试后启用；否则使用阶段专属扁平对象 + 程序侧二次校验必填参数（或经探针证实更优的协议）。约束解码支持按 `(service, model)` 记录，不只按服务类型推断。
- **未实现即明确标注**：在 MVP 阶段不声称已完成多服务窗口自动探测、Ollama 静默截断识别、原生工具调用和强模型重新计划。

## 调研与参考

- 各服务的事实见"现状与问题"中的 4 张表。
- cove 的流式读取和重试：回复流被中断时，按 2 秒、4 秒、8 秒的间隔重试 3 次（cove `src/engine/agent.rs:35-36` 的 `STREAM_RETRIES`）。本项目沿用这个重试节奏。
- cove 通过服务端报告的超长错误学习窗口（cove `src/model/provider.rs:156`、`:184` 的 `context_overflow`、`reported_window`），并按 `base_url` 和模型缓存（cove `src/config/mod.rs:485-487`）。本项目沿用"学习到的窗口按 (base_url, model) 缓存在用户配置之外"的做法。

## 方案

### 1. 客户端分层

```text
model
 ├─ client      HTTP、流式解析、取消、重试、超时（参考 cove）
 ├─ service     服务类型识别、能力探测、能力记录的缓存
 ├─ adapters    openai（通用）、ollama（原生 /api/chat）
 ├─ output      三种动作输出模式（第 4 节）
 └─ meter       用量、缓存命中、速度的采集，交给 budget 和事件日志
```

上层（`stage`、`assemble`）只看到一个接口：

```text
call(messages, stage_actions: ActionSchema, limits) -> ActionReply | ModelError
```

`ActionReply` 包括：解析好的动作、服务端报告的用量、`finish_reason`、耗时和速度。`ModelError` 区分以下几类：超长、被截断、格式无法解析、网络或服务错误、被取消。

### 2. 服务类型识别【演进】

MVP 只接 llama.cpp：用 `GET /props` 确认服务类型和 `n_ctx`，失败就报错并提示用户检查 `base_url`。以下自动识别在阶段 6 实现。

启动时按顺序探测，第一个成功的就作为服务类型。每次探测的超时是 3 秒。

| 顺序 | 请求 | 识别依据 | 状态 |
|---|---|---|---|
| 1 | `GET /props` | 返回 JSON，并且包含 `default_generation_settings.n_ctx`，判定为 llama.cpp | 字段已核实（L1） |
| 2 | `GET /api/v1/models` | 返回的模型项里有 `max_context_length`，判定为 LM Studio | 调研（S1） |
| 3 | `GET /api/version` | 返回 Ollama 的版本号，判定为 Ollama | 端点待查官方文档 |
| 4 | `GET /version` 和 `GET /v1/models` | 判定为 vLLM 的依据待定 | 待查（V4） |
| 5 | 以上都不符合 | 通用 OpenAI 兼容服务 | —— |

`base_url` 带 `/v1` 后缀时，先去掉它再拼探测路径。用户可以用 `service = "llama.cpp" | "ollama" | "vllm" | "lmstudio" | "openai"` 跳过探测。

### 3. 能力记录

按 (`base_url`, `model`) 缓存在数据目录中（`<数据目录>/capabilities.json`，原子写）：

```json
{ "service": "llama.cpp",
  "window": { "value": 32768, "source": "reported|allocated|learned|configured|default" },
  "tokenize": "exact|none",
  "output_mode": "schema|tools|text",
  "cache_stats": true,
  "speed_stats": true,
  "probed": "UTC 时间",
  "server_fingerprint": "可以识别服务端重启或换模型的内容" }
```

- `server_fingerprint` 在 llama.cpp 上取 `/props` 中的模型路径加 `n_ctx`；其他服务取模型列表里该模型的元数据。指纹变了就重新探测。
- 每一项都可以在配置里覆盖，覆盖的值优先。

窗口按服务分别处理（MVP 只有 llama.cpp 一行，其余为【演进】）：

| 服务 | 取法 | 拿不到或可疑时 |
|---|---|---|
| llama.cpp | `/props` 的 `n_ctx`（L1）。如果 `total_slots > 1`，提示“多个槽位会互相挤掉前缀缓存”（L9：窗口不平分，但换槽位会丢缓存），建议用 `--parallel 1` 启动；无法重启服务时，客户端在整个会话中固定传同一个 `id_slot` | —— |
| Ollama | 用原生 `/api/chat`，每次请求都带 `options.num_ctx`，值为配置的窗口，默认 32768（O4）。不依赖服务端的默认值（O1） | 第一次调用后，如果 `prompt_eval_count` 明显小于本地计数，判定为截断（0002 第 7 节），提示用户检查显存和 `OLLAMA_CONTEXT_LENGTH` |
| LM Studio | `loaded_instances[].config.context_length`（S1） | 模型没有加载时，用 `max_context_length` 并标记"未确认" |
| vLLM | 待 V4 核实；在此之前要求用户配置，或者靠第一次超长错误学习 | 用户没配置时按 32k 保守运行，并提示“窗口未确认” |
| 通用 | 配置值，或者模型表 | 默认 32k |

### 4. 动作输出的三种模式

| 模式 | 做法 | 适用 |
|---|---|---|
| `schema`（默认首选） | 把本阶段的动作定义合成一个 JSON schema，放进 `response_format`（llama.cpp、vLLM、LM Studio）或 `format`（Ollama 原生）。回复正文就是动作对象 | 服务支持约束解码（L3、V2、S2、O5） |
| `tools`【演进】 | 每个动作作为一个工具，`tool_choice = "required"` | 服务的工具调用对 `required` 做了约束解码（vLLM，V3） |
| `text` | 在提示词里说明格式；从回复里取出动作，做校验；失败时把错误反馈给模型重试，最多 2 次 | 前两种都不可用时；或 D5 选定混合格式时用于执行阶段的 `edit`/`write` |

**“JSON 头 + fenced 正文”混合格式**（`text` 模式的一种，D5 的候选）：动作的元数据是一行 JSON，代码正文放在紧跟其后的 fenced 块里，不经 JSON 转义：

````text
{"action":"edit","path":"src/config.rs","verify":"build"}
<<<<<<< SEARCH
    pub name: String,
=======
    pub name: String,
    pub timeout: Option<u64>,
>>>>>>> REPLACE
````

程序解析后得到与 `schema` 模式相同的动作对象，后续校验完全相同。动机：代码里的引号、反斜杠、换行在 JSON 字符串中都要转义，小模型在这里出错的概率高，转义错误会直接表现为 `edit` 匹配失败。是否采用由探针数据决定（D5）。

选择规则：

1. 配置里指定了模式，就用它；
2. 否则，在探测时用**本阶段完整的动作 schema** 发一次约束请求，回复能解析并且符合 schema，就用 `schema`；
3. 否则，【演进】服务是 vLLM 并且启用了工具调用，就用 `tools`；
4. 都不行就用 `text`。

模式可以按阶段分别选择（例如定位阶段 `schema`、执行阶段混合格式），按 (`base_url`, `model`, 阶段) 记录在能力缓存里。

**schema 的写法**：用一个扁平对象——`action` 是枚举，各个动作的参数都作为可选字段，`required` 里只放 `action`。程序按 `action` 的值再做一次完整校验（0003 第 2 节）。

**schema 的序列化约束**（阶段 4 实测）：

- 属性必须按声明顺序序列化（Rust 端 `serde_json` 需开 `preserve_order`）。llama.cpp 按 schema 中的属性顺序生成；按字母序时 `replace` 排在 `search` 前面，扁平模式下模型稳定漏掉 `replace`。
- 必须保留约束：`verify`/`check` 带 `pattern`（`^(build|test:.+)$`），文本字段带 `maxLength`（与 0003、0004 的长度上限一致），整数带上下界（行号 1..9999999）。缺少这些约束时实测出现过 `"build:src/…, test:…"`、超过 300 字符的 note 连续被拒，以及 `start: 1000000000000000`。
- 支持按调用要求某个动作的必填参数（`require_action`）：上一次因缺参数被拒后，下一次调用把该动作的参数设为必填，避免同一种子下重复同样的错误回复。

不用 `oneOf` 联合类型的理由：各服务把 JSON schema 转成语法时，对 `oneOf` 的支持程度不一，这一点有待在实施时测试（D2）。扁平写法最容易被支持，代价是"缺了某个动作的必填参数"要由程序校验，校验失败按 L0 处理（0003 第 5 节）。

### 5. 请求参数

| 参数 | 取值 | 说明 |
|---|---|---|
| `max_tokens` | 执行且关闭思考时为 min(R, 1536)，其他调用为 R（0002 第 1 节） | 截断时不执行部分动作 |
| `temperature` | 0.2，可配置 | 动作要稳定；评测时扫 0、0.2、0.6（D3） |
| `stream` | true | 用于显示进度和取消；同时请求 `stream_options.include_usage`（服务支持时） |
| `cache_prompt` | llama.cpp 上显式传 true | 默认值已经是 true（L4），显式传是为了不受服务端配置影响 |
| `num_ctx` | 仅 Ollama 原生接口，等于 W | 见第 3 节 |

### 6. 推理模型

部分模型会先输出一段思考内容，再给出答案。思考内容既占输出预算，又耗时间。

- 思考内容单独接收：放在 `reasoning_content` 一类字段里，或者包在 `<think>` 标签内的都算。它不进入后续上下文，只在事件日志里记长度和耗时。
- 思考内容计入 R 的预算。如果因为思考太长导致 `finish_reason = length`，按 0002 第 7 节"回复被截断"处理，并在提示里要求精简。
- **默认按阶段开关**：澄清阶段允许思考；定位和执行阶段默认关闭（32k 档 R 只有 4k，思考很容易吃掉整个回复预算，而这两个阶段的单次决策很小）。关闭方式按模型和服务配置，阶段 1 探针确认生效；关不掉的模型，在能力记录里标出，并把这些阶段的 `max_tokens` 提高到 R 的上限、相应减小 T。
- **与 `schema` 约束解码的兼容**（L11 已实测）：在 b11060 + Qwythos-9B 上，默认 `reasoning_format`（deepseek）下思考与 `json_schema` 可以共存；`reasoning_format: "none"` 与 schema、思考同时使用会立即返回 400。因此按请求不传 `reasoning_format`，只用 `chat_template_kwargs.enable_thinking` 开关思考；换模型或换服务端版本时重新跑探针。
- 评测时比较全开、全关和按阶段三种设置（D4）。

### 7. 流式、取消、重试和超时

| 情况 | 处理 |
|---|---|
| 首个 token 的超时 | 默认 300 秒：本地模型在大窗口下预填充可能很慢，可配置 |
| 流中途停顿的超时 | 默认 120 秒没有新数据就视为中断 |
| 网络错误、5xx、服务正在加载模型（llama.cpp 加载中返回 503，调研结果） | 按 2 秒、4 秒、8 秒的间隔重试 3 次（沿用 cove）。**HTTP 5xx 的重试换随机种子**（`seed + 第几次重试`）：服务端异常可能取决于采样出的那条序列，同一个种子会原样复现。**重试用尽后，如果响应里有 “grammar”，再无解码约束地问一次**（去掉 `response_format`，回复仍按同样的方式解析和校验）：Qwen4 复测里 llama.cpp（b12977）的语法采样器对同一个提示词反复抛 500 “Unexpected empty grammar stack after accepting piece”，换种子无效，整个任务因此中断两次。不带约束时，真实服务上的 6 个合成请求都返回了可解析的 JSON。**服务端参数提示**：`-ub 1024 -b 2048` 能把提示词处理速度提高约 17%（175 → 205 token/秒），但同一台机器上 143 个请求出现 16 次这种异常（默认 `-ub` 的 474 个请求为 0 次），**不要用**；Qwen4 的 MTP 和 ngram 投机解码在这台机器上也没有收益（MoE 每个草稿 token 都要读不同的专家：MTP 约 +4%，ngram −30%） |
| 用户取消 | 断开连接，任务状态保持在当前阶段（0003 第 9 节）。服务端在客户端断开后是否停止生成，文档里没写，实施时实测 |
| 4xx | 不重试；先识别是不是超长（第 8 节），其余错误直接报告 |

同一时间只发一个请求，不做并发。

### 8. 溢出的识别

文档里都没写超长时的具体行为（P4）。处理分三档，规则对应 0002 第 7 节：

1. **已实测模式**：阶段 1 探针（以及阶段 6 对其他服务的实测）记录每个服务超长时的 HTTP 状态和错误文本模式，存进能力记录。命中已实测模式时判定为超长，从信息里解析出数字作为实际窗口。
2. **疑似超长**：HTTP 400，只命中通用关键词（context、length、token、too long、exceed），而该服务没有已实测模式。不改 W，按 T 的 75% 重组后重试一次。
3. **静默截断**：只在有精确计数时判定——服务端报告的输入 token 数小于本地精确计数的 90%。只有估算计数时只记告警。

### 9. 用量和速度的采集

| 指标 | llama.cpp | Ollama（原生） | vLLM | LM Studio | 通用 |
|---|---|---|---|---|---|
| 输入 token | `usage.prompt_tokens` | `prompt_eval_count` | `usage.prompt_tokens` | `usage.prompt_tokens` | `usage.prompt_tokens` |
| 输出 token | `usage.completion_tokens` | `eval_count` | `usage.completion_tokens` | `usage.completion_tokens` | `usage.completion_tokens` |
| 缓存命中 | `timings.cache_n` | 未找到 | `prompt_tokens_details.cached_tokens`（需开 V5） | 未找到 | 有就取 |
| 预填充速度 | `timings.prompt_per_second` | `prompt_eval_count` / `prompt_eval_duration` | 未找到 | `stats` 字段（调研） | 由耗时估算 |
| 生成速度 | `timings.predicted_per_second` | `eval_count` / `eval_duration` | 未找到 | `stats.tokens_per_second`（调研） | 由耗时估算 |

服务没有报告用量时，用本地估算值，并在事件日志里标明"估算"。

### 10. 可选的强模型【演进】

- 配置一个独立的 profile（`base_url`、`model`、`api_key`），只用于 0003 “【演进】目标架构”中 L2 级的重新计划，默认关闭。
- API key 只从环境变量读取，不写进能力缓存和事件日志。
- 调用强模型时，同样走本文的接入层和 0002 的预算。它的窗口按它自己的能力记录计算。

## 影响范围

新代码：`model` 模块。上游配置项包括 `base_url`、`model`、`api_key`（从环境变量读）、`service`、`window`、`output_mode`、`temperature`，以及强模型的 profile。下游 `budget` 用计数和窗口，`stage` 用 `call` 接口，`session` 记录用量。

## 验证

1. **单元测试**（用本地的假 HTTP 服务）：
   - 服务类型识别的每个分支；
   - 能力记录的缓存，以及指纹变化后的重新探测；
   - 三种输出模式和混合格式的请求构造和回复解析；
   - `text` 模式取出动作并重试；
   - 流中断后按间隔重试；
   - 取消；
   - 溢出识别的三档（已实测模式、疑似超长、仅精确计数时的静默截断）；
   - 各服务用量字段的映射。
2. **对真实服务的测试**（手动运行或在评测机器上运行，不进 CI）：在 llama.cpp、Ollama、vLLM、LM Studio 上各跑一遍，确认以下几点，并把实测结果补回本文：
   - 窗口取到的是实际分配值；
   - `schema` 模式真的被约束住；
   - 超长时的实际错误文本；
   - Ollama 在 4k 默认窗口下截断能被识别；
   - 取消后服务端是否停止生成。

## 实施计划

- [x] 阶段 1 前置：运行 llama.cpp 本地探针，实测并回填 `L2/L6/L7/L8/L9`、`<think>` + `response_format` 兼容性与思考开关、真实阶段 schema 的约束有效性、固定前缀大小、前缀缓存、超长错误体，以及 `edit` 协议对比（D5）
- [ ] client：流式、取消、重试、超时（MVP）
- [ ] llama.cpp OpenAI 兼容适配、窗口探测、精确计数与选定的动作输出模式（MVP）
- [ ] 用量和 `timings.cache_n` 采集、溢出识别（MVP）
- [ ] Ollama 原生适配与 4k 静默截断实测（阶段 6）
- [ ] vLLM、LM Studio 适配、服务自动识别与能力缓存（阶段 6）
- [ ] 【演进】可选强模型 profile

## 待决策

| 编号 | 问题 | 建议 |
|---|---|---|
| D1 | Ollama 走原生 `/api/chat` 还是 `/v1` | 走原生接口：只有它能按请求设置 `num_ctx`（O4），而默认窗口太小（O1）。`/v1` 只作为备用 |
| D2 | 动作 schema 用扁平对象还是 `oneOf` | MVP 用扁平对象（D5 实测结论）。探针显示 `oneOf` 在（llama.cpp b11060, Qwythos-9B）上也被严格约束，且能强制必填参数、不占提示 token；按 (service, model) 在能力记录中允许启用，在阶段 4 的真实任务上与扁平对比格式错误率后再决定是否改默认 |
| D3 | 默认 temperature | 0.2；在评测集上比较 0、0.2、0.6 |
| D4 | 推理模型是否关闭思考 | 澄清阶段允许思考，定位和执行阶段默认关闭（第 6 节）；各模型的开关写法由阶段 1 探针确认。评测时比较全开、全关和按阶段三种设置 |
| D5 | `edit`/`write` 的正文格式 | 阶段 1 探针在同一组样例上比较扁平 schema、`oneOf` schema、原生 `tools`、“JSON 头 + fenced 正文”四种写法。选首次匹配成功率最高者；差距在 5 个百分点以内时选格式错误率更低者；仍持平时选扁平 schema（实现最简单）。结论写进决策记录，并在阶段 4 的真实任务上复核 |

## 决策记录

- 2026-12-04：只做 OpenAI 兼容接口和 Ollama 原生接口，不做其他协议。
- 2026-12-04：首选 `schema` 模式输出动作。依据 P3：自由文本里的工具调用可能格式不对，而 4 个服务都有约束解码能力。
- 2026-12-04：D5 按阶段 1 探针结论选**扁平 schema**。23 个样例 × 4 种格式：扁平、`oneOf`、原生 `tools` 首次匹配均为 100%，混合格式 95.7%（一次在 SEARCH 里带了行号），格式错误率都是 0%；按平局规则选扁平。样例偏简单，阶段 4 用真实任务复核。
- 2026-12-04：32k 档不使用 `tools` 模式：`tools` 会被渲染进提示，执行阶段固定前缀实测 2101 token，超过 2077 的预算；`schema` 模式下 schema 不进提示，固定前缀为定位 429、执行 498 token。

## 验证结果

- 阶段 1 探针（2026-12-04，llama.cpp b11060 + Qwythos-9B-v2 Q6_K，n_ctx 32768，4 槽位）：`python tools\probe\probe.py --base-url http://127.0.0.1:8080 --out eval\probe\20261204-b11060-qwythos9b`，完整运行约 29 分钟；报告 `eval\probe\20261204-b11060-qwythos9b\report.md`。结论已回填到 L2～L11、第 3 节窗口表、第 6 节、D2 和决策记录。
- `cl-model` 单元测试 44 个通过；对真实服务的冒烟测试：schema 模式定位动作可解析，`count_rendered` 与 `prompt_tokens` 相等（151 = 151）。
- 阶段 4（2026-12-04，5 个 cove 任务，32k，种子 1，flat 与 oneOf 各一轮，报告在 `eval\results\20261204-*-final` 和 `20261204-compare-flat-vs-oneof-s1.md`）：修复 schema 属性顺序和约束问题后，两种写法格式错误都为 0，`edit` 首次匹配除一次外全部精确匹配。属小样本工程观察（0007），不据此改 D2 默认值。

## 遗留

无：尚未实施。
