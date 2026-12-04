"""D5 edit-protocol comparison: request building, reply parsing, SEARCH matching (0005 §5)."""
import json
import re

from stages import COMMON_RULES, PROJECT_SUMMARY, EXECUTE_PROMPT, flat_schema, oneof_schema, tools_for, validate

FORMATS = ["flat_schema", "oneof_schema", "tools", "hybrid"]

FMT_INSTR = {
    "flat_schema": "Output format: a single JSON object (the action). Code goes inside JSON strings with proper escaping.",
    "oneof_schema": "Output format: a single JSON object (the action). Code goes inside JSON strings with proper escaping.",
    "tools": "Output format: call exactly one tool (the action).",
    "hybrid": """Output format: line 1 is a one-line JSON header with the action name and its non-code params,
e.g. {"action":"edit","path":"src/a.rs","verify":"build"}. For `edit`, the header is followed by:
<<<<<<< SEARCH
exact lines copied from the file
=======
the new lines
>>>>>>> REPLACE
For `write`, the header is followed by a ``` fenced block with the full file content.
Code in the body is raw text: no JSON escaping. Other actions: only the JSON line. Output nothing else.""",
}


def system_prompt(fmt):
    return COMMON_RULES + PROJECT_SUMMARY + EXECUTE_PROMPT + FMT_INSTR[fmt]


def render_read(path, content):
    lines = content.replace("\r\n", "\n").split("\n")
    if lines and lines[-1] == "":
        lines = lines[:-1]
    body = "\n".join(f"{i + 1}: {l}" for i, l in enumerate(lines))
    return f"{path}  lines 1-{len(lines)} of {len(lines)}\n{body}"


def user_prompt(sample):
    return (f"Task card\nGoal: {sample['request']}\nCurrent step: make this change in `{sample['path']}`.\n\n"
            f"Observation (read):\n{render_read(sample['path'], sample['content'])}\n\n"
            "Instruction: the file has been read (line numbers are NOT part of the file). "
            "Make the change now with ONE `edit` action. Do not add verify.")


def build_request(fmt, sample):
    msgs = [{"role": "system", "content": system_prompt(fmt)}, {"role": "user", "content": user_prompt(sample)}]
    p = {"messages": msgs, "temperature": 0.2, "seed": 1234, "max_tokens": 1200,
         "chat_template_kwargs": {"enable_thinking": False}}
    if fmt == "flat_schema":
        p["response_format"] = {"type": "json_schema", "json_schema": {"name": "action", "strict": True,
                                                                        "schema": flat_schema("execute")}}
    elif fmt == "oneof_schema":
        p["response_format"] = {"type": "json_schema", "json_schema": {"name": "action", "strict": True,
                                                                        "schema": oneof_schema("execute")}}
    elif fmt == "tools":
        p["tools"] = tools_for("execute")
        p["tool_choice"] = "required"
    return p


MARK_S = re.compile(r"^<{5,9} ?SEARCH\s*$")
MARK_M = re.compile(r"^={5,9}\s*$")
MARK_R = re.compile(r"^>{5,9} ?REPLACE\s*$")


def parse_hybrid(text):
    """Return (action_obj or None, error or None, flags)."""
    flags = []
    if text is None:
        return None, "empty", flags
    lines = text.replace("\r\n", "\n").split("\n")
    hdr = None
    hi = None
    for i, l in enumerate(lines):
        s = l.strip()
        if s.startswith("```") and hdr is None:
            continue
        if s.startswith("{"):
            try:
                hdr = json.loads(s)
                hi = i
            except Exception as e:
                return None, f"header json error: {e}", flags
            break
        if s:
            flags.append("text_before_header")
    if hdr is None or not isinstance(hdr, dict):
        return None, "no json header line", flags
    if hdr.get("action") != "edit":
        return hdr, None, flags
    rest = lines[hi + 1:]
    si = mi = ri = None
    for j, l in enumerate(rest):
        if si is None and MARK_S.match(l):
            si = j
        elif si is not None and mi is None and MARK_M.match(l):
            mi = j
        elif mi is not None and ri is None and MARK_R.match(l):
            ri = j
            break
    if si is None or mi is None or ri is None:
        if "search" in hdr and "replace" in hdr:
            flags.append("code_in_header")
            return hdr, None, flags
        return None, "missing SEARCH/REPLACE markers", flags
    obj = dict(hdr)
    obj["search"] = "\n".join(rest[si + 1:mi])
    obj["replace"] = "\n".join(rest[mi + 1:ri])
    return obj, None, flags


def parse_reply(fmt, body):
    """Return (action_obj, format_error, flags)."""
    try:
        ch = body["choices"][0]
        m = ch["message"]
    except Exception:
        return None, "no choices", []
    if fmt == "tools":
        tcs = m.get("tool_calls") or []
        if not tcs:
            return None, "no tool_calls", []
        f = tcs[0].get("function", {})
        try:
            args = f.get("arguments")
            args = json.loads(args) if isinstance(args, str) else (args or {})
        except Exception as e:
            return None, f"tool arguments json error: {e}", []
        obj = {"action": f.get("name")}
        obj.update(args)
        return obj, None, (["multiple_tool_calls"] if len(tcs) > 1 else [])
    text = m.get("content")
    if fmt == "hybrid":
        return parse_hybrid(text)
    try:
        return json.loads(text), None, []
    except Exception as e:
        return None, f"json error: {e}", []


def _norm_line(l):
    return re.sub(r"\s+", " ", l.strip())


def find_match(content, search):
    """0005 §5 matching. Returns (kind, start_line, end_line) in LF-normalised content, kind in
    exact|whitespace|ambiguous|none|empty."""
    text = content.replace("\r\n", "\n")
    s = search.replace("\r\n", "\n")
    if not s.strip():
        return "empty", None, None
    n = text.count(s)
    if n == 1:
        return "exact", None, None
    if n > 1:
        return "ambiguous", None, None
    flines = text.split("\n")
    slines = s.split("\n")
    while slines and not slines[-1].strip():
        slines.pop()
    while slines and not slines[0].strip():
        slines.pop(0)
    ns = [_norm_line(l) for l in slines]
    nf = [_norm_line(l) for l in flines]
    hits = [i for i in range(len(nf) - len(ns) + 1) if nf[i:i + len(ns)] == ns]
    if len(hits) == 1:
        return "whitespace", hits[0], hits[0] + len(ns)
    if len(hits) > 1:
        return "ambiguous", None, None
    return "none", None, None


def apply_edit(content, search, replace):
    kind, a, b = find_match(content, search)
    text = content.replace("\r\n", "\n")
    if kind == "exact":
        return kind, text.replace(search.replace("\r\n", "\n"), replace.replace("\r\n", "\n"), 1)
    if kind == "whitespace":
        lines = text.split("\n")
        return kind, "\n".join(lines[:a] + replace.replace("\r\n", "\n").split("\n") + lines[b:])
    return kind, None


def _ws(s):
    return re.sub(r"\s+", " ", s).strip()


def intended(result, sample):
    """Each `expect` item is a string or a list of acceptable alternative strings."""
    if result is None:
        return False
    r = _ws(result)

    def has(e):
        alts = e if isinstance(e, (list, tuple)) else [e]
        return any(_ws(a) in r for a in alts)

    return all(has(e) for e in sample["expect"]) and not any(_ws(f) in r for f in sample["forbid"])


def evaluate(fmt, sample, body):
    obj, ferr, flags = parse_reply(fmt, body)
    rec = {"format_error": ferr, "flags": flags, "action": None, "valid": False, "match": None,
           "intended": False, "line_number_leak": False}
    if obj is None:
        return rec
    rec["action"] = obj.get("action")
    rec["validation_errors"] = validate("execute", obj)
    rec["valid"] = not rec["validation_errors"]
    if obj.get("action") != "edit" or not isinstance(obj.get("search"), str) or not isinstance(obj.get("replace"), str):
        return rec
    s = obj["search"]
    rec["line_number_leak"] = bool(re.match(r"^\s*\d+: ", s))
    kind, res = apply_edit(sample["content"], s, obj["replace"])
    rec["match"] = kind
    rec["intended"] = intended(res, sample)
    rec["search"] = s
    rec["replace"] = obj["replace"]
    return rec
