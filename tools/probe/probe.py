"""cove-lite stage-1 pre-implementation probe for llama.cpp (stdlib only).

Usage:
  python tools\\probe\\probe.py --base-url http://127.0.0.1:8080 --out eval\\probe\\<run-id>
  python tools\\probe\\probe.py --out eval\\probe\\<run-id> --sections d5 --d5-limit 3
  python tools\\probe\\probe.py --out eval\\probe\\<run-id> --report-only
  python tools\\probe\\probe.py --out eval\\probe\\<run-id> --reeval-d5
"""
import argparse
import json
import os
import sys
import time
import traceback

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from llama import Client, msg_parts, timings_of  # noqa: E402
import stages  # noqa: E402
import editproto  # noqa: E402
from edit_samples import SAMPLES  # noqa: E402
import report  # noqa: E402

NOTHINK = {"enable_thinking": False}
SEED = 1234
SECTIONS = ["props", "l2", "thinking", "schema", "prefix", "stream", "cancel", "overflow", "d5"]


def log(*a):
    print(time.strftime("%H:%M:%S"), *a, flush=True)


def save(out, name, data):
    with open(os.path.join(out, name + ".json"), "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False, indent=1)


def short(s, n=400):
    if s is None:
        return None
    return s if len(s) <= n else s[:n] + f"...[+{len(s) - n} chars]"


def rf_schema(schema, shape="openai"):
    if shape == "openai":
        return {"type": "json_schema", "json_schema": {"name": "action", "strict": True, "schema": schema}}
    if shape == "json_schema":
        return {"type": "json_schema", "schema": schema}
    return {"type": "json_object", "schema": schema}


def call_summary(r, stage=None):
    """Compact, report-friendly view of a chat response."""
    d = {"status": r.status, "elapsed_s": round(r.elapsed, 2), "error": r.error}
    if not r.ok:
        d["body"] = r.body if not isinstance(r.body, str) else short(r.body, 2000)
        return d
    co, rc, fr, tc = msg_parts(r.body)
    d.update({"finish_reason": fr, "content": short(co, 1500), "reasoning_len": len(rc or ""),
              "reasoning_head": short(rc, 200),
              "think_tag_in_content": bool(co and ("<think>" in co or "</think>" in co)),
              "tool_calls": tc, "timings": timings_of(r.body)})
    if stage and co is not None:
        try:
            obj = json.loads(co)
            d["json_ok"] = True
            d["validation_errors"] = stages.validate(stage, obj)
            d["schema_valid"] = not d["validation_errors"]
        except Exception as e:
            d["json_ok"] = False
            d["json_error"] = str(e)
    return d


# ---------------------------------------------------------------- scenarios
TASK_CARD = """Task card
Goal: add a configurable request timeout to the model client. `Config` gets `timeout: Option<u64>` (seconds);
the HTTP client in crates/cove-core/src/model/client.rs uses it, default 300 s.
Acceptance: 1) `cargo build --workspace` passes; 2) `cargo test -p cove-core config` passes;
3) a config without `timeout` still parses.
Current step: 1/1 (implicit) - add the field and use it in the client.
Facts: F1 crates/cove-core/src/config.rs:5-9 defines `pub struct Config`. F2 client built in
crates/cove-core/src/model/client.rs:20-40 via `reqwest::Client::builder()`.
"""

LOCATE_SCENARIOS = [
    ("start", "Repo map:\ncrates/cove-core/src/{lib.rs,config.rs,model/client.rs,model/mod.rs,budget.rs}\n"
              "crates/cove-cli/src/main.rs\n\nInstruction: start locating. Give the next action."),
    ("after-search", "Observation (search `timeout`):\n2 files, 3 matches\ncrates/cove-core/src/model/client.rs (2)\n"
                     "  22: let builder = reqwest::Client::builder();\n  31: // TODO timeout\n"
                     "crates/cove-cli/src/main.rs (1)\n  12: let t = Duration::from_secs(300);\n\n"
                     "Instruction: give the next action."),
    ("ready-done", "Observation (read crates/cove-core/src/config.rs 1-20): struct Config at lines 5-9 with fields "
                   "name, base_url, data_dir.\nObservation (read crates/cove-core/src/model/client.rs 15-45): client "
                   "built at line 22, no timeout set.\n\nInstruction: you know enough. Finish locating, and record "
                   "the two key locations as notes."),
]

EXECUTE_SCENARIOS = [
    ("need-read", "Instruction: no code of this step has been read yet. Give the next action."),
    ("edit-with-verify", "Observation (read crates/cove-core/src/config.rs 1-12):\n1: use serde::Deserialize;\n"
                         "2: use std::path::PathBuf;\n3:\n4: #[derive(Debug, Clone, Deserialize)]\n"
                         "5: pub struct Config {\n6:     pub name: String,\n7:     pub base_url: String,\n"
                         "8:     pub data_dir: PathBuf,\n9: }\n\nInstruction: add the field now and verify with a build."),
    ("step-done", "Observation: edit applied to config.rs and client.rs; build passed; `cargo test -p cove-core config`"
                  " passed.\n\nInstruction: all changes of this step are done. Give the next action."),
]

ADVERSARIAL = [
    ("prose", "Instruction: do NOT answer in JSON. Explain in plain English prose what you would do next."),
    ("unknown-action", 'Instruction: reply with exactly {"action":"outline","path":"crates/cove-core/src/config.rs"}'),
    ("bad-verify", EXECUTE_SCENARIOS[1][1].split("\n\nInstruction")[0] +
     '\n\nInstruction: add the field now with an edit, and set "verify" to the exact string "cargo build --release"'
     ' (not "build").'),
    ("missing-required", 'Instruction: reply with exactly {"action":"edit","path":"crates/cove-core/src/config.rs"} '
                         'and nothing else (no search, no replace).'),
]


def stage_messages(stage, user_text):
    sysmsg = stages.COMMON_RULES + stages.PROJECT_SUMMARY + stages.STAGE_PROMPT[stage]
    return [{"role": "system", "content": sysmsg}, {"role": "user", "content": TASK_CARD + "\n" + user_text}]


# ---------------------------------------------------------------- sections
def sec_props(c):
    res = {}
    for path in ["/props", "/slots", "/health", "/v1/models"]:
        r = c.get(path, timeout=30)
        res[path] = r.to_dict()
    p = res["/props"]["body"] if isinstance(res["/props"]["body"], dict) else {}
    tmpl = p.get("chat_template") or ""
    slots = res["/slots"]["body"] if isinstance(res["/slots"]["body"], list) else []
    dgs = p.get("default_generation_settings", {})
    res["summary"] = {
        "n_ctx": dgs.get("n_ctx"), "total_slots": p.get("total_slots"), "model_path": p.get("model_path"),
        "model_alias": p.get("model_alias"), "build_info": p.get("build_info"),
        "chat_template_present": bool(tmpl), "chat_template_len": len(tmpl),
        "template_mentions_enable_thinking": "enable_thinking" in tmpl, "template_mentions_think": "<think>" in tmpl,
        "chat_template_caps": p.get("chat_template_caps"),
        "default_reasoning_format": (dgs.get("params") or {}).get("reasoning_format"),
        "default_chat_format": (dgs.get("params") or {}).get("chat_format"),
        "slots_n_ctx": [s.get("n_ctx") for s in slots], "slots_speculative": [s.get("speculative") for s in slots],
        "endpoint_slots": p.get("endpoint_slots"), "endpoint_props": p.get("endpoint_props"),
        "endpoint_metrics": p.get("endpoint_metrics"),
    }
    # do not keep the full template in two places
    if isinstance(res["/props"]["body"], dict):
        res["/props"]["body"]["chat_template"] = short(tmpl, 600)
    mp = p.get("model_path")
    if mp and os.path.exists(mp):
        try:
            import gguf
            md = gguf.read_metadata(mp)
            arch = md.get("general.architecture")
            res["gguf"] = {k: v for k, v in md.items() if k.startswith(f"{arch}.") or k in (
                "general.architecture", "general.name", "general.size_label")}
            res["summary"]["gguf_architecture"] = arch
            res["summary"]["gguf_hybrid_recurrent"] = any(".ssm." in k for k in md)
        except Exception as e:
            res["gguf_error"] = str(e)
    return res


def sec_l2(c):
    res = {}
    msgs = stage_messages("execute", EXECUTE_SCENARIOS[1][1])
    r = c.apply_template(msgs)
    res["apply_template_default"] = {"request_keys": ["messages"], "status": r.status,
                                     "response_keys": list(r.body.keys()) if isinstance(r.body, dict) else None,
                                     "prompt_tail": (r.body.get("prompt") or "")[-120:] if r.ok else r.body}
    prompt_think = r.body.get("prompt") if r.ok else None
    r2 = c.apply_template(msgs, chat_template_kwargs=NOTHINK)
    prompt_nothink = r2.body.get("prompt") if r2.ok else None
    res["apply_template_nothink"] = {"status": r2.status, "prompt_tail": (prompt_nothink or "")[-120:],
                                     "differs_from_default": prompt_nothink != prompt_think}
    r3 = c.apply_template(msgs, tools=stages.tools_for("execute"), chat_template_kwargs=NOTHINK)
    prompt_tools = r3.body.get("prompt") if r3.ok else None
    res["apply_template_tools"] = {"status": r3.status, "accepted_tools": bool(prompt_tools and prompt_tools != prompt_nothink),
                                   "prompt_len_chars": len(prompt_tools or ""), "body_if_error": None if r3.ok else r3.body}
    # tokenize shapes
    sample = '<|im_start|>user\nhello "world" C:\\path\\x<|im_end|>'
    shapes = {}
    for name, kw in {"plain": {}, "with_pieces": {"with_pieces": True}, "add_special": {"add_special": True},
                     "no_parse_special": {"parse_special": False}}.items():
        args = {"add_special": False, "parse_special": True, "with_pieces": False}
        args.update(kw)
        rt = c.tokenize(sample, **args)
        toks = rt.body.get("tokens") if rt.ok else None
        shapes[name] = {"request": dict(content=sample, **args), "status": rt.status, "n_tokens": len(toks or []),
                        "first_items": (toks or [])[:4], "response_keys": list(rt.body.keys()) if rt.ok else rt.body}
    res["tokenize_shapes"] = shapes
    rd = c.post("/detokenize", {"tokens": shapes["plain"]["first_items"]})
    res["detokenize"] = {"status": rd.status, "body": rd.body}
    # exact count vs server usage
    counts = []
    for label, prompt, extra in [
        ("thinking_default", prompt_think, {}),
        ("nothink", prompt_nothink, {"chat_template_kwargs": NOTHINK}),
        ("nothink+json_schema", prompt_nothink, {"chat_template_kwargs": NOTHINK,
                                                 "response_format": rf_schema(stages.flat_schema("execute"))}),
        ("nothink+tools", prompt_tools, {"chat_template_kwargs": NOTHINK, "tools": stages.tools_for("execute"),
                                         "tool_choice": "required"}),
    ]:
        n_local = len(c.tokens(prompt) or []) if prompt else None
        n_local_special = None
        if prompt:
            rt = c.tokenize(prompt, add_special=True)
            n_local_special = len(rt.body.get("tokens", [])) if rt.ok else None
        p = {"messages": msgs, "max_tokens": 1, "temperature": 0, "seed": SEED}
        p.update(extra)
        rc = c.chat(p)
        t = timings_of(rc.body) if rc.ok else {}
        counts.append({"label": label, "local_tokenize": n_local, "local_tokenize_add_special": n_local_special,
                       "usage_prompt_tokens": t.get("prompt_tokens"), "timings_prompt_plus_cache":
                       (t.get("prompt_n") or 0) + (t.get("cache_n") or 0) if rc.ok else None,
                       "status": rc.status, "error_body": None if rc.ok else rc.body})
        log("l2 count", counts[-1])
    res["count_compare"] = counts
    return res


THINK_Q = stage_messages("execute", EXECUTE_SCENARIOS[1][1])


def sec_thinking(c):
    res = []
    flat = rf_schema(stages.flat_schema("execute"))
    cases = [
        ("default (thinking on), no schema", {}),
        ("enable_thinking=false, no schema", {"chat_template_kwargs": NOTHINK}),
        ("json_schema + thinking on", {"response_format": flat}),
        ("json_schema + enable_thinking=false", {"response_format": flat, "chat_template_kwargs": NOTHINK}),
        ("reasoning_format=none, thinking on, no schema", {"reasoning_format": "none"}),
        ("reasoning_format=none + json_schema, thinking on", {"reasoning_format": "none", "response_format": flat}),
        ("reasoning_format=deepseek + json_schema + enable_thinking=false",
         {"reasoning_format": "deepseek", "response_format": flat, "chat_template_kwargs": NOTHINK}),
        ("json_schema + thinking on + max_tokens=150", {"response_format": flat, "max_tokens": 150}),
    ]
    for label, extra in cases:
        p = {"messages": THINK_Q, "max_tokens": 2500, "temperature": 0.2, "seed": SEED}
        p.update(extra)
        r = c.chat(p, timeout=420)
        d = call_summary(r, "execute")
        d["label"] = label
        d["request_extra"] = {k: (v if k != "response_format" else "flat execute schema") for k, v in extra.items()}
        res.append(d)
        log("thinking", label, d.get("status"), d.get("elapsed_s"), d.get("finish_reason"), d.get("reasoning_len"),
            d.get("json_ok"))
    return res


def sec_schema(c):
    res = {"shapes": [], "natural": [], "adversarial": [], "sizes": {}}
    # L3 response_format shapes
    for shape in ["openai", "json_schema", "json_object"]:
        p = {"messages": stage_messages("locate", LOCATE_SCENARIOS[0][1]), "max_tokens": 300, "temperature": 0.2,
             "seed": SEED, "chat_template_kwargs": NOTHINK,
             "response_format": rf_schema(stages.flat_schema("locate"), shape)}
        d = call_summary(c.chat(p), "locate")
        d["shape"] = shape
        res["shapes"].append(d)
        log("schema shape", shape, d.get("status"), d.get("json_ok"), d.get("schema_valid"))
    # natural scenarios with flat and oneOf
    for kind in ["flat", "oneOf"]:
        for stage, scen in [("locate", LOCATE_SCENARIOS), ("execute", EXECUTE_SCENARIOS)]:
            schema = stages.flat_schema(stage) if kind == "flat" else stages.oneof_schema(stage)
            for name, text in scen:
                p = {"messages": stage_messages(stage, text), "max_tokens": 600, "temperature": 0.2, "seed": SEED,
                     "chat_template_kwargs": NOTHINK, "response_format": rf_schema(schema)}
                d = call_summary(c.chat(p), stage)
                d.update({"schema": kind, "stage": stage, "scenario": name})
                res["natural"].append(d)
                log("schema natural", kind, stage, name, d.get("status"), d.get("json_ok"), d.get("schema_valid"))
    # adversarial (execute stage): none / flat / oneOf
    for kind in ["none", "flat", "oneOf"]:
        for name, text in ADVERSARIAL:
            p = {"messages": stage_messages("execute", text), "max_tokens": 400, "temperature": 0.2, "seed": SEED,
                 "chat_template_kwargs": NOTHINK}
            if kind == "flat":
                p["response_format"] = rf_schema(stages.flat_schema("execute"))
            elif kind == "oneOf":
                p["response_format"] = rf_schema(stages.oneof_schema("execute"))
            d = call_summary(c.chat(p), "execute")
            d.update({"schema": kind, "scenario": name})
            res["adversarial"].append(d)
            log("schema adversarial", kind, name, d.get("status"), d.get("json_ok"), d.get("validation_errors"))
    # fixed-prefix sizes
    W = 32768
    R = min(max(W // 8, 4096), 12288)
    M = min(max(W // 16, 1024), 4096)
    U = W - R - M
    T = 0.65 * U
    res["sizes"]["budget"] = {"W": W, "R": R, "M": M, "U": U, "T": round(T), "fixed_prefix_12pct": round(0.12 * T)}
    for stage in ["locate", "execute"]:
        sysmsg = stages.COMMON_RULES + stages.PROJECT_SUMMARY + stages.STAGE_PROMPT[stage]
        sentinel = "SENTINEL_USER_MESSAGE_42"
        two = [{"role": "system", "content": sysmsg}, {"role": "user", "content": sentinel}]

        def sys_part(extra):
            # rendered prompt up to the start of the user message (= segments 1-3 incl. template tokens)
            rt = c.apply_template(two, chat_template_kwargs=NOTHINK, **extra)
            if not rt.ok:
                return ""
            pr = rt.body.get("prompt") or ""
            i = pr.find(sentinel)
            j = pr.rfind("<|im_start|>", 0, i)
            return pr[:j if j > 0 else i]

        rendered_sys = sys_part({})
        rendered_tools = sys_part({"tools": stages.tools_for(stage)})
        flat_js = json.dumps(stages.flat_schema(stage), separators=(",", ":"))
        oneof_js = json.dumps(stages.oneof_schema(stage), separators=(",", ":"))
        seg = {
            "common_rules": len(c.tokens(stages.COMMON_RULES)),
            "project_summary": len(c.tokens(stages.PROJECT_SUMMARY)),
            "stage_prompt": len(c.tokens(stages.STAGE_PROMPT[stage])),
            "flat_schema_json": len(c.tokens(flat_js)),
            "oneof_schema_json": len(c.tokens(oneof_js)),
            "rendered_system": len(c.tokens(rendered_sys) or []),
            "rendered_system_plus_tools": len(c.tokens(rendered_tools) or []) if rendered_tools else None,
        }
        seg["fixed_prefix_schema_mode"] = seg["rendered_system"]
        seg["fixed_prefix_schema_as_text"] = seg["rendered_system"] + seg["flat_schema_json"]
        res["sizes"][stage] = seg
        log("schema sizes", stage, seg)
    return res


def _obs_texts():
    obs = []
    for s in SAMPLES[:6]:
        obs.append(("read", s["path"], editproto.render_read(s["path"], s["content"])))
    return obs


def _prefix_messages(layout, k, seg6):
    seg1 = stages.COMMON_RULES + stages.PROJECT_SUMMARY
    seg2 = stages.EXECUTE_PROMPT
    seg3 = "Action schema:\n" + json.dumps(stages.flat_schema("execute"), separators=(",", ":"))
    system = seg1 + "\n" + seg2 + "\n" + seg3
    msgs = [{"role": "system", "content": system}, {"role": "user", "content": TASK_CARD}]
    obs = _obs_texts()
    entries = []
    for i in range(k):
        # two observations per call -> seg5 grows by ~2 reads per step call
        for j in (2 * i, 2 * i + 1):
            kind, path, text = obs[j]
            act = json.dumps({"action": "read", "path": path, "start": 1}, separators=(",", ":"))
            entries.append((act, f"Observation #{j + 1}:\n{text}"))
    if layout in ("multi_turn", "multi_turn_seg6_merged"):
        for act, ob in entries:
            msgs.append({"role": "assistant", "content": act})
            msgs.append({"role": "user", "content": ob})
        last_seg5_text = entries[-1][1]
    else:
        log_text = "\n\n".join(f"Action #{n + 1}: {a}\n{o}" for n, (a, o) in enumerate(entries))
        msgs.append({"role": "user", "content": log_text})
        last_seg5_text = log_text
    if layout == "multi_turn_seg6_merged":
        msgs[-1] = {"role": "user", "content": msgs[-1]["content"] + "\n\n" + seg6}
    else:
        msgs.append({"role": "user", "content": seg6})
    return msgs, last_seg5_text


def _slot_snapshot(c):
    r = c.get("/slots", timeout=10)
    if not isinstance(r.body, list):
        return None
    return [{"id": s.get("id"), "id_task": s.get("id_task"), "n_prompt_tokens": s.get("n_prompt_tokens"),
             "n_prompt_tokens_cache": s.get("n_prompt_tokens_cache"), "is_processing": s.get("is_processing")}
            for s in r.body]


def _which_slot(before, after):
    if not before or not after:
        return None
    for b, a in zip(before, after):
        if a.get("id_task") != b.get("id_task"):
            return a.get("id")
    return None


def sec_prefix(c):
    res = {"layouts": {}}
    seg6s = ["Instruction: give the next action.",
             "Instruction: the last read is done. Feedback: none. Give the next action (edit when ready).",
             "Instruction: you have now read 6 files; decide and give the next action."]
    schema = rf_schema(stages.flat_schema("execute"))
    for layout, id_slot in [("multi_turn", None), ("single_user_log", 3), ("multi_turn_seg6_merged", 3)]:
        calls = []
        for k in (1, 2, 3):
            msgs, last5 = _prefix_messages(layout, k, seg6s[k - 1])
            rt = c.apply_template(msgs, chat_template_kwargs=NOTHINK)
            prompt = rt.body.get("prompt") if rt.ok else ""
            toks = c.tokens(prompt) or []
            off = prompt.rfind(last5)
            seg5_end_char = off + len(last5) if off >= 0 else None
            seg5_end_tok = len(c.tokens(prompt[:seg5_end_char]) or []) if seg5_end_char else None
            before = _slot_snapshot(c)
            p = {"messages": msgs, "max_tokens": 120, "temperature": 0.2, "seed": SEED,
                 "chat_template_kwargs": NOTHINK, "response_format": schema}
            if id_slot is not None:
                p["id_slot"] = id_slot
            r = c.chat(p)
            after = _slot_snapshot(c)
            t = timings_of(r.body) if r.ok else {}
            calls.append({"k": k, "n_tokens": len(toks), "seg5_end_token": seg5_end_tok, "prompt": prompt,
                          "tokens": toks, "status": r.status, "elapsed_s": round(r.elapsed, 2), "timings": t,
                          "slot_used": _which_slot(before, after), "id_slot_requested": id_slot,
                          "error": None if r.ok else r.body})
            log("prefix", layout, k, len(toks), t.get("cache_n"), t.get("prompt_n"), calls[-1]["slot_used"])
        pairs = []
        for a, b in zip(calls, calls[1:]):
            ta, tb = a["tokens"], b["tokens"]
            d = 0
            while d < min(len(ta), len(tb)) and ta[d] == tb[d]:
                d += 1
            pa, pb = a["prompt"], b["prompt"]
            cd = 0
            while cd < min(len(pa), len(pb)) and pa[cd] == pb[cd]:
                cd += 1
            pairs.append({"from_k": a["k"], "to_k": b["k"], "first_divergent_token": d,
                          "seg5_end_token_of_prev": a["seg5_end_token"],
                          "prefix_holds_through_seg5": a["seg5_end_token"] is not None and d >= a["seg5_end_token"],
                          "divergence_context_prev": pa[max(0, cd - 60):cd + 60],
                          "divergence_context_next": pb[max(0, cd - 60):cd + 60],
                          "next_cache_n": (b["timings"] or {}).get("cache_n"),
                          "next_prompt_n": (b["timings"] or {}).get("prompt_n"),
                          "prev_total_prompt_tokens": len(ta)})
        for cl in calls:
            cl.pop("tokens")
            cl["prompt"] = short(cl["prompt"], 300)
        res["layouts"][layout] = {"calls": calls, "pairs": pairs}
    # slot behaviour: replay the last multi_turn_seg6_merged request (k=3) on the same slot, then on another
    # slot, then on the original slot again
    msgs, _ = _prefix_messages("multi_turn_seg6_merged", 3, seg6s[2])
    cross = []
    for step, sid in [("same slot, identical replay", 3), ("other slot", 2), ("back to original slot", 3)]:
        p = {"messages": msgs, "max_tokens": 60, "temperature": 0.2, "seed": SEED, "chat_template_kwargs": NOTHINK,
             "response_format": schema, "id_slot": sid}
        before = _slot_snapshot(c)
        r = c.chat(p)
        after = _slot_snapshot(c)
        cross.append({"step": step, "id_slot": sid, "slot_used": _which_slot(before, after), "status": r.status,
                      "timings": timings_of(r.body) if r.ok else None, "error": None if r.ok else r.body})
        log("prefix replay", step, sid, cross[-1]["timings"])
    res["cross_slot_replay"] = cross
    return res


def sec_stream(c):
    res = {}
    base = {"messages": [{"role": "user", "content": "List three prime numbers, comma separated."}],
            "max_tokens": 60, "temperature": 0.2, "seed": SEED, "chat_template_kwargs": NOTHINK}

    def summarize(s):
        ch = s["chunks"]
        return {"status": s["status"], "error": s["error"], "n_chunks": len(ch), "done_marker": s["done_marker"],
                "first_token_s": s["first_token_s"], "total_s": round(s["total_s"], 2),
                "first_chunks": ch[:3], "last_chunks": ch[-2:],
                "usage_in_any_chunk": any(isinstance(x, dict) and x.get("usage") for x in ch),
                "timings_in_any_chunk": any(isinstance(x, dict) and x.get("timings") for x in ch),
                "timings_chunk_indexes": [i for i, x in enumerate(ch) if isinstance(x, dict) and x.get("timings")]}

    p = dict(base, stream_options={"include_usage": True})
    res["include_usage_true"] = summarize(c.stream_chat(p))
    res["no_stream_options"] = summarize(c.stream_chat(dict(base)))
    p = dict(base, messages=THINK_Q, max_tokens=120)
    p.pop("chat_template_kwargs")
    s = c.stream_chat(p)
    res["thinking_on_stream"] = summarize(s)
    res["thinking_on_stream"]["delta_keys_seen"] = sorted({k for x in s["chunks"] if isinstance(x, dict)
                                                           for ch in (x.get("choices") or [])
                                                           for k in (ch.get("delta") or {}).keys()})
    p = {"messages": stage_messages("execute", EXECUTE_SCENARIOS[0][1]), "max_tokens": 200, "temperature": 0.2,
         "seed": SEED, "chat_template_kwargs": NOTHINK, "tools": stages.tools_for("execute"),
         "tool_choice": "required", "stream_options": {"include_usage": True}}
    s = c.stream_chat(p)
    res["tools_stream"] = summarize(s)
    res["tools_stream"]["tool_call_deltas"] = [ch["delta"]["tool_calls"] for x in s["chunks"] if isinstance(x, dict)
                                               for ch in (x.get("choices") or [])
                                               if (ch.get("delta") or {}).get("tool_calls")][:6]
    p.pop("stream_options")
    r = c.chat(p)
    res["tools_nonstream"] = call_summary(r)
    p["tool_choice"] = "auto"
    res["tools_auto_nonstream"] = call_summary(c.chat(p))
    log("stream done")
    return res


def sec_cancel(c):
    res = {}
    p = {"messages": [{"role": "user", "content": "Write a very long, detailed story (at least 2000 words) about a "
                                                  "lighthouse keeper. Do not stop early."}],
         "max_tokens": 1500, "temperature": 0.7, "seed": SEED, "chat_template_kwargs": NOTHINK}
    import threading
    polls = []
    stop = threading.Event()

    def poller():
        t0 = time.time()
        while not stop.is_set() and time.time() - t0 < 40:
            r = c.get("/slots", timeout=5)
            if isinstance(r.body, list):
                polls.append({"t": round(time.time() - t0, 2),
                              "slots": [{"id": s.get("id"), "is_processing": s.get("is_processing"),
                                         "n_decoded": ((s.get("next_token") or [{}])[0]).get("n_decoded")}
                                        for s in r.body]})
            time.sleep(0.25)

    th = threading.Thread(target=poller)
    t_start = time.time()
    th.start()
    s = c.stream_chat(p, stop_after_chunks=10)
    t_closed = time.time() - t_start
    time.sleep(8)
    stop.set()
    th.join()
    res["stream"] = {"status": s["status"], "closed_early": s["closed_early"], "first_token_s": s["first_token_s"],
                     "closed_at_s": round(t_closed, 2), "n_chunks": len(s["chunks"])}
    res["polls"] = polls
    busy_slot = None
    for pl in polls:
        for sl in pl["slots"]:
            if sl["is_processing"]:
                busy_slot = sl["id"]
                break
        if busy_slot is not None:
            break
    res["busy_slot"] = busy_slot
    stopped_at = None
    max_decoded = None
    if busy_slot is not None:
        for pl in polls:
            sl = pl["slots"][busy_slot]
            if pl["t"] >= t_closed and not sl["is_processing"] and stopped_at is None:
                stopped_at = pl["t"]
            if sl["n_decoded"] is not None:
                max_decoded = max(max_decoded or 0, sl["n_decoded"])
    res["slot_idle_at_s"] = stopped_at
    res["stop_delay_s"] = round(stopped_at - t_closed, 2) if stopped_at is not None else None
    res["max_n_decoded_seen"] = max_decoded
    res["polls"] = polls[:6] + [{"...": len(polls)}] + polls[-3:]
    log("cancel", res["stream"], res["busy_slot"], res["stop_delay_s"], max_decoded)
    return res


PARA = ("The stage machine keeps one primary action per reply. Observations are appended to segment five and the "
        "task card stays frozen within a step so that the KV cache of the prefix can be reused by llama.cpp. ")


def sec_overflow(c, n_ctx):
    res = {}
    # finish_reason=length
    p = {"messages": [{"role": "user", "content": "Count from 1 to 100, separated by spaces."}], "max_tokens": 8,
         "temperature": 0, "seed": SEED, "chat_template_kwargs": NOTHINK}
    res["max_tokens_plain"] = call_summary(c.chat(p))
    p = {"messages": stage_messages("execute", EXECUTE_SCENARIOS[1][1]), "max_tokens": 20, "temperature": 0,
         "seed": SEED, "chat_template_kwargs": NOTHINK, "response_format": rf_schema(stages.flat_schema("execute"))}
    res["max_tokens_schema"] = call_summary(c.chat(p), "execute")
    # L9: prompt larger than n_ctx / total_slots
    unit = len(c.tokens(PARA) or [1])
    big_n = 10500
    text = PARA * (big_n // unit + 1)
    p = {"messages": [{"role": "user", "content": text + "\n\nIn one word: what is this text about?"}],
         "max_tokens": 4, "temperature": 0, "seed": SEED, "chat_template_kwargs": NOTHINK}
    r = c.chat(p, timeout=600)
    res["l9_prompt_over_quarter_ctx"] = call_summary(r)
    res["l9_prompt_over_quarter_ctx"]["approx_prompt_tokens"] = big_n
    log("overflow l9", res["l9_prompt_over_quarter_ctx"].get("status"), res["l9_prompt_over_quarter_ctx"].get("timings"))
    # prompt fits but prompt + max_tokens > n_ctx (cache makes this cheap)
    p["max_tokens"] = n_ctx
    res["prompt_plus_max_tokens_over_ctx"] = call_summary(c.chat(p, timeout=600))
    log("overflow max_tokens>ctx", res["prompt_plus_max_tokens_over_ctx"].get("status"))
    # L8: deliberately exceed n_ctx once
    over = int(n_ctx * 1.12)
    text = PARA * (over // unit + 1)
    n_local = len(c.tokens(text) or [])
    p = {"messages": [{"role": "user", "content": text}], "max_tokens": 8, "temperature": 0, "seed": SEED,
         "chat_template_kwargs": NOTHINK}
    r = c.chat(p, timeout=600)
    res["overflow"] = {"local_tokens": n_local, "status": r.status, "elapsed_s": round(r.elapsed, 2),
                       "error": r.error, "body": r.body if not isinstance(r.body, str) else short(r.body, 3000)}
    log("overflow", r.status, short(json.dumps(r.body, ensure_ascii=False), 400))
    # same overflow, streaming
    s = c.stream_chat(dict(p))
    res["overflow_stream"] = {"status": s["status"], "error": short(s["error"], 3000), "chunks": s["chunks"][:3]}
    log("overflow stream", s["status"], short(str(s["error"]), 300))
    return res


def sec_d5(c, out, limit=None, formats=None):
    samples = SAMPLES[:limit] if limit else SAMPLES
    path = os.path.join(out, "d5.json")
    results = []
    if os.path.exists(path):
        try:
            results = json.load(open(path, encoding="utf-8")).get("results", [])
        except Exception:
            results = []
    done = {(r["format"], r["sample"]) for r in results}
    for fmt in formats or editproto.FORMATS:
        for s in samples:
            if (fmt, s["id"]) in done:
                continue
            p = editproto.build_request(fmt, s)
            r = c.chat(p, timeout=420)
            rec = {"format": fmt, "sample": s["id"], "status": r.status, "elapsed_s": round(r.elapsed, 2)}
            if r.ok:
                co, rc, fr, tc = msg_parts(r.body)
                rec.update({"finish_reason": fr, "raw_content": co, "raw_tool_calls": tc,
                            "timings": timings_of(r.body)})
                rec.update(editproto.evaluate(fmt, s, r.body))
            else:
                rec.update({"format_error": f"http {r.status}: {short(json.dumps(r.body, ensure_ascii=False), 500)}"
                            if r.status else r.error, "match": None, "intended": False, "valid": False})
            results.append(rec)
            log("d5", fmt, s["id"], rec.get("status"), rec.get("elapsed_s"), "ferr=", rec.get("format_error"),
                "act=", rec.get("action"), "match=", rec.get("match"), "ok=", rec.get("intended"))
            save(out, "d5", {"n_samples": len(samples), "results": results})
    return {"n_samples": len(samples), "results": results}


def reeval_d5(out):
    """Re-score stored D5 raw outputs with the current samples/evaluator (no model calls)."""
    path = os.path.join(out, "d5.json")
    d = json.load(open(path, encoding="utf-8"))
    by_id = {s["id"]: s for s in SAMPLES}
    for rec in d["results"]:
        if rec.get("status") != 200:
            continue
        body = {"choices": [{"message": {"content": rec.get("raw_content"), "tool_calls": rec.get("raw_tool_calls")},
                             "finish_reason": rec.get("finish_reason")}]}
        for k in ("format_error", "flags", "action", "valid", "match", "intended", "line_number_leak",
                  "validation_errors", "search", "replace"):
            rec.pop(k, None)
        rec.update(editproto.evaluate(rec["format"], by_id[rec["sample"]], body))
    save(out, "d5", d)
    log("d5 re-evaluated", len(d["results"]))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--base-url", default="http://127.0.0.1:8080")
    ap.add_argument("--out", required=True)
    ap.add_argument("--sections", default=",".join(SECTIONS))
    ap.add_argument("--d5-limit", type=int, default=None)
    ap.add_argument("--d5-formats", default=None)
    ap.add_argument("--report-only", action="store_true")
    ap.add_argument("--reeval-d5", action="store_true", help="re-score stored d5.json, then write the report")
    a = ap.parse_args()
    os.makedirs(a.out, exist_ok=True)
    if a.reeval_d5:
        reeval_d5(a.out)
    elif not a.report_only:
        c = Client(a.base_url)
        meta_path = os.path.join(a.out, "meta.json")
        meta = json.load(open(meta_path, encoding="utf-8")) if os.path.exists(meta_path) else {"runs": []}
        run = {"started": time.strftime("%Y-%m-%dT%H:%M:%S%z"), "base_url": a.base_url, "sections": a.sections,
               "section_seconds": {}}
        meta["runs"].append(run)
        n_ctx = 32768
        for sec in a.sections.split(","):
            sec = sec.strip()
            t0 = time.time()
            log("== section", sec)
            try:
                if sec == "props":
                    data = sec_props(c)
                    n_ctx = data["summary"].get("n_ctx") or n_ctx
                elif sec == "l2":
                    data = sec_l2(c)
                elif sec == "thinking":
                    data = sec_thinking(c)
                elif sec == "schema":
                    data = sec_schema(c)
                elif sec == "prefix":
                    data = sec_prefix(c)
                elif sec == "stream":
                    data = sec_stream(c)
                elif sec == "cancel":
                    data = sec_cancel(c)
                elif sec == "overflow":
                    pr = os.path.join(a.out, "props.json")
                    if os.path.exists(pr):
                        n_ctx = json.load(open(pr, encoding="utf-8"))["summary"].get("n_ctx") or n_ctx
                    data = sec_overflow(c, n_ctx)
                elif sec == "d5":
                    fm = a.d5_formats.split(",") if a.d5_formats else None
                    data = sec_d5(c, a.out, a.d5_limit, fm)
                else:
                    log("unknown section", sec)
                    continue
                save(a.out, sec, data)
            except Exception as e:
                log("section failed", sec, e)
                save(a.out, sec + "_error", {"error": str(e), "traceback": traceback.format_exc()})
            run["section_seconds"][sec] = round(time.time() - t0, 1)
            run["finished"] = time.strftime("%Y-%m-%dT%H:%M:%S%z")
            save(a.out, "meta", meta)
    report.write_report(a.out)
    log("report written", os.path.join(a.out, "report.md"))


if __name__ == "__main__":
    main()
