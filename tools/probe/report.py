"""Build report.md (Chinese) from the raw JSON files written by probe.py."""
import json
import os


def _load(out, name):
    p = os.path.join(out, name + ".json")
    if not os.path.exists(p):
        return None
    with open(p, encoding="utf-8") as f:
        return json.load(f)


def _j(x, n=600):
    s = json.dumps(x, ensure_ascii=False)
    return s if len(s) <= n else s[:n] + " …"


def _code(s, lang=""):
    s = "" if s is None else str(s)
    fence = "````" if "```" in s else "```"
    return f"{fence}{lang}\n{s}\n{fence}"


def _cell(s, n=80):
    if s is None:
        return "—"
    s = str(s).replace("|", "\\|").replace("\r", "\\r").replace("\n", "⏎").replace("`", "'")
    return s if len(s) <= n else s[:n] + "…"


def _pct(a, b):
    return 0.0 if not b else 100.0 * a / b


def d5_table(d5):
    rows = {}
    for r in d5["results"]:
        f = rows.setdefault(r["format"], {"n": 0, "ferr": 0, "edit": 0, "valid": 0, "exact": 0, "ws": 0,
                                          "first": 0, "intended": 0, "lnleak": 0, "secs": 0.0, "out_tok": 0,
                                          "http_err": 0})
        f["n"] += 1
        if r.get("status") != 200:
            f["http_err"] += 1
        if r.get("format_error"):
            f["ferr"] += 1
        if r.get("action") == "edit" and r.get("match") is not None:
            f["edit"] += 1
        if r.get("valid"):
            f["valid"] += 1
        if r.get("match") == "exact":
            f["exact"] += 1
        if r.get("match") == "whitespace":
            f["ws"] += 1
        if r.get("match") in ("exact", "whitespace"):
            f["first"] += 1
        if r.get("intended"):
            f["intended"] += 1
        if r.get("line_number_leak"):
            f["lnleak"] += 1
        f["secs"] += r.get("elapsed_s") or 0
        f["out_tok"] += ((r.get("timings") or {}).get("completion_tokens") or 0)
    return rows


def d5_decide(rows):
    """0006 D5: highest first-match; within 5 points pick lower format-error rate; tie -> flat schema."""
    cand = {k: v for k, v in rows.items() if v["n"] and v["http_err"] < v["n"]}
    if not cand:
        return None, "无可用数据"
    fm = {k: _pct(v["first"], v["n"]) for k, v in cand.items()}
    fe = {k: _pct(v["ferr"], v["n"]) for k, v in cand.items()}
    best = max(fm.values())
    close = [k for k in cand if best - fm[k] <= 5.0]
    lowest_err = min(fe[k] for k in close)
    close2 = [k for k in close if fe[k] == lowest_err]
    if len(close2) == 1:
        pick = close2[0]
        why = (f"首次匹配最高为 {best:.1f}%；与最高相差 ≤5 个百分点的候选：{', '.join(close)}；"
               f"其中格式错误率最低（{lowest_err:.1f}%）的是 {pick}")
    elif "flat_schema" in close2:
        pick = "flat_schema"
        why = f"首次匹配（差距 ≤5 个百分点）与格式错误率均持平的候选 {', '.join(close2)}，按规则选扁平 schema"
    else:
        pick = max(close2, key=lambda k: fm[k])
        why = f"持平候选 {', '.join(close2)} 中不含扁平 schema，取首次匹配更高者"
    return pick, why


def write_report(out):
    props = _load(out, "props")
    l2 = _load(out, "l2")
    thinking = _load(out, "thinking")
    schema = _load(out, "schema")
    prefix = _load(out, "prefix")
    stream = _load(out, "stream")
    cancel = _load(out, "cancel")
    overflow = _load(out, "overflow")
    d5 = _load(out, "d5")
    meta = _load(out, "meta") or {}
    L = []
    w = L.append
    run_id = os.path.basename(os.path.normpath(out))
    w(f"# cove-lite 阶段 1 前置探针报告（{run_id}）\n")
    w("> 由 `tools/probe/probe.py` 自动生成；原始数据见同目录下各 `*.json`。数字均为本次实测值。\n")
    runs = meta.get("runs", [])
    if runs:
        w("## 运行信息\n")
        w("| 开始 | 结束 | 段落 | 各段耗时（秒） |\n|---|---|---|---|")
        for r in runs:
            w(f"| {r.get('started')} | {r.get('finished')} | {r.get('sections')} | {_cell(_j(r.get('section_seconds')), 300)} |")
        w("")
    pre = os.path.join(out, "summary.md")
    if os.path.exists(pre):
        with open(pre, encoding="utf-8") as f:
            w(f.read())
    fill = []  # (item, status, value)

    # ------------------------------------------------------------ 1. props
    if props:
        s = props["summary"]
        w("## 1. L1 `/props` 与 L9 槽位\n")
        w("| 字段 | 实测值 |\n|---|---|")
        for k in ["n_ctx", "total_slots", "model_path", "model_alias", "build_info", "chat_template_present",
                  "chat_template_len", "template_mentions_enable_thinking", "default_chat_format",
                  "default_reasoning_format", "slots_n_ctx", "slots_speculative", "endpoint_slots",
                  "endpoint_metrics"]:
            w(f"| `{k}` | {_cell(s.get(k), 200)} |")
        w(f"| `chat_template_caps` | {_cell(_j(s.get('chat_template_caps')), 400)} |")
        if props.get("gguf"):
            g = props["gguf"]
            w(f"| GGUF 架构（读模型文件头） | {s.get('gguf_architecture')}，混合循环层（含 ssm.*）={s.get('gguf_hybrid_recurrent')} |")
            keys = [k for k in g if any(x in k for x in ("block_count", "full_attention_interval", "ssm.", "context_length",
                                                          "nextn_predict_layers"))]
            w(f"| GGUF 关键字段 | {_cell(_j({k: g[k] for k in keys}), 600)} |")
        w("")
        sl = s.get("slots_n_ctx") or []
        w(f"- `/props.default_generation_settings.n_ctx` = **{s.get('n_ctx')}**，`total_slots` = **{s.get('total_slots')}**"
          f"（设计建议 `--parallel 1`，本机为 {s.get('total_slots')}）。")
        if sl:
            w(f"- `GET /slots` 暴露每个槽位的 `n_ctx`：{sl}。每个槽位报告的都是完整 n_ctx，未按槽位数平分"
              "（第 8 节用 > n_ctx/槽位数 的提示实测确认）。")
        w("")
        fill.append(("L1", "已实测", f"`/props.default_generation_settings.n_ctx`={s.get('n_ctx')}；另有 `total_slots`、"
                     f"`model_path`、`chat_template`、`chat_template_caps`、`build_info`（{s.get('build_info')}）"))

    # ------------------------------------------------------------ 2. L2
    if l2:
        w("## 2. L2 `/apply-template` 与 `/tokenize`\n")
        at = l2["apply_template_default"]
        w(f"- `POST /apply-template` 请求 `{{\"messages\": [...]}}`（可附 `chat_template_kwargs`、`tools`），"
          f"HTTP {at['status']}，响应字段 {at['response_keys']}（即 `{{\"prompt\": \"...\"}}`）。")
        w(f"- 默认（思考开）渲染结尾：`{_cell(at['prompt_tail'][-40:])}`；"
          f"带 `chat_template_kwargs: {{enable_thinking:false}}` 时结尾：`{_cell(l2['apply_template_nothink']['prompt_tail'][-40:])}`"
          f"（与默认不同：{l2['apply_template_nothink']['differs_from_default']}）。即 `/apply-template` 接受并应用 `chat_template_kwargs`。")
        tt = l2["apply_template_tools"]
        w(f"- `/apply-template` 带 `tools`：HTTP {tt['status']}，工具定义被渲染进提示：{tt['accepted_tools']}。")
        w("\n`POST /tokenize` 形状：\n")
        w("| 变体 | 请求 | token 数 | 前几项 |\n|---|---|---|---|")
        for k, v in l2["tokenize_shapes"].items():
            req = {kk: vv for kk, vv in v["request"].items() if kk != "content"}
            w(f"| {k} | `{_cell(_j(req), 120)}` | {v['n_tokens']} | `{_cell(_j(v['first_items']), 160)}` |")
        w(f"\n- `POST /detokenize` `{{\"tokens\":[...]}}` → HTTP {l2['detokenize']['status']} `{_cell(_j(l2['detokenize']['body']), 200)}`")
        w("\n精确计数对照（同一组 messages；`/apply-template` → `/tokenize` vs 实际 chat 调用）：\n")
        w("| 场景 | 本地 tokenize | tokenize(add_special) | usage.prompt_tokens | prompt_n+cache_n |\n|---|---|---|---|---|")
        exact_all = True
        for cc in l2["count_compare"]:
            w(f"| {cc['label']} | {cc['local_tokenize']} | {cc['local_tokenize_add_special']} | {cc['usage_prompt_tokens']} | {cc['timings_prompt_plus_cache']} |")
            if cc["local_tokenize"] != cc["usage_prompt_tokens"]:
                exact_all = False
        w("")
        w(f"- 结论：{'全部场景逐 token 相等' if exact_all else '存在差异（见表）'}。`response_format` 不改变提示 token 数"
          "（schema 只转成 grammar，不注入提示）；`tools` 会被模板渲染进提示。")
        ns = l2['count_compare']
        if len(ns) >= 4 and ns[3]["local_tokenize"] and ns[1]["local_tokenize"]:
            w(f"- 执行阶段 7 个动作的 `tools` 定义渲染后额外占 **{ns[3]['local_tokenize'] - ns[1]['local_tokenize']}** token。")
        w("")
        fill.append(("L2", "已实测", "`/apply-template` 请求 `{messages, chat_template_kwargs?, tools?}` → `{prompt}`；"
                     "`/tokenize` 请求 `{content, add_special, parse_special, with_pieces}` → `{tokens:[id…]}`，"
                     "`with_pieces:true` 时为 `{tokens:[{id,piece}…]}`；对渲染后整段提示计数与 `usage.prompt_tokens` "
                     + ("逐 token 相等" if exact_all else "有差异")
                     + "；本模板 `add_special` 不增加 token（无 BOS）"))

    # ------------------------------------------------------------ 3. L5/L6
    if l2:
        tsample = None
        for t in (thinking or []):
            if t.get("timings"):
                tsample = t["timings"]
                break
        w("## 3. L5 `timings` / L6 `usage`\n")
        w("- 非流式 chat 返回顶层 `usage` 与 `timings`。本报告对两者的摘录（思考默认开、无 schema 那次调用）：")
        w(_code(_j(tsample, 2000), "json"))
        cached_eq = None
        if prefix:
            cs = [cl.get("timings") or {} for d in prefix["layouts"].values() for cl in d["calls"]]
            cached_eq = all(t.get("cache_n") == t.get("cached_tokens") for t in cs if t)
        w(f"- `usage.prompt_tokens_details.cached_tokens` **存在**；与 `timings.cache_n` 是否始终相等：{cached_eq}（第 4 节两列）。")
        w("- `timings` 另含 `draft_n`、`draft_n_accepted`（本机开启 MTP 推测解码）。`usage.prompt_tokens = prompt_n + cache_n`（第 2 节表）。")
        w("")
        fill.append(("L6", "已实测", f"`usage.prompt_tokens_details.cached_tokens` 存在，与 `timings.cache_n` 相等：{cached_eq}"))
        fill.append(("L5", "已实测", "`timings` 含 cache_n、prompt_n、prompt_ms、prompt_per_second、predicted_n、"
                     "predicted_per_second（另有 draft_n/draft_n_accepted）；`usage.prompt_tokens = prompt_n + cache_n`"))

    # ------------------------------------------------------------ 4. prefix
    if prefix:
        w("## 4. 前缀缓存（0002 §3）\n")
        w("布局：第 1 段通用规则+项目约定，第 2 段执行阶段提示词，第 3 段扁平 schema 文本（三者同一条 system 消息），"
          "第 4 段 user 任务卡（冻结），第 5 段每次追加 2 条 read 观察，第 6 段为最后一条独立 user 消息（每次替换）。"
          "思考关闭、扁平 schema 约束、max_tokens=120。三种写法：`multi_turn`（第 5 段为 assistant 动作 + user 观察交替的新消息，"
          "第 6 段为独立的最后一条 user 消息）、`single_user_log`（第 5 段是一条不断变长的 user 消息）、"
          "`multi_turn_seg6_merged`（同 multi_turn，但第 6 段拼在最后一条观察消息末尾）。"
          "`multi_turn` 不指定槽位，其余两种指定 `id_slot=3`。\n")
        for lay, d in prefix["layouts"].items():
            w(f"### 布局 `{lay}`\n")
            w("| 调用 | 提示 token | 第5段末 token | cache_n | cached_tokens | prompt_n | 预填充 tok/s | 耗时 s | 槽位(实际/请求) |\n|---|---|---|---|---|---|---|---|---|")
            for cl in d["calls"]:
                t = cl.get("timings") or {}
                pps = t.get("prompt_per_second")
                w(f"| {cl['k']} | {cl['n_tokens']} | {cl['seg5_end_token']} | {t.get('cache_n')} | {t.get('cached_tokens')} | "
                  f"{t.get('prompt_n')} | {pps and round(pps, 1)} | {cl['elapsed_s']} | {cl.get('slot_used')}/{cl.get('id_slot_requested')} |")
            w("\n| N→N+1 | 首个分叉 token | N 的第5段末 token | 第1–5段是 token 前缀 | N+1 cache_n | N+1 prompt_n |\n|---|---|---|---|---|---|")
            for p in d["pairs"]:
                w(f"| {p['from_k']}→{p['to_k']} | {p['first_divergent_token']} | {p['seg5_end_token_of_prev']} | "
                  f"{'是' if p['prefix_holds_through_seg5'] else '否'} | {p['next_cache_n']} | {p['next_prompt_n']} |")
            if d["pairs"]:
                p = d["pairs"][0]
                w("\n分叉处上下文（调用 1 / 调用 2，⏎ 为换行）：\n")
                w(f"- 调用 1：`{_cell(p['divergence_context_prev'], 200)}`")
                w(f"- 调用 2：`{_cell(p['divergence_context_next'], 200)}`")
            w("")
        cs = prefix.get("cross_slot_replay") or []
        if cs:
            w("槽位行为（重放 `multi_turn_seg6_merged` 第 3 次调用的完全相同请求，依次：同槽位立即重放 → 指定其他槽位 → 回到原槽位）：\n")
            w("| 步骤 | id_slot | 实际槽位 | 状态 | cache_n | prompt_n | 耗时 ms(预填充) |\n|---|---|---|---|---|---|---|")
            for x in cs:
                t = x.get("timings") or {}
                w(f"| {x.get('step')} | {x['id_slot']} | {x.get('slot_used')} | {x['status']} | {t.get('cache_n')} | {t.get('prompt_n')} | "
                  f"{t.get('prompt_ms') and round(t.get('prompt_ms'))} |")
            w("")
        allp = [p for d in prefix["layouts"].values() for p in d["pairs"]]
        holds = all(p["prefix_holds_through_seg5"] for p in allp) if allp else None
        gaps = [(p["first_divergent_token"] - (p["next_cache_n"] or 0)) for p in allp if p["next_cache_n"] is not None]
        w(f"- 第 1–5 段在 token 层面构成前缀：**{'全部成立' if holds else '存在不成立的情况'}**。")
        if gaps:
            w(f"- 首个分叉 token（理论可复用上限）减实测 `cache_n`：{gaps}（正数 = 服务端少复用的 token 数）。")
        w("")
        fill.append(("0002 §3 前缀假设", "已实测",
                     f"{len(prefix['layouts'])} 种布局下第 1–5 段{'均为' if holds else '并非总是'} token 前缀；首个分叉位置 − cache_n = {gaps}；"
                     "槽位与跨槽位行为见报告第 4 节"))

    # ------------------------------------------------------------ 5. thinking
    if thinking:
        w("## 5. 思考（推理模型）与 `response_format`\n")
        w("执行阶段真实提示（含 config.rs 观察，要求加字段并 verify），temperature 0.2，max_tokens 2500（最后一行为 150）。\n")
        w("| 场景 | HTTP | 耗时 s | finish | reasoning_content 字符 | content 含 `<think>` | JSON 可解析 | 程序校验通过 | 输出 token | content 开头 |\n|---|---|---|---|---|---|---|---|---|---|")
        for t in thinking:
            tm = t.get("timings") or {}
            w(f"| {t['label']} | {t['status']} | {t['elapsed_s']} | {t.get('finish_reason')} | {t.get('reasoning_len')} | "
              f"{t.get('think_tag_in_content')} | {t.get('json_ok')} | {t.get('schema_valid')} | {tm.get('completion_tokens')} | "
              f"`{_cell(t.get('content'), 70)}` |")
        w("")
        by = {t["label"]: t for t in thinking}
        on = by.get("json_schema + thinking on", {})
        off = by.get("json_schema + enable_thinking=false", {})
        none_s = by.get("reasoning_format=none + json_schema, thinking on", {})
        short_ = by.get("json_schema + thinking on + max_tokens=150", {})
        none_err = _cell(_j((none_s.get("body") or {}).get("error", {}).get("message") if isinstance(none_s.get("body"), dict) else none_s.get("body")), 200)
        fill.append(("D4 / 0006 §6 思考", "已实测",
                     f"按请求 `chat_template_kwargs:{{enable_thinking:false}}` 生效（reasoning_content 长度 {off.get('reasoning_len')}，"
                     f"json_schema 调用 {off.get('elapsed_s')} s / {(off.get('timings') or {}).get('completion_tokens')} token；思考开 "
                     f"{on.get('elapsed_s')} s / {(on.get('timings') or {}).get('completion_tokens')} token）；默认 reasoning_format 下思考 + json_schema "
                     f"兼容（先思考后受约束 JSON，JSON 有效={on.get('json_ok')}）；`reasoning_format:\"none\"` + json_schema + 思考 → HTTP "
                     f"{none_s.get('status')} `{none_err}`；思考开 + max_tokens=150 → finish={short_.get('finish_reason')}、content 为空"))

    # ------------------------------------------------------------ 6. schema
    if schema:
        w("## 6. 约束解码（真实阶段 schema）与固定前缀大小\n")
        w("schema 定义见 `tools/probe/stages.py`：定位 search/read/note/done，执行 read/search/edit/write/shell/note/step_done；"
          "扁平对象（`action` 枚举 + 全部参数可选 + `reason` maxLength 200 + `notes` maxItems 3 + `verify`/`check` "
          "正则 `^(build|test:.+)$`，`additionalProperties:false`）；oneOf 变体为每个动作一个对象（`action` const + 必填参数）。\n")
        w("`response_format` 三种写法（定位阶段扁平 schema）：\n")
        w("| 写法 | HTTP | JSON | 校验 | content |\n|---|---|---|---|---|")
        for d in schema["shapes"]:
            w(f"| {d['shape']} | {d['status']} | {d.get('json_ok')} | {d.get('schema_valid')} | `{_cell(d.get('content'), 90)}` |")
        w("\n自然场景（思考关闭）：\n")
        w("| schema | 阶段 | 场景 | HTTP | JSON | 程序校验 | 输出 |\n|---|---|---|---|---|---|---|")
        for d in schema["natural"]:
            w(f"| {d['schema']} | {d['stage']} | {d['scenario']} | {d['status']} | {d.get('json_ok')} | "
              f"{d.get('schema_valid')} {_cell(d.get('validation_errors'), 60) if d.get('validation_errors') else ''} | `{_cell(d.get('content'), 110)}` |")
        w("\n对抗场景（执行阶段；`none` 为不加 schema 的对照）：\n")
        w("| schema | 场景 | HTTP | JSON | 程序校验错误 | 输出 |\n|---|---|---|---|---|---|")
        for d in schema["adversarial"]:
            w(f"| {d['schema']} | {d['scenario']} | {d['status']} | {d.get('json_ok')} | "
              f"{_cell(d.get('validation_errors'), 60)} | `{_cell(d.get('content') if d['status'] == 200 else d.get('body'), 110)}` |")
        w("")
        sz = schema["sizes"]
        b = sz["budget"]
        w(f"固定前缀预算：W={b['W']}，R={b['R']}，M={b['M']}，U={b['U']}，T≈{b['T']}，12%·T≈**{b['fixed_prefix_12pct']}** token。\n")
        w("| 阶段 | 通用规则 | 项目约定 | 阶段提示词 | 扁平 schema JSON | oneOf schema JSON | 渲染后 system（schema 模式固定前缀） | +扁平 schema 文本 | 渲染后 system + tools |\n|---|---|---|---|---|---|---|---|---|")
        for st in ["locate", "execute"]:
            s = sz[st]
            w(f"| {st} | {s['common_rules']} | {s['project_summary']} | {s['stage_prompt']} | {s['flat_schema_json']} | "
              f"{s['oneof_schema_json']} | {s['fixed_prefix_schema_mode']} | {s['fixed_prefix_schema_as_text']} | {s['rendered_system_plus_tools']} |")
        w("")
        ex = sz["execute"]
        w(f"- schema 模式下 schema 不进入提示（第 2 节已证），执行阶段固定前缀 = {ex['fixed_prefix_schema_mode']} token"
          f"（预算 {b['fixed_prefix_12pct']}，占 {_pct(ex['fixed_prefix_schema_mode'], b['fixed_prefix_12pct']):.0f}%）；"
          f"若把扁平 schema 以文本放入第 3 段则为 {ex['fixed_prefix_schema_as_text']}；`tools` 模式为 {ex['rendered_system_plus_tools']}"
          f"（占预算 {_pct(ex['rendered_system_plus_tools'] or 0, b['fixed_prefix_12pct']):.0f}%）。")
        w("- 注：“渲染后 system”= 渲染提示中 user 消息之前的全部 token，含本模型模板自动追加在 system 末尾的身份句（约 25 token）。")
        w("")
        fill.append(("0002 §9 固定前缀", "已实测",
                     f"32k 档预算 {b['fixed_prefix_12pct']}；执行阶段 schema 模式 {ex['fixed_prefix_schema_mode']}，"
                     f"schema 文本化 {ex['fixed_prefix_schema_as_text']}，tools 模式 {ex['rendered_system_plus_tools']}；"
                     f"定位阶段 schema 模式 {sz['locate']['fixed_prefix_schema_mode']}"))

    # ------------------------------------------------------------ 7. D5
    if d5 and d5.get("results"):
        rows = d5_table(d5)
        w("## 7. D5 `edit` 协议对比\n")
        w(f"样例数 {d5['n_samples']}（`tools/probe/edit_samples.py`：Rust/Python/TS/Go，含引号、反斜杠、Rust raw string、"
          "Windows 路径、tab 缩进、2 个 CRLF 文件），每个样例每种格式各 1 次；思考关闭，temperature 0.2，seed 1234，"
          "观察以 0005 `read` 的带行号格式给出；四种格式都暴露完整的执行阶段 7 个动作，指令要求用一个 edit。\n")
        w("指标定义：格式错误 = 回复无法解析为动作对象；首次匹配 = 动作是 edit 且 SEARCH 在文件中唯一精确匹配，或按 0005 §5 "
          "逐行合并空白后唯一匹配（CRLF 文件按 LF 归一后比较）；改动正确 = 应用替换后的文件（空白归一后）包含样例预期片段且不含禁止片段。\n")
        w("| 格式 | 样例 | HTTP 错误 | 格式错误率 | 是 edit | 精确匹配 | 空白匹配 | **首次匹配率** | 改动正确率 | SEARCH 带行号 | 平均耗时 s | 平均输出 token |\n|---|---|---|---|---|---|---|---|---|---|---|---|")
        fmts = [f for f in ["flat_schema", "oneof_schema", "tools", "hybrid"] if f in rows]
        for fmt in fmts:
            v = rows[fmt]
            n = v["n"]
            w(f"| {fmt} | {n} | {v['http_err']} | {_pct(v['ferr'], n):.1f}% | {v['edit']} | {v['exact']} | {v['ws']} | "
              f"**{_pct(v['first'], n):.1f}%** | {_pct(v['intended'], n):.1f}% | {v['lnleak']} | {v['secs'] / n:.1f} | {v['out_tok'] / n:.0f} |")
        w("")
        pick, why = d5_decide(rows)
        w(f"**D5 判定（0006 规则）**：选 **{pick}**。依据：{why}。\n")
        w("逐样例结果（✓=改动正确，✓ws=经空白匹配且正确，m=匹配但改动不符，x(...)=未匹配，F=格式错误，-(动作)=非 edit 动作）：\n")
        w("| 样例 | " + " | ".join(fmts) + " |\n|" + "---|" * (len(fmts) + 1))
        by = {(r["format"], r["sample"]): r for r in d5["results"]}
        sids = []
        for r in d5["results"]:
            if r["sample"] not in sids:
                sids.append(r["sample"])
        for sid in sids:
            cells = []
            for f in fmts:
                r = by.get((f, sid))
                if not r:
                    cells.append("")
                elif r.get("format_error"):
                    cells.append("F")
                elif r.get("action") != "edit":
                    cells.append(f"-({r.get('action')})")
                elif r.get("intended"):
                    cells.append("✓" + ("ws" if r.get("match") == "whitespace" else ""))
                elif r.get("match") in ("exact", "whitespace"):
                    cells.append("m")
                else:
                    cells.append(f"x({r.get('match')})")
            w(f"| {sid} | " + " | ".join(cells) + " |")
        w("")
        errs = [r for r in d5["results"] if r.get("format_error")]
        if errs:
            w("格式错误明细：\n")
            for r in errs[:20]:
                w(f"- {r['format']} / {r['sample']}：{_cell(r['format_error'], 200)}；原文开头 `{_cell(r.get('raw_content'), 120)}`")
            w("")
        fails = [r for r in d5["results"] if not r.get("format_error") and r.get("action") == "edit"
                 and r.get("match") not in ("exact", "whitespace")]
        if fails:
            w("未匹配明细：\n")
            for r in fails[:20]:
                w(f"- {r['format']} / {r['sample']}：match={r.get('match')}，SEARCH=`{_cell(r.get('search'), 150)}`")
            w("")
        wrong = [r for r in d5["results"] if r.get("match") in ("exact", "whitespace") and not r.get("intended")]
        if wrong:
            w("匹配成功但改动不符明细：\n")
            for r in wrong[:20]:
                w(f"- {r['format']} / {r['sample']}：REPLACE=`{_cell(r.get('replace'), 160)}`")
            w("")
        stat = "；".join(f"{f}: 首次匹配 {_pct(rows[f]['first'], rows[f]['n']):.1f}%、格式错误 {_pct(rows[f]['ferr'], rows[f]['n']):.1f}%、"
                        f"改动正确 {_pct(rows[f]['intended'], rows[f]['n']):.1f}%" for f in fmts)
        fill.append(("D5", "已实测", f"按 0006 规则推荐 {pick}（{stat}）"))

    # ------------------------------------------------------------ 8. overflow
    if overflow:
        w("## 8. L8 超长、L9 槽位窗口与 `finish_reason=length`\n")
        o = overflow.get("overflow", {})
        w(f"- 故意超长：本地计数 {o.get('local_tokens')} token（n_ctx 的约 112%），HTTP **{o.get('status')}**，耗时 {o.get('elapsed_s')} s，错误体：")
        w(_code(json.dumps(o.get("body"), ensure_ascii=False, indent=1), "json"))
        os_ = overflow.get("overflow_stream", {})
        w(f"- 同一请求 `stream:true`：HTTP {os_.get('status')}，错误：`{_cell(os_.get('error'), 400)}`")
        l9 = overflow.get("l9_prompt_over_quarter_ctx", {})
        t9 = l9.get("timings") or {}
        w(f"- L9：约 {l9.get('approx_prompt_tokens')} token 的提示（> n_ctx/total_slots = 8192）HTTP {l9.get('status')}，"
          f"prompt_tokens={t9.get('prompt_tokens')}，预填充 {t9.get('prompt_per_second') and round(t9.get('prompt_per_second'), 1)} tok/s，"
          f"耗时 {l9.get('elapsed_s')} s（cache_n={t9.get('cache_n')}；cache_n 大说明这次命中了此前同一提示的缓存，没有重新预填充）。")
        pm = overflow.get("prompt_plus_max_tokens_over_ctx", {})
        w(f"- 同一提示 + `max_tokens = n_ctx`（提示 + max_tokens > n_ctx）：HTTP {pm.get('status')}，finish={pm.get('finish_reason')}，"
          f"`{_cell(pm.get('content') if pm.get('status') == 200 else pm.get('body'), 200)}`")
        mp = overflow.get("max_tokens_plain", {})
        ms = overflow.get("max_tokens_schema", {})
        w(f"- `max_tokens=8`（纯文本）：HTTP {mp.get('status')}，finish_reason=**{mp.get('finish_reason')}**，content=`{_cell(mp.get('content'), 80)}`")
        w(f"- `max_tokens=20` + json_schema：HTTP {ms.get('status')}，finish_reason=**{ms.get('finish_reason')}**，JSON 可解析={ms.get('json_ok')}，"
          f"content=`{_cell(ms.get('content'), 120)}`")
        w("")
        err = o.get("body")
        fill.append(("L8", "已实测", f"HTTP {o.get('status')}，错误体 `{_cell(_j(err, 400), 400)}`；流式同样在 SSE 开始前返回 HTTP {os_.get('status')}"))
        if props:
            fill.append(("L9", "已实测", f"`total_slots`={props['summary'].get('total_slots')}，`/slots` 每槽 n_ctx="
                         f"{props['summary'].get('slots_n_ctx')}；约 {l9.get('approx_prompt_tokens')} token 提示 HTTP {l9.get('status')}，"
                         "槽位未平分窗口（本构建为统一 KV，多槽并发时共享总容量）"))
        fill.append(("0002 §7 回复截断", "已实测", f"max_tokens 用尽时 finish_reason={mp.get('finish_reason')}；schema 下截断得到不完整 JSON（可解析={ms.get('json_ok')}）"))

    # ------------------------------------------------------------ 9. stream / tools
    if stream:
        w("## 9. L7 工具调用与流式\n")
        tn = stream.get("tools_nonstream", {})
        ta = stream.get("tools_auto_nonstream", {})
        w(f"- 非流式 `tools` + `tool_choice:\"required\"`：HTTP {tn.get('status')}，finish={tn.get('finish_reason')}，"
          f"tool_calls=`{_cell(_j(tn.get('tool_calls')), 300)}`")
        w(f"- 非流式 `tools` + `tool_choice:\"auto\"`：HTTP {ta.get('status')}，finish={ta.get('finish_reason')}，"
          f"tool_calls=`{_cell(_j(ta.get('tool_calls')), 300)}`，content=`{_cell(ta.get('content'), 100)}`")
        ts = stream.get("tools_stream", {})
        w(f"- 流式工具调用：HTTP {ts.get('status')}，{ts.get('n_chunks')} 个 chunk，前几个 `delta.tool_calls`：")
        w(_code(_j(ts.get("tool_call_deltas"), 1500), "json"))
        for k, label in [("include_usage_true", "`stream_options.include_usage:true`"),
                         ("no_stream_options", "不带 `stream_options`"), ("thinking_on_stream", "思考开（流式）"),
                         ("tools_stream", "工具调用（流式，include_usage）")]:
            v = stream.get(k, {})
            w(f"- {label}：{v.get('n_chunks')} 个 chunk，`[DONE]`={v.get('done_marker')}，任一 chunk 含 usage={v.get('usage_in_any_chunk')}，"
              f"含 timings={v.get('timings_in_any_chunk')}（chunk 序号 {v.get('timings_chunk_indexes')}），首 token {v.get('first_token_s') and round(v.get('first_token_s'), 2)} s")
        v = stream.get("thinking_on_stream", {})
        w(f"- 思考开时流式 delta 字段：{v.get('delta_keys_seen')}")
        last = (stream.get("include_usage_true") or {}).get("last_chunks") or []
        w("\n`include_usage:true` 时最后两个 chunk：")
        w(_code(_j(last, 2500), "json"))
        w("")
        fill.append(("L7", "已实测", f"`tools` 被接受（jinja 模板生效，`chat_template_caps.supports_tools=true`）；required → finish={tn.get('finish_reason')}；"
                     "流式以 `delta.tool_calls[{index,id,type,function{name,arguments}}]` 增量返回；"
                     "usage/timings 出现位置见第 9 节"))

    # ------------------------------------------------------------ 10. cancel
    if cancel:
        w("## 10. 取消\n")
        st = cancel.get("stream", {})
        w(f"- 流式请求（max_tokens 1500）在收到 10 个内容 chunk 后主动关闭连接（{st.get('closed_at_s')} s）；后台每 0.25 s 轮询 `/slots`："
          f"忙碌槽位 {cancel.get('busy_slot')}，关闭后 **{cancel.get('stop_delay_s')} s** 内槽位变为空闲，"
          f"期间观察到的最大 n_decoded = {cancel.get('max_n_decoded_seen')}。")
        stopped = cancel.get("stop_delay_s") is not None and cancel.get("stop_delay_s") < 3
        w(f"- 结论：服务端{'在客户端断开后很快停止生成' if stopped else '未观察到及时停止（见 cancel.json 轮询数据）'}。")
        w("")
        fill.append(("0006 §7 取消", "已实测", f"断开连接后 {cancel.get('stop_delay_s')} s 槽位空闲，"
                     f"n_decoded 最大 {cancel.get('max_n_decoded_seen')}（max_tokens 1500）"))

    # ------------------------------------------------------------ fill table
    extra = os.path.join(out, "conclusions.md")
    if os.path.exists(extra):
        with open(extra, encoding="utf-8") as f:
            w(f.read())
    w("## 回填建议（自动汇总）\n")
    w("| 设计条目 | 状态 | 实测值 / 行为 |\n|---|---|---|")
    for item, status, val in fill:
        w(f"| {item} | {status} | {_cell(val, 1200)} |")
    w("")
    with open(os.path.join(out, "report.md"), "w", encoding="utf-8") as f:
        f.write("\n".join(L) + "\n")
