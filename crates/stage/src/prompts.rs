//! Stage prompts (0003 §10): English, fixed structure — one sentence of role and task,
//! 3–6 rules, the allowed actions in order of use, and "one action per reply". The
//! action parameters go into layout segment 3 as a compact listing; the JSON schema
//! itself only constrains decoding and adds no prompt tokens (probe §2).

use cl_model::{ActionDef, ActionSet, ParamDef, ParamType};
use cl_state::Project;

/// The summary stage's single action (optional model call, 0003 §3.7).
pub const SUMMARY_ACTIONS: ActionSet = ActionSet {
    name: "summarize",
    actions: &[ActionDef {
        name: "summary",
        description: "a short explanation for the user",
        params: &[ParamDef::required(
            "text",
            ParamType::String,
            "at most 5 sentences, in the user's language",
        )
        .max_chars(800)],
    }],
    notes: false,
};

/// Segment 1: common rules and the project summary (stable for the whole session).
pub fn common(project: &Project) -> String {
    let argv = |a: &Option<Vec<String>>| match a {
        Some(argv) if !argv.is_empty() => format!("`{}`", argv.join(" ")),
        _ => "not configured".to_owned(),
    };
    let mut text = format!(
        "You are cove-lite, a coding agent working in one repository. A program runs the \
         workflow and asks you one narrow question per turn; you answer with exactly one \
         JSON action. Paths are relative to the workspace root. Tool results may be in \
         Chinese.\nProject checks: build {}; test {}.",
        argv(&project.check_build),
        argv(&project.check_test)
    );
    let conventions = project.conventions.trim();
    if !conventions.is_empty() {
        text.push_str("\nProject conventions: ");
        text.push_str(conventions);
    }
    text
}

pub const CLARIFY: &str = "Stage CLARIFY: turn the user's request into a precise task definition.
Rules:
1. goal: one or two sentences, at most 300 characters.
2. acceptance: up to 5 checkable criteria (tests pass, behaviour X holds).
3. size: \"trivial\" only for a one-file change; then files_hint has at most 1 file.
4. files_hint: existing paths from the repository map; prefix a file that does not exist yet with \"new:\".
5. questions: ask only what you cannot decide yourself (at most 3); otherwise leave it empty.
Action: define.
Reply with exactly one action.";

pub const LOCATE: &str = "Stage LOCATE: find the code the task is about and record facts; change nothing.
Rules:
1. Use the repository map and `search` to pick files, then `read` the relevant line ranges.
2. Record what matters as `notes` on your next action: {\"text\": \"...\", \"file\": \"src/x.rs\", \"start\": 10, \"end\": 14} — file, start and end are separate fields pointing at real lines; at most 3 notes per action. Notes are kept; old read results are hidden later.
3. Do not read the same range twice.
4. When you know where to change the code and have at least one fact, call `done` with the files to change (attach notes to it too).
Actions: search, read, note, done.
Reply with exactly one action.";

pub const EXECUTE: &str = "Stage EXECUTE: make the change the goal asks for.
Rules:
1. Change only code you can see in this conversation with line numbers (target regions, read results, the result of your last change). Never write code you have not seen: if you need a type, function or field definition that is not shown, `read` it first.
2. Prefer `insert_lines` (add lines after line N) and `replace_lines` (replace lines start..end) using the numbers shown; `content` is the new lines without number prefixes. A change shifts the lines below it: the lines above keep their numbers, so change a file from the bottom up (highest line first); `read` again before addressing lines below a change.
3. `edit` replaces a short unique snippet copied exactly from the file (without number prefixes). Change one site at a time. Use `write` only to create a new file. Notes attached to a change are saved only if it is applied.
4. Add `verify` (\"build\" or \"test:<filter>\") to a change to run that check right after it; add `finish: true` when it is the last change of the task.
5. When a change is rejected, the file did not change. When a check fails, fix the reported errors; never repeat an action that failed.
6. Build and test through verify or `step_done`, not shell. Call `step_done` when all changes are made.
Actions: read, search, insert_lines, replace_lines, edit, write, shell, note, step_done.
Reply with exactly one action.";

pub const SUMMARIZE: &str = "Stage SUMMARY: the task is over. Explain to the user in at most 5 sentences what was changed and what the checks showed, in the language of the user's request. Do not invent changes that are not in the checklist.
Action: summary.
Reply with exactly one action.";

/// Segment 3: the stage's actions with their parameters (`*` = required).
pub fn schema_text(actions: &ActionSet) -> String {
    let mut text = String::from("Actions, as one JSON object {\"action\": name, ...parameters} (* = required):\n");
    text.push_str(&actions.describe());
    if actions.notes {
        text.push_str(
            "Every action may also carry reason (short) and notes: [{text*, file, start, end}] (max 3).",
        );
    } else {
        text.push_str("Every action may also carry reason (short).");
    }
    text
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn prompts_stay_short() {
        // ~4 characters per token; 0003 §10 caps a stage prompt at ~600 tokens.
        for prompt in [CLARIFY, LOCATE, EXECUTE, SUMMARIZE] {
            assert!(prompt.len() < 1600, "{} chars", prompt.len());
            assert!(prompt.contains("exactly one action"));
        }
        let text = schema_text(&cl_model::EXECUTE_ACTIONS);
        assert!(text.contains("edit(path*, search*, replace*"));
        assert!(text.len() + EXECUTE.len() < 2400);
    }

    #[test]
    fn note_location_is_inferred_from_text() {
        use crate::engine::infer_loc;
        let read = ("src/lib.rs".to_owned(), 4, 103);
        assert_eq!(
            infer_loc("uses 1..n (file: src/lib.rs, start: 6, end: 7)", None),
            Some(("src/lib.rs".into(), 6, 7))
        );
        assert_eq!(infer_loc("bug at src/a.rs:12-14", None), Some(("src/a.rs".into(), 12, 14)));
        assert_eq!(infer_loc("loop on lines 6-7", Some(&read)), Some(("src/lib.rs".into(), 6, 7)));
        assert_eq!(infer_loc("excludes n", Some(&read)), Some(("src/lib.rs".into(), 4, 103)));
        assert_eq!(infer_loc("excludes n", None), None);
    }

    #[test]
    fn note_without_start_does_not_span_from_line_one() {
        use crate::engine::infer_start;
        let read = Some((40, 60));
        // Seen in eval: {"file": ..., "end": 100} without start used to become 1-100.
        assert_eq!(
            infer_start("fn f at line 75-100 in src/lib.rs", "src/lib.rs", Some(100), None),
            (75, 100)
        );
        // 1. Line numbers in the text win over the read range, also without a path.
        assert_eq!(infer_start("loop on lines 45-50", "src/lib.rs", Some(50), read), (45, 50));
        assert_eq!(infer_start("loop on lines 45-50", "src/lib.rs", None, read), (45, 50));
        assert_eq!(infer_start("see src/lib.rs:44", "src/lib.rs", None, read), (44, 44));
        // ...unless they are about another file or past `end`.
        assert_eq!(infer_start("like src/b.rs:3-4", "src/lib.rs", Some(55), read), (40, 55));
        assert_eq!(infer_start("lines 58-59", "src/lib.rs", Some(55), read), (40, 55));
        // 2. The latest read of the same file, when it contains `end`.
        assert_eq!(infer_start("struct here", "src/lib.rs", Some(55), read), (40, 55));
        assert_eq!(infer_start("struct here", "src/lib.rs", None, read), (40, 60));
        // 3. `end` alone; never line 1.
        assert_eq!(infer_start("struct here", "src/lib.rs", Some(186), read), (186, 186));
        assert_eq!(infer_start("struct here", "src/other.rs", Some(9), None), (9, 9));
    }

    #[test]
    fn duplicate_note_needs_same_file_overlap_and_containing_text() {
        use crate::engine::same_note;
        let a = ("src/lib.rs", 10, 20, "parse() splits on commas");
        assert!(same_note(a, ("src/lib.rs", 15, 30, "parse() splits on  Commas")));
        assert!(same_note(a, ("./src/lib.rs", 20, 20, "parse() splits on commas, not tabs")));
        assert!(!same_note(a, ("src/lib.rs", 21, 30, "parse() splits on commas")));
        assert!(!same_note(a, ("src/main.rs", 10, 20, "parse() splits on commas")));
        assert!(!same_note(a, ("src/lib.rs", 10, 20, "parse() returns a Vec")));
    }
}
