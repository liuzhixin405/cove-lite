"""Real MVP stage prompts and action schemas (0003 §2/§3, 0005 §1, 0006 §4)."""
import copy

COMMON_RULES = """You are cove-lite, a coding agent working inside one local repository.
Rules:
- Reply with exactly ONE action per turn. Never invent file contents you have not read.
- Paths are workspace-relative and use forward slashes; never leave the workspace.
- Keep `reason` short (<= 200 chars). Use the optional `notes` array (max 3) to record key facts
  you learned (text <= 300 chars, with file and line range when known) instead of spending a turn on `note`.
- Read before you edit: an edit's `search` text must come from code you have seen in this step.
"""

PROJECT_SUMMARY = """Project conventions:
- Language: Rust (edition 2021), workspace with crates `cove-core`, `cove-cli`.
- Build check: `cargo build --workspace`; test check: `cargo test -p <crate> <filter>`.
- Style: rustfmt defaults, 4-space indent, errors via `anyhow::Result`, no `unwrap()` in library code.
- Config lives in `crates/cove-core/src/config.rs`; CLI entry in `crates/cove-cli/src/main.rs`.
"""

LOCATE_PROMPT = """Stage: LOCATE. Goal: find the files and line ranges relevant to the task card.
Actions:
- search {pattern (regex), path?, glob?, files_only?}: grep the repo. Start from the repo map, then search.
- read {path, start?, lines?}: read a line range (default 100 lines).
- note {text, file?, start?, end?}: record one fact (prefer `notes` on another action).
- done {files: [paths], notes?}: finish locating; list candidate files to change.
Order: repo map -> search -> read the exact region. Call done as soon as the files to change are known.
"""

EXECUTE_PROMPT = """Stage: EXECUTE the current step of the task card.
Actions:
- read {path, start?, lines?} / search {pattern, path?, glob?, files_only?}: look at code.
- edit {path, search, replace, all?, verify?, finish?}: replace the exact text `search` (copied verbatim
  from code you have read, unique in the file, include 2-3 lines of context) with `replace`.
- write {path, content, verify?, finish?}: create a NEW file only.
- shell {command, timeout?}: run a restricted command.
- note {text, file?, start?, end?}: record a fact.
- step_done {check?}: declare the step complete.
`verify` = "build" or "test:<filter>": run that check right after the change is applied.
`finish` = true (only with verify): this is the last change of the step; the step ends if the check passes.
"""

NOTE_ITEM = {
    "type": "object",
    "properties": {
        "text": {"type": "string", "maxLength": 300},
        "file": {"type": "string"},
        "start": {"type": "integer", "minimum": 1},
        "end": {"type": "integer", "minimum": 1},
    },
    "required": ["text"],
    "additionalProperties": False,
}

NOTES = {"type": "array", "items": NOTE_ITEM, "maxItems": 3}
REASON = {"type": "string", "maxLength": 200}
VERIFY = {"type": "string", "pattern": "^(build|test:[^\\n]+)$"}

PARAMS = {
    "pattern": {"type": "string"},
    "path": {"type": "string"},
    "glob": {"type": "string"},
    "files_only": {"type": "boolean"},
    "start": {"type": "integer", "minimum": 1},
    "lines": {"type": "integer", "minimum": 1},
    "text": {"type": "string", "maxLength": 300},
    "file": {"type": "string"},
    "end": {"type": "integer", "minimum": 1},
    "files": {"type": "array", "items": {"type": "string"}},
    "search": {"type": "string"},
    "replace": {"type": "string"},
    "all": {"type": "boolean"},
    "verify": VERIFY,
    "finish": {"type": "boolean"},
    "content": {"type": "string"},
    "command": {"type": "string"},
    "timeout": {"type": "integer", "minimum": 1, "maximum": 600},
    "check": VERIFY,
}

ACTION_PARAMS = {
    "locate": {
        "search": (["pattern"], ["path", "glob", "files_only"]),
        "read": (["path"], ["start", "lines"]),
        "note": (["text"], ["file", "start", "end"]),
        "done": (["files"], []),
    },
    "execute": {
        "read": (["path"], ["start", "lines"]),
        "search": (["pattern"], ["path", "glob", "files_only"]),
        "edit": (["path", "search", "replace"], ["all", "verify", "finish"]),
        "write": (["path", "content"], ["verify", "finish"]),
        "shell": (["command"], ["timeout"]),
        "note": (["text"], ["file", "start", "end"]),
        "step_done": ([], ["check"]),
    },
}


def flat_schema(stage):
    acts = ACTION_PARAMS[stage]
    props = {"action": {"type": "string", "enum": list(acts.keys())}, "reason": REASON, "notes": NOTES}
    for req, opt in acts.values():
        for p in req + opt:
            props.setdefault(p, copy.deepcopy(PARAMS[p]))
    return {"type": "object", "properties": props, "required": ["action"], "additionalProperties": False}


def oneof_schema(stage):
    variants = []
    for name, (req, opt) in ACTION_PARAMS[stage].items():
        props = {"action": {"const": name}, "reason": REASON, "notes": NOTES}
        for p in req + opt:
            props[p] = copy.deepcopy(PARAMS[p])
        variants.append({"type": "object", "properties": props, "required": ["action"] + req,
                         "additionalProperties": False})
    return {"oneOf": variants}


def tools_for(stage):
    tools = []
    for name, (req, opt) in ACTION_PARAMS[stage].items():
        props = {"reason": REASON, "notes": NOTES}
        for p in req + opt:
            props[p] = copy.deepcopy(PARAMS[p])
        tools.append({"type": "function", "function": {
            "name": name, "description": f"{name} action",
            "parameters": {"type": "object", "properties": props, "required": req}}})
    return tools


def validate(stage, obj):
    """Program-side second validation (0006 §4). Returns list of error strings."""
    errs = []
    if not isinstance(obj, dict):
        return ["not an object"]
    acts = ACTION_PARAMS[stage]
    a = obj.get("action")
    if a not in acts:
        return [f"unknown action {a!r}"]
    req, opt = acts[a]
    allowed = set(req) | set(opt) | {"action", "reason", "notes"}
    for r in req:
        if r not in obj:
            errs.append(f"missing {r}")
    extra = [k for k in obj if k not in allowed]
    if extra:
        errs.append(f"params not belonging to {a}: {extra}")
    for k, v in obj.items():
        spec = PARAMS.get(k) or {"reason": REASON, "notes": NOTES}.get(k)
        if spec is None:
            continue
        t = spec.get("type")
        ok = {"string": isinstance(v, str), "integer": isinstance(v, int) and not isinstance(v, bool),
              "boolean": isinstance(v, bool), "array": isinstance(v, list)}.get(t, True)
        if not ok:
            errs.append(f"{k} wrong type")
        if k in ("verify", "check") and isinstance(v, str):
            import re
            if not re.match(r"^(build|test:[^\n]+)$", v):
                errs.append(f"{k} bad value {v!r}")
        if k == "reason" and isinstance(v, str) and len(v) > 200:
            errs.append("reason too long")
        if k == "notes" and isinstance(v, list):
            if len(v) > 3:
                errs.append("too many notes")
            for n in v:
                if not isinstance(n, dict) or "text" not in n:
                    errs.append("bad note")
    if a == "edit" and obj.get("finish") and "verify" not in obj:
        errs.append("finish without verify")
    return errs


STAGE_PROMPT = {"locate": LOCATE_PROMPT, "execute": EXECUTE_PROMPT}
