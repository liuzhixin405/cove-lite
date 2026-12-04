//! Six-segment context layout, step-scoped context and observation masking (0002 §3, §4, §5).
//!
//! Segments: 1 common rules + project summary, 2 stage prompt, 3 action schema (rendered
//! together as one system message, in that order), 4 task card (user, frozen within the
//! step), 5 append-only step log (one message per entry), 6 trailing instruction (user,
//! replaced on every call).

use serde::{Deserialize, Serialize};

use crate::formula::Budget;
use crate::slots::{Priority, Slot, TaskTooLarge, fill};
use crate::text::CostFn;

/// Estimated per-message framing tokens charged during slot filling (role markers etc.).
pub const MESSAGE_OVERHEAD_TOKENS: usize = 8;
/// Separator between segments 1, 2 and 3 inside the system message.
pub const SYSTEM_SEPARATOR: &str = "\n\n";

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Role {
    System,
    User,
    Assistant,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Message {
    pub role: Role,
    pub content: String,
}

impl Message {
    pub fn new(role: Role, content: impl Into<String>) -> Self {
        Self {
            role,
            content: content.into(),
        }
    }
}

/// Deterministic plain rendering used for prefix checks and estimates
/// (`<|role|>\ncontent\n` per message). The real chat template is applied by the server.
pub fn render_plain(messages: &[Message]) -> String {
    let mut out = String::new();
    for m in messages {
        let role = match m.role {
            Role::System => "system",
            Role::User => "user",
            Role::Assistant => "assistant",
        };
        out.push_str("<|");
        out.push_str(role);
        out.push_str("|>\n");
        out.push_str(&m.content);
        out.push('\n');
    }
    out
}

/// Segments 1–3.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct FixedPrefix {
    /// Segment 1: common role rules + project conventions summary (session-stable).
    pub common: String,
    /// Segment 2: current stage prompt.
    pub stage_prompt: String,
    /// Segment 3: current stage action/tool definitions.
    pub schema: String,
}

impl FixedPrefix {
    /// The system message content: `common`, `stage_prompt`, `schema` joined by a blank line.
    pub fn system_text(&self) -> String {
        [
            self.common.as_str(),
            self.stage_prompt.as_str(),
            self.schema.as_str(),
        ]
        .join(SYSTEM_SEPARATOR)
    }
}

/// Kind of a segment-5 entry.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum EntryKind {
    /// Model action (assistant message).
    Action,
    /// Tool observation (user message); subject to masking.
    Observation,
    /// Fact recorded within the step via `notes`/`note`.
    Note,
    /// Verification feedback / failure record produced within the step.
    Feedback,
    /// Program-injected context (repo map in locate, target code regions in execute).
    Context,
}

/// A tool observation to append to the step log.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ObservationInput {
    /// Action number used in mask lines ("第 N 次动作").
    pub action_no: u32,
    /// Short action description, e.g. `read src/budget.rs:120-220`.
    pub desc: String,
    /// Observation text (already truncated to L by the tool).
    pub text: String,
    /// Optional shorter form used under budget pressure.
    pub short: Option<String>,
    /// Where the raw output is stored, e.g. `outputs/41.txt`.
    pub output_ref: Option<String>,
}

/// A segment-5 entry.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct LogEntry {
    pub kind: EntryKind,
    /// Current text of the entry.
    pub text: String,
    /// Shorter forms not yet applied (most to least complete).
    shorter: Vec<String>,
    /// Observation metadata.
    action_no: Option<u32>,
    desc: String,
    output_ref: Option<String>,
    fact_ids: Vec<String>,
    masked: bool,
}

impl LogEntry {
    fn new(kind: EntryKind, text: String) -> Self {
        Self {
            kind,
            text,
            shorter: Vec::new(),
            action_no: None,
            desc: String::new(),
            output_ref: None,
            fact_ids: Vec::new(),
            masked: false,
        }
    }

    /// Whether this observation has been replaced by its one-line mask note.
    pub fn is_masked(&self) -> bool {
        self.masked
    }

    fn is_raw_observation(&self) -> bool {
        self.kind == EntryKind::Observation && !self.masked
    }

    fn role(&self) -> Role {
        if self.kind == EntryKind::Action {
            Role::Assistant
        } else {
            Role::User
        }
    }

    /// One-line mask note, e.g.
    /// `[第 3 次动作 read src/a.rs:1-9 的结果已省略；要点已记为事实 F4、F5；原文 outputs/41.txt]`.
    pub fn mask_line(&self) -> String {
        let mut s = format!(
            "[第 {} 次动作 {} 的结果已省略",
            self.action_no.unwrap_or(0),
            self.desc
        );
        if !self.fact_ids.is_empty() {
            s.push_str("；要点已记为事实 ");
            s.push_str(&self.fact_ids.join("、"));
        }
        if let Some(r) = &self.output_ref {
            s.push_str("；原文 ");
            s.push_str(r);
        }
        s.push(']');
        s
    }

    fn mask(&mut self) {
        self.text = self.mask_line();
        self.shorter.clear();
        self.masked = true;
    }
}

/// Why masking was refused.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum MaskError {
    /// Task state with the recorded facts has not been persisted yet (0002 §5).
    FactsNotPersisted,
}

impl std::fmt::Display for MaskError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("masking requires the task state (facts) to be persisted first")
    }
}

impl std::error::Error for MaskError {}

/// Non-fatal findings from [`StepContext::assemble`].
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum Diagnostic {
    /// Segments 1–3 exceed 12% T.
    FixedPrefixOverShare { tokens: usize, cap: usize },
    /// Task card exceeds 15% T.
    TaskCardOverShare { tokens: usize, cap: usize },
    /// Instruction exceeds 5% T.
    InstructionOverShare { tokens: usize, cap: usize },
    /// Earlier step-log entries were shortened/masked/dropped to fit T; the KV cache from
    /// the first rewritten entry onward is invalidated.
    LogRewritten {
        shortened: usize,
        masked: usize,
        dropped: usize,
    },
}

/// One assembled call.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Assembly {
    pub messages: Vec<Message>,
    /// Number of leading messages that are segments 1–5 (the cache-stable part).
    pub prefix_messages: usize,
    /// Estimated input tokens (sum of slot costs incl. framing).
    pub estimated_tokens: usize,
    pub diagnostics: Vec<Diagnostic>,
}

/// Context for one step. Segment 4 is fixed at construction; segment 5 only grows
/// (except masking/shortening of observations); segment 6 is replaced freely.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct StepContext {
    fixed: FixedPrefix,
    task_card: String,
    log: Vec<LogEntry>,
    instruction: String,
}

impl StepContext {
    /// Starts a step: the task card is frozen for the step's lifetime.
    pub fn new(fixed: FixedPrefix, task_card: impl Into<String>) -> Self {
        Self {
            fixed,
            task_card: task_card.into(),
            log: Vec::new(),
            instruction: String::new(),
        }
    }

    pub fn fixed(&self) -> &FixedPrefix {
        &self.fixed
    }

    /// Segment 4 (read-only).
    pub fn task_card(&self) -> &str {
        &self.task_card
    }

    /// Segment 5 (read-only view).
    pub fn log(&self) -> &[LogEntry] {
        &self.log
    }

    /// Segment 6.
    pub fn instruction(&self) -> &str {
        &self.instruction
    }

    /// Replaces segment 6.
    pub fn set_instruction(&mut self, text: impl Into<String>) {
        self.instruction = text.into();
    }

    /// Appends program-injected context (repo map / target code); `shorter` are fallback forms.
    pub fn push_context(&mut self, text: impl Into<String>, shorter: Vec<String>) {
        let mut e = LogEntry::new(EntryKind::Context, text.into());
        e.shorter = shorter;
        self.log.push(e);
    }

    /// Appends the model's action (assistant message).
    pub fn push_action(&mut self, text: impl Into<String>) {
        self.log.push(LogEntry::new(EntryKind::Action, text.into()));
    }

    /// Appends a tool observation.
    pub fn push_observation(&mut self, obs: ObservationInput) {
        let mut e = LogEntry::new(EntryKind::Observation, obs.text);
        e.shorter = obs.short.into_iter().collect();
        e.action_no = Some(obs.action_no);
        e.desc = obs.desc;
        e.output_ref = obs.output_ref;
        self.log.push(e);
    }

    /// Appends a note (fact recorded within the step).
    pub fn push_note(&mut self, text: impl Into<String>) {
        self.log.push(LogEntry::new(EntryKind::Note, text.into()));
    }

    /// Appends verification feedback / a failure record.
    pub fn push_feedback(&mut self, text: impl Into<String>) {
        self.log
            .push(LogEntry::new(EntryKind::Feedback, text.into()));
    }

    /// Associates fact ids with an observation (shown in its mask line). Doesn't change any
    /// rendered text.
    pub fn record_facts(&mut self, action_no: u32, ids: &[String]) {
        for e in self
            .log
            .iter_mut()
            .filter(|e| e.kind == EntryKind::Observation && e.action_no == Some(action_no))
        {
            for id in ids {
                if !e.fact_ids.contains(id) {
                    e.fact_ids.push(id.clone());
                }
            }
        }
    }

    /// Action numbers the next [`mask_batch`](Self::mask_batch) would mask: the oldest raw
    /// observations beyond the last `keep`, in whole batches of `batch`. Lets the caller
    /// remind the model to record facts first (0002 D3).
    pub fn mask_candidates(&self, keep: usize, batch: usize) -> Vec<u32> {
        self.mask_indices(keep, batch)
            .into_iter()
            .filter_map(|i| self.log[i].action_no)
            .collect()
    }

    fn mask_indices(&self, keep: usize, batch: usize) -> Vec<usize> {
        let raw: Vec<usize> = (0..self.log.len())
            .filter(|&i| self.log[i].is_raw_observation())
            .collect();
        let excess = raw.len().saturating_sub(keep);
        let n = if batch == 0 {
            excess
        } else {
            excess - excess % batch
        };
        raw[..n].to_vec()
    }

    /// Masks the oldest raw observations in whole batches. Only allowed after the task state
    /// (facts) has been persisted. Never touches segments 1–4. Returns masked action numbers.
    pub fn mask_batch(
        &mut self,
        keep: usize,
        batch: usize,
        facts_persisted: bool,
    ) -> Result<Vec<u32>, MaskError> {
        if !facts_persisted {
            return Err(MaskError::FactsNotPersisted);
        }
        let idx = self.mask_indices(keep, batch);
        let mut done = Vec::with_capacity(idx.len());
        for i in idx {
            self.log[i].mask();
            done.extend(self.log[i].action_no);
        }
        Ok(done)
    }

    /// Ordered messages: system (1–3), user task card (4), one message per log entry (5),
    /// and the instruction (6) if non-empty.
    pub fn messages(&self) -> Vec<Message> {
        let mut out = Vec::with_capacity(self.log.len() + 3);
        out.push(Message::new(Role::System, self.fixed.system_text()));
        out.push(Message::new(Role::User, self.task_card.clone()));
        out.extend(
            self.log
                .iter()
                .map(|e| Message::new(e.role(), e.text.clone())),
        );
        if !self.instruction.is_empty() {
            out.push(Message::new(Role::User, self.instruction.clone()));
        }
        out
    }

    /// Number of leading messages covering segments 1–5.
    pub fn prefix_messages(&self) -> usize {
        2 + self.log.len()
    }

    /// Fits the context into T using the slot table and returns the messages.
    ///
    /// P0: segments 1–3, task card, instruction, actions/notes/feedback and already masked
    /// lines. P1: latest raw observation. P3: injected context. P4: earlier raw observations
    /// (newest first; full → short → mask line). Any degradation is applied permanently to
    /// the log so later calls in the step keep a stable prefix.
    pub fn assemble(&mut self, budget: &Budget, cost: CostFn) -> Result<Assembly, TaskTooLarge> {
        let system = self.fixed.system_text();
        let oh = MESSAGE_OVERHEAD_TOKENS;
        let latest_raw = self.log.iter().rposition(LogEntry::is_raw_observation);

        let mut slots = vec![
            Slot::new(Priority::P0, vec![system.clone()], oh),
            Slot::new(Priority::P0, vec![self.task_card.clone()], oh),
        ];
        if !self.instruction.is_empty() {
            slots.push(Slot::new(Priority::P0, vec![self.instruction.clone()], oh));
        }
        let first_log_slot = slots.len();
        // Within P4 the fill order is input order, so push log slots newest-first.
        let mut order: Vec<usize> = (0..self.log.len()).collect();
        order.reverse();
        for &i in &order {
            let e = &self.log[i];
            let mut forms = vec![e.text.clone()];
            forms.extend(e.shorter.iter().cloned());
            let prio = match e.kind {
                EntryKind::Observation if !e.masked => {
                    if Some(i) == latest_raw {
                        Priority::P1
                    } else {
                        forms.push(e.mask_line());
                        Priority::P4
                    }
                }
                EntryKind::Context => Priority::P3,
                _ => Priority::P0,
            };
            if prio == Priority::P0 {
                forms.truncate(1);
            }
            slots.push(Slot::new(prio, forms, oh));
        }

        let filled = fill(&slots, budget.target, cost)?;

        let (mut shortened, mut masked, mut dropped) = (0, 0, 0);
        let mut drop = vec![false; self.log.len()];
        for (k, &i) in order.iter().enumerate() {
            let slot = &slots[first_log_slot + k];
            match filled.choices[first_log_slot + k] {
                Some(0) => {}
                Some(fi) => {
                    let e = &mut self.log[i];
                    if e.kind == EntryKind::Observation
                        && fi == slot.forms.len() - 1
                        && slot.priority == Priority::P4
                    {
                        e.mask();
                        masked += 1;
                    } else {
                        e.text = slot.forms[fi].clone();
                        e.shorter.drain(..fi.min(e.shorter.len()));
                        shortened += 1;
                    }
                }
                None => {
                    drop[i] = true;
                    dropped += 1;
                }
            }
        }
        if dropped > 0 {
            let mut it = drop.into_iter();
            self.log.retain(|_| !it.next().unwrap_or(false));
        }

        let mut diagnostics = Vec::new();
        let share = |tokens: usize, cap: usize| (tokens > cap).then_some((tokens, cap));
        if let Some((tokens, cap)) = share(cost(&system) + oh, budget.fixed_prefix_cap()) {
            diagnostics.push(Diagnostic::FixedPrefixOverShare { tokens, cap });
        }
        if let Some((tokens, cap)) = share(cost(&self.task_card) + oh, budget.task_card_cap()) {
            diagnostics.push(Diagnostic::TaskCardOverShare { tokens, cap });
        }
        if !self.instruction.is_empty()
            && let Some((tokens, cap)) =
                share(cost(&self.instruction) + oh, budget.instruction_cap())
        {
            diagnostics.push(Diagnostic::InstructionOverShare { tokens, cap });
        }
        if shortened + masked + dropped > 0 {
            diagnostics.push(Diagnostic::LogRewritten {
                shortened,
                masked,
                dropped,
            });
        }

        Ok(Assembly {
            messages: self.messages(),
            prefix_messages: self.prefix_messages(),
            estimated_tokens: filled.used,
            diagnostics,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::formula::BudgetParams;

    fn chars(s: &str) -> usize {
        s.chars().count()
    }

    fn ctx() -> StepContext {
        StepContext::new(
            FixedPrefix {
                common: "通用规则 + 项目约定".into(),
                stage_prompt: "执行阶段提示".into(),
                schema: "{\"action\":...}".into(),
            },
            "## 目标\n修复 bug",
        )
    }

    fn obs(n: u32, text: &str) -> ObservationInput {
        ObservationInput {
            action_no: n,
            desc: format!("read src/a.rs:{n}-{}", n + 9),
            text: text.into(),
            short: None,
            output_ref: Some(format!("outputs/{n}.txt")),
        }
    }

    fn prefix_text(c: &StepContext) -> String {
        render_plain(&c.messages()[..c.prefix_messages()])
    }

    fn head_segments(c: &StepContext) -> (String, String) {
        (c.fixed().system_text(), c.task_card().to_string())
    }

    #[test]
    fn segments_1_to_5_are_a_prefix_across_calls_in_a_step() {
        let budget = Budget::new(32_000, &BudgetParams::default());
        let mut c = ctx();
        c.set_instruction("请定位问题");
        let mut prev = prefix_text(&c);
        let steps: [fn(&mut StepContext); 5] = [
            |c| c.push_action("{\"action\":\"read\"}"),
            |c| c.push_observation(obs(1, "1: fn main() {}")),
            |c| c.push_note("[事实 F7] main 在 src/a.rs:1"),
            |c| c.push_action("{\"action\":\"edit\",\"verify\":\"build\"}"),
            |c| c.push_feedback("检查失败：error[E0308] src/a.rs:3"),
        ];
        for (i, f) in steps.iter().enumerate() {
            f(&mut c);
            c.set_instruction(format!("第 {i} 次指令"));
            let a = c.assemble(&budget, &chars).unwrap();
            let full = render_plain(&a.messages);
            assert!(full.starts_with(&prev), "call {i} broke the prefix");
            assert_eq!(a.messages.last().unwrap().content, format!("第 {i} 次指令"));
            prev = render_plain(&a.messages[..a.prefix_messages]);
        }
    }

    #[test]
    fn masking_is_batched_gated_and_leaves_segments_1_to_4() {
        let mut c = ctx();
        let before = head_segments(&c);
        for n in 1..=3 {
            c.push_action(format!("act {n}"));
            c.push_observation(obs(n, &format!("raw {n}")));
        }
        // keep=2, batch=2: only 1 excess -> nothing yet.
        assert!(c.mask_candidates(2, 2).is_empty());
        c.push_action("act 4");
        c.push_observation(obs(4, "raw 4"));
        assert_eq!(c.mask_candidates(2, 2), vec![1, 2]);
        assert_eq!(c.mask_batch(2, 2, false), Err(MaskError::FactsNotPersisted));
        assert!(c.log().iter().all(|e| !e.is_masked()));

        c.record_facts(1, &["F4".into(), "F5".into()]);
        assert_eq!(c.mask_batch(2, 2, true), Ok(vec![1, 2]));
        assert_eq!(head_segments(&c), before);
        let texts: Vec<&str> = c.log().iter().map(|e| e.text.as_str()).collect();
        assert_eq!(
            texts[1],
            "[第 1 次动作 read src/a.rs:1-10 的结果已省略；要点已记为事实 F4、F5；原文 outputs/1.txt]"
        );
        assert_eq!(
            texts[3],
            "[第 2 次动作 read src/a.rs:2-11 的结果已省略；原文 outputs/2.txt]"
        );
        assert_eq!((texts[5], texts[7]), ("raw 3", "raw 4"));
        assert_eq!(c.mask_batch(2, 2, true), Ok(vec![]));
    }

    #[test]
    fn assemble_degrades_older_observations_first_and_fits_t() {
        let budget = Budget::new(32_000, &BudgetParams::default()).scaled_target(0.03);
        // target = 507 chars
        let mut c = ctx();
        let before = head_segments(&c);
        for n in 1..=4 {
            c.push_action(format!("act {n}"));
            c.push_observation(obs(n, &"x".repeat(120)));
        }
        c.set_instruction("继续");
        let a = c.assemble(&budget, &chars).unwrap();
        assert!(a.estimated_tokens <= budget.target);
        assert_eq!(head_segments(&c), before);
        let obs: Vec<&LogEntry> = c
            .log()
            .iter()
            .filter(|e| e.kind == EntryKind::Observation)
            .collect();
        assert!(
            !obs.last().unwrap().is_masked(),
            "latest observation keeps priority"
        );
        assert!(obs[0].is_masked());
        assert!(
            a.diagnostics
                .iter()
                .any(|d| matches!(d, Diagnostic::LogRewritten { .. }))
        );

        // Next call with ample budget: the rewritten prefix stays stable.
        let p = prefix_text(&c);
        let a2 = c
            .assemble(&Budget::new(32_000, &BudgetParams::default()), &chars)
            .unwrap();
        assert!(render_plain(&a2.messages).starts_with(&p));
    }

    #[test]
    fn p0_overflow_is_task_too_large() {
        let budget = Budget::new(32_000, &BudgetParams::default());
        let mut c = StepContext::new(
            FixedPrefix {
                common: "x".repeat(20_000),
                stage_prompt: String::new(),
                schema: String::new(),
            },
            "card",
        );
        assert!(c.assemble(&budget, &chars).is_err());
    }

    #[test]
    fn share_overruns_are_diagnostics_not_errors() {
        let budget = Budget::new(32_000, &BudgetParams::default());
        let mut c = StepContext::new(
            FixedPrefix {
                common: "x".repeat(3_000),
                stage_prompt: String::new(),
                schema: String::new(),
            },
            "y".repeat(3_000),
        );
        c.set_instruction("z".repeat(1_000));
        let a = c.assemble(&budget, &chars).unwrap();
        assert_eq!(a.diagnostics.len(), 3);
    }
}
