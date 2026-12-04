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

