//! Task card (layout segment 4) builder (0004 §4).
//!
//! Built once at step start (or stage entry) and then frozen for the step.

use serde::{Deserialize, Serialize};

use crate::slots::{Priority, Slot, fill};
use crate::text::{CostFn, one_line};

/// Fact kind (0004 §3).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum FactKind {
    Code,
    Assumption,
    User,
    FailureCause,
}

impl FactKind {
    fn label(self) -> &'static str {
        match self {
            FactKind::Code => "code",
            FactKind::Assumption => "assumption",
            FactKind::User => "user",
            FactKind::FailureCause => "failure_cause",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct FactLoc {
    pub file: String,
    pub start: u32,
    pub end: u32,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CardFact {
    /// e.g. `F3`.
    pub id: String,
    pub kind: FactKind,
    pub text: String,
    #[serde(default)]
    pub loc: Option<FactLoc>,
    #[serde(default)]
    pub snippet: Option<String>,
    /// Stale facts are omitted; only their count is shown.
    #[serde(default)]
    pub stale: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CardFailure {
    pub step: u32,
    /// `L0`…
    pub level: String,
    pub what: String,
    pub error: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CardPlanLine {
    pub id: u32,
    /// `pending|running|passed|failed|skipped`.
    pub status: String,
    pub intent: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct CardStep {
    pub id: u32,
    pub intent: String,
    pub files: Vec<String>,
    /// Facts referenced by this step.
    #[serde(default)]
    pub fact_ids: Vec<String>,
}

/// Minimal task-state view needed to build a card.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct TaskCardInput {
    pub goal: String,
    #[serde(default)]
    pub acceptance: Vec<String>,
    /// Stage name (`clarify|locate|execute|…`). `locate` (or no step) uses the locate variant.
    pub stage: String,
    #[serde(default)]
    pub step: Option<CardStep>,
    #[serde(default)]
    pub plan: Vec<CardPlanLine>,
    #[serde(default)]
    pub facts: Vec<CardFact>,
    /// Chronological (oldest first); rendered newest first.
    #[serde(default)]
    pub failures: Vec<CardFailure>,
}

/// A built task card.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct TaskCard {
    pub text: String,
    /// Estimated tokens of `text`.
    pub tokens: usize,
    /// P0 content (goal, acceptance, stage, step) alone exceeded the share cap.
    pub over_share: bool,
    pub stale_facts: usize,
    /// Items omitted for space.
    pub omitted: usize,
}

const ONE_LINE_CHARS: usize = 80;
const PLAN_INTENT_CHARS: usize = 60;

fn loc_text(loc: &Option<FactLoc>) -> String {
    match loc {
        Some(l) => format!(" {}:{}-{}", l.file, l.start, l.end),
        None => String::new(),
    }
}

fn fact_full(f: &CardFact) -> String {
    let mut s = format!(
        "- {} ({}){}：{}",
        f.id,
        f.kind.label(),
        loc_text(&f.loc),
        f.text
    );
    if let Some(snip) = &f.snippet {
        s.push_str("\n  ```\n");
        for l in snip.lines() {
            s.push_str("  ");
            s.push_str(l);
            s.push('\n');
        }
        s.push_str("  ```");
    }
    s
}

fn fact_short(f: &CardFact) -> String {
    format!("- {}{}：{}", f.id, loc_text(&f.loc), f.text)
}

fn fact_one_line(f: &CardFact) -> String {
    format!(
        "- {}{}：{}",
        f.id,
        loc_text(&f.loc),
        one_line(&f.text, ONE_LINE_CHARS)
    )
}

fn failure_full(f: &CardFailure) -> String {
    format!(
        "- 步骤 {} [{}] {}\n  错误：{}",
        f.step, f.level, f.what, f.error
    )
}

fn failure_one_line(f: &CardFailure) -> String {
    format!(
        "- 步骤 {} [{}] {}",
        f.step,
        f.level,
        one_line(&f.what, ONE_LINE_CHARS)
    )
}

struct Section {
    header: Option<String>,
    slots: Vec<Slot>,
}

/// Builds the card within `cap` tokens (normally 15% T).
///
/// Order: goal + acceptance, stage + current step (P0, always complete); plan overview
/// (full → "共 N 步，已完成 M 步"); current-step facts (P2: full → fact + `file:line`);
/// failures newest first, then facts on the step's files, then other non-code facts (P5:
/// full → one line → omitted). Locate variant (stage `locate` or no step): goal, stage and
/// all facts (P2). Stale facts are omitted with a one-line count.
pub fn build_task_card(input: &TaskCardInput, cap: usize, cost: CostFn) -> TaskCard {
    let fresh: Vec<&CardFact> = input.facts.iter().filter(|f| !f.stale).collect();
    let stale_facts = input.facts.len() - fresh.len();
    let mut sections: Vec<Section> = Vec::new();
    let p0 = |s: String| Slot::new(Priority::P0, vec![s], 1);

    let mut goal = format!("## 目标\n{}", input.goal);
    if !input.acceptance.is_empty() {
        goal.push_str("\n## 验收标准");
        for a in &input.acceptance {
            goal.push_str("\n- ");
            goal.push_str(a);
        }
    }
    let mut head = vec![p0(goal), p0(format!("## 当前阶段：{}", input.stage))];

    let locate = input.stage == "locate" || input.step.is_none();
    match (&input.step, locate) {
        (Some(step), false) => {
            let mut s = format!("## 当前步骤 {}\n{}", step.id, step.intent);
            if !step.files.is_empty() {
                s.push_str(&format!("\n文件：{}", step.files.join(", ")));
            }
            head.push(p0(s));
            sections.push(Section {
                header: None,
                slots: head,
            });

            if !input.plan.is_empty() {
                let full = input
                    .plan
                    .iter()
                    .map(|p| {
                        let mark = if p.id == step.id { "→" } else { " " };
                        format!(
                            "{mark} {}. [{}] {}",
                            p.id,
                            p.status,
                            one_line(&p.intent, PLAN_INTENT_CHARS)
                        )
                    })
                    .collect::<Vec<_>>()
                    .join("\n");
                let done = input.plan.iter().filter(|p| p.status == "passed").count();
                let short = format!("共 {} 步，已完成 {done} 步", input.plan.len());
                sections.push(Section {
                    header: Some("## 计划".into()),
                    slots: vec![Slot::new(Priority::P1, vec![full, short], 1)],
                });
            }

            let step_facts: Vec<&CardFact> = step
                .fact_ids
                .iter()
                .filter_map(|id| fresh.iter().copied().find(|f| &f.id == id))
                .collect();
            sections.push(Section {
                header: Some("## 当前步骤引用的事实".into()),
                slots: step_facts
                    .iter()
                    .map(|f| Slot::new(Priority::P2, vec![fact_full(f), fact_short(f)], 1))
                    .collect(),
            });
            sections.push(Section {
                header: Some("## 失败记录（最近的在前）".into()),
                slots: input
                    .failures
                    .iter()
                    .rev()
                    .map(|f| Slot::new(Priority::P5, vec![failure_full(f), failure_one_line(f)], 1))
                    .collect(),
            });
            let not_step = |f: &&&CardFact| !step.fact_ids.contains(&f.id);
            let p5 =
                |f: &&CardFact| Slot::new(Priority::P5, vec![fact_full(f), fact_one_line(f)], 1);
            sections.push(Section {
                header: Some("## 相关事实".into()),
                slots: fresh
                    .iter()
                    .filter(not_step)
                    .filter(|f| {
                        f.kind == FactKind::Code
                            && f.loc.as_ref().is_some_and(|l| step.files.contains(&l.file))
                    })
                    .map(p5)
                    .collect(),
            });
            sections.push(Section {
                header: Some("## 其他事实".into()),
                slots: fresh
                    .iter()
                    .filter(not_step)
                    .filter(|f| f.kind != FactKind::Code)
                    .map(p5)
                    .collect(),
            });
        }
        _ => {
            sections.push(Section {
                header: None,
                slots: head,
            });
            sections.push(Section {
                header: Some("## 已记的事实".into()),
                slots: fresh
                    .iter()
                    .map(|f| Slot::new(Priority::P2, vec![fact_full(f), fact_short(f)], 1))
                    .collect(),
            });
        }
    }
    sections.retain(|s| !s.slots.is_empty());

    let stale_line = format!("（有 {stale_facts} 条事实因文件变化而过期）");
    let total_slots: usize = sections.iter().map(|s| s.slots.len()).sum();
    let omitted_line = |n: usize| format!("（另有 {n} 条内容因篇幅省略）");
    let mut reserve: usize = sections
        .iter()
        .filter_map(|s| s.header.as_ref())
        .map(|h| cost(h) + 1)
        .sum();
    reserve += cost(&omitted_line(total_slots)) + 1;
    if stale_facts > 0 {
        reserve += cost(&stale_line) + 1;
    }

    let flat: Vec<Slot> = sections
        .iter()
        .flat_map(|s| s.slots.iter().cloned())
        .collect();
    let p0_cost: usize = flat
        .iter()
        .filter(|s| s.priority == Priority::P0)
        .map(|s| cost(&s.forms[0]) + s.overhead)
        .sum();
    let avail = cap.saturating_sub(reserve).max(p0_cost);
    let filled = fill(&flat, avail, cost).expect("budget is at least the P0 cost");

    let mut lines: Vec<String> = Vec::new();
    let mut k = 0;
    for s in &sections {
        let chosen: Vec<&str> = s
            .slots
            .iter()
            .enumerate()
            .filter_map(|(j, slot)| filled.choices[k + j].map(|fi| slot.forms[fi].as_str()))
            .collect();
        k += s.slots.len();
        if chosen.is_empty() {
            continue;
        }
        if let Some(h) = &s.header {
            lines.push(h.clone());
        }
        lines.extend(chosen.into_iter().map(str::to_string));
    }
    let omitted = filled.omitted();
    if stale_facts > 0 {
        lines.push(stale_line);
    }
    if omitted > 0 {
        lines.push(omitted_line(omitted));
    }
    let text = lines.join("\n");
    TaskCard {
        tokens: cost(&text),
        over_share: p0_cost + reserve > cap,
        text,
        stale_facts,
        omitted,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn chars(s: &str) -> usize {
        s.chars().count()
    }

    fn fact(id: &str, kind: FactKind, file: &str, stale: bool) -> CardFact {
        CardFact {
            id: id.into(),
            kind,
            text: format!("{id} 的说明文字，比较长的一段描述内容"),
            loc: (kind == FactKind::Code).then(|| FactLoc {
                file: file.into(),
                start: 10,
                end: 20,
            }),
            snippet: (kind == FactKind::Code).then(|| "fn a() {}\nfn b() {}".to_string()),
            stale,
        }
    }

    fn input() -> TaskCardInput {
        TaskCardInput {
            goal: "修复配置解析".into(),
            acceptance: vec!["cargo test 通过".into()],
            stage: "execute".into(),
            step: Some(CardStep {
                id: 1,
                intent: "修改 parse_config".into(),
                files: vec!["src/config.rs".into()],
                fact_ids: vec!["F1".into()],
            }),
            plan: vec![CardPlanLine {
                id: 1,
                status: "running".into(),
                intent: "修改 parse_config".into(),
            }],
            facts: vec![
                fact("F1", FactKind::Code, "src/config.rs", false),
                fact("F2", FactKind::Code, "src/config.rs", false),
                fact("F3", FactKind::Code, "src/other.rs", false),
                fact("F4", FactKind::Assumption, "", false),
                fact("F5", FactKind::Code, "src/config.rs", true),
            ],
            failures: vec![
                CardFailure {
                    step: 1,
                    level: "L0".into(),
                    what: "旧失败".into(),
                    error: "e1".into(),
                },
                CardFailure {
                    step: 1,
                    level: "L0".into(),
                    what: "新失败".into(),
                    error: "e2".into(),
                },
            ],
        }
    }

    fn pos(text: &str, needle: &str) -> usize {
        text.find(needle)
            .unwrap_or_else(|| panic!("missing {needle} in\n{text}"))
    }

    #[test]
    fn full_card_order_and_stale_handling() {
        let card = build_task_card(&input(), 10_000, &chars);
        let t = &card.text;
        let order = [
            "## 目标",
            "## 验收标准",
            "## 当前阶段",
            "## 当前步骤 1",
            "## 计划",
            "- F1 (code)",
            "新失败",
            "旧失败",
            "- F2",
            "- F4",
        ];
        let ps: Vec<usize> = order.iter().map(|n| pos(t, n)).collect();
        assert!(ps.windows(2).all(|w| w[0] < w[1]), "{t}");
        assert!(!t.contains("F3"), "unrelated code fact excluded");
        assert!(!t.contains("F5 "), "stale fact omitted");
        assert!(t.ends_with("（有 1 条事实因文件变化而过期）"));
        assert_eq!(
            (card.stale_facts, card.omitted, card.over_share),
            (1, 0, false)
        );
    }

    #[test]
    fn shrinks_later_p5_first_and_stays_within_cap() {
        let full = build_task_card(&input(), 10_000, &chars);
        for cap in (150..full.tokens).rev().step_by(7) {
            let card = build_task_card(&input(), cap, &chars);
            assert!(card.tokens <= cap, "cap {cap}: {}", card.text);
            assert!(card.text.contains("修复配置解析") && card.text.contains("## 当前步骤 1"));
        }
        let near = build_task_card(&input(), full.tokens - 5, &chars);
        assert!(
            near.text.contains("- F1 (code)"),
            "step fact keeps full form"
        );
        assert!(near.text.contains("→ 1. [running]"), "plan keeps full form");
        let p5_full = near.text.matches("```").count() == 4 && near.text.contains("(assumption)");
        assert!(!p5_full, "some P5 item shrinks");
        assert!(near.text.contains("错误：e2"), "newest failure stays full");

        let tight = build_task_card(&input(), 150, &chars);
        assert!(tight.omitted > 0);
        assert!(tight.text.contains("条内容因篇幅省略"));
    }

    #[test]
    fn p0_always_complete_even_over_share() {
        let mut i = input();
        i.goal = "长".repeat(500);
        let card = build_task_card(&i, 100, &chars);
        assert!(card.over_share);
        assert!(card.text.contains(&"长".repeat(500)));
    }

    #[test]
    fn locate_variant_lists_all_fresh_facts() {
        let mut i = input();
        i.stage = "locate".into();
        i.step = None;
        let card = build_task_card(&i, 10_000, &chars);
        for id in ["F1", "F2", "F3", "F4"] {
            assert!(card.text.contains(&format!("- {id}")), "{id}");
        }
        assert!(!card.text.contains("## 计划") && !card.text.contains("失败"));
        assert!(card.text.contains("## 已记的事实"));
    }
}
