//! `report.md` (Chinese), summaries, and paired comparison (0007 §6, §8).

use std::collections::{BTreeMap, BTreeSet};
use std::fmt::Write;

use crate::runner::{ResultsFile, RunRecord};
use crate::stats::{self, Ci};
use crate::verdict::Verdict;

/// Groups with fewer tasks than this only report counts, not percentages.
pub const SMALL_GROUP: usize = 5;

#[derive(Debug, Clone, Default, PartialEq)]
pub struct TaskTally {
    pub passes: usize,
    pub valid: usize,
    pub invalid: usize,
}

impl TaskTally {
    pub fn fraction(&self) -> Option<f64> {
        (self.valid > 0).then(|| self.passes as f64 / self.valid as f64)
    }
}

pub fn tally_by_task<'a>(
    records: impl Iterator<Item = &'a RunRecord>,
) -> BTreeMap<String, TaskTally> {
    let mut m: BTreeMap<String, TaskTally> = BTreeMap::new();
    for r in records {
        let t = m.entry(r.task.clone()).or_default();
        match r.verdict {
            Verdict::Invalid => t.invalid += 1,
            Verdict::Pass => {
                t.passes += 1;
                t.valid += 1;
            }
            Verdict::Fail => t.valid += 1,
        }
    }
    m
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct Summary {
    pub tasks: usize,
    pub runs: usize,
    pub pass: usize,
    pub fail: usize,
    pub invalid: usize,
    /// Mean over tasks of the per-task pass fraction, with a task-bootstrap 95% CI.
    pub success: Option<Ci>,
    pub at_least_once: Option<f64>,
    pub all_pass: Option<f64>,
    pub time_median: Option<f64>,
    pub time_p90: Option<f64>,
    pub runs_with_events: usize,
    pub mean_model_calls: Option<f64>,
    pub mean_input_tokens: Option<f64>,
    pub mean_output_tokens: Option<f64>,
    pub max_input_tokens: Option<u64>,
    pub mean_cache_hit: Option<f64>,
    pub format_errors: Option<u64>,
    pub edit_exact: Option<u64>,
    pub edit_whitespace: Option<u64>,
    pub edit_failed: Option<u64>,
    pub stale_read: Option<u64>,
    pub notes_rate: Option<f64>,
    pub verify_rate: Option<f64>,
    pub stops: BTreeMap<String, u64>,
}

fn sum_opt(it: impl Iterator<Item = Option<u64>>) -> Option<u64> {
    it.fold(None, |acc, x| match (acc, x) {
        (None, None) => None,
        (a, b) => Some(a.unwrap_or(0) + b.unwrap_or(0)),
    })
}

fn mean_opt(it: impl Iterator<Item = Option<f64>>) -> Option<f64> {
    let v: Vec<f64> = it.flatten().collect();
    stats::mean(&v)
}

pub fn summarize(records: &[&RunRecord]) -> Summary {
    let tallies = tally_by_task(records.iter().copied());
    let fractions: Vec<f64> = tallies.values().filter_map(TaskTally::fraction).collect();
    let valid_tasks: Vec<&TaskTally> = tallies.values().filter(|t| t.valid > 0).collect();
    let n = valid_tasks.len();
    let frac = |pred: &dyn Fn(&TaskTally) -> bool| {
        (n > 0).then(|| valid_tasks.iter().filter(|t| pred(t)).count() as f64 / n as f64)
    };
    let pass_times: Vec<f64> = records
        .iter()
        .filter(|r| r.verdict == Verdict::Pass)
        .filter_map(|r| r.agent_secs)
        .collect();
    let with_events: Vec<&&RunRecord> = records
        .iter()
        .filter(|r| r.metrics.events.is_some())
        .collect();
    let m = |f: &dyn Fn(&RunRecord) -> Option<u64>| sum_opt(with_events.iter().map(|r| f(r)));
    let actions = m(&|r| r.metrics.actions);
    let rate = |x: Option<u64>| match (x, actions) {
        (Some(x), Some(a)) if a > 0 => Some(x as f64 / a as f64),
        _ => None,
    };
    let mut stops = BTreeMap::new();
    for r in &with_events {
        for (k, v) in r.metrics.stops.iter().flatten() {
            *stops.entry(k.clone()).or_insert(0) += v;
        }
    }
    Summary {
        tasks: tallies.len(),
        runs: records.len(),
        pass: records
            .iter()
            .filter(|r| r.verdict == Verdict::Pass)
            .count(),
        fail: records
            .iter()
            .filter(|r| r.verdict == Verdict::Fail)
            .count(),
        invalid: records
            .iter()
            .filter(|r| r.verdict == Verdict::Invalid)
            .count(),
        success: stats::bootstrap_default(&fractions),
        at_least_once: frac(&|t| t.passes > 0),
        all_pass: frac(&|t| t.passes == t.valid),
        time_median: stats::percentile(&pass_times, 0.5),
        time_p90: stats::percentile(&pass_times, 0.9),
        runs_with_events: with_events.len(),
        mean_model_calls: mean_opt(
            with_events
                .iter()
                .map(|r| r.metrics.model_calls.map(|x| x as f64)),
        ),
        mean_input_tokens: mean_opt(
            with_events
                .iter()
                .map(|r| r.metrics.input_tokens.map(|x| x as f64)),
        ),
        mean_output_tokens: mean_opt(
            with_events
                .iter()
                .map(|r| r.metrics.output_tokens.map(|x| x as f64)),
        ),
        max_input_tokens: with_events
            .iter()
            .filter_map(|r| r.metrics.max_input_tokens)
            .max(),
        mean_cache_hit: mean_opt(with_events.iter().map(|r| r.metrics.cache_hit_ratio)),
        format_errors: m(&|r| r.metrics.format_errors),
        edit_exact: m(&|r| r.metrics.edit_exact),
        edit_whitespace: m(&|r| r.metrics.edit_whitespace),
        edit_failed: m(&|r| r.metrics.edit_failed),
        stale_read: m(&|r| r.metrics.stale_read),
        notes_rate: rate(m(&|r| r.metrics.actions_with_notes)),
        verify_rate: rate(m(&|r| r.metrics.actions_with_verify)),
        stops,
    }
}

fn pct(x: Option<f64>) -> String {
    x.map(|v| format!("{:.1}%", v * 100.0))
        .unwrap_or_else(|| "—".into())
}

fn num<T: std::fmt::Display>(x: Option<T>) -> String {
    x.map(|v| v.to_string()).unwrap_or_else(|| "—".into())
}

fn f1(x: Option<f64>) -> String {
    x.map(|v| format!("{v:.1}")).unwrap_or_else(|| "—".into())
}

fn ci_str(c: &Option<Ci>) -> String {
    match c {
        Some(c) => format!(
            "{:.1}% [{:.1}%, {:.1}%]",
            c.mean * 100.0,
            c.lo * 100.0,
            c.hi * 100.0
        ),
        None => "—".into(),
    }
}

fn files_bucket(n: u32) -> &'static str {
    match n {
        0 | 1 => "1",
        2 | 3 => "2-3",
        4 | 5 => "4-5",
        _ => "6+",
    }
}

fn group_table(
    out: &mut String,
    title: &str,
    recs: &[&RunRecord],
    key: &dyn Fn(&RunRecord) -> String,
) {
    let mut groups: BTreeMap<String, Vec<&RunRecord>> = BTreeMap::new();
    for r in recs {
        groups.entry(key(r)).or_default().push(r);
    }
    let _ = writeln!(
        out,
        "\n| {title} | 任务数 | 通过/有效运行 | 成功率 |\n|---|---|---|---|"
    );
    for (g, rs) in &groups {
        let tallies = tally_by_task(rs.iter().copied());
        let passes: usize = tallies.values().map(|t| t.passes).sum();
        let valid: usize = tallies.values().map(|t| t.valid).sum();
        let fr: Vec<f64> = tallies.values().filter_map(TaskTally::fraction).collect();
        let rate = if tallies.len() < SMALL_GROUP {
            "样本少，仅计数".to_string()
        } else {
            pct(stats::mean(&fr))
        };
        let _ = writeln!(
            out,
            "| {g} | {} | {passes}/{valid} | {rate} |",
            tallies.len()
        );
    }
}

pub fn render_report(res: &ResultsFile) -> String {
    let info = &res.info;
    let mut out = String::new();
    let _ = writeln!(out, "# cl-eval 评测报告\n");
    if res.void {
        let _ = writeln!(
            out,
            "> **本次评测作废**：无法判定的运行占 {:.1}%，超过 10%（0007 第 4 节）。以下数据仅供排查基础设施问题。\n",
            res.invalid_ratio * 100.0
        );
    }
    if info.agent.starts_with("empty") || info.agent.starts_with("reference") {
        let _ = writeln!(
            out,
            "> 本次使用假 agent（`{}`），结果只用于验收运行器，不能作为模型基线。\n",
            info.agent
        );
    }
    let _ = writeln!(out, "## 运行配置\n\n| 项 | 值 |\n|---|---|");
    let tiers: Vec<String> = info
        .tiers
        .iter()
        .map(|t| format!("{}（{} token）", t.label, t.window))
        .collect();
    let rows = [
        ("agent", info.agent.clone()),
        ("运行器版本", info.runner_version.clone()),
        ("档位", tiers.join("、")),
        ("每任务重复次数", info.repeat.to_string()),
        ("随机种子", info.seeds.join(", ")),
        ("任务数", info.tasks.len().to_string()),
        ("任务目录", info.tasks_dir.clone()),
        ("仓库配置", info.repos_file.clone()),
        (
            "agent 超时",
            info.agent_timeout_secs
                .map(|s| format!("{s} 秒（覆盖任务配置）"))
                .unwrap_or_else(|| "按任务 timeout_minutes".into()),
        ),
        (
            "判定/检查命令超时",
            format!("{} 秒", info.check_timeout_secs),
        ),
        (
            "额外环境变量",
            if info.extra_env.is_empty() {
                "无".into()
            } else {
                info.extra_env.join(", ")
            },
        ),
        (
            "开始 / 结束（UTC）",
            format!("{} / {}", info.started_at, info.finished_at),
        ),
        ("无法判定占比", format!("{:.1}%", res.invalid_ratio * 100.0)),
        (
            "bootstrap",
            format!(
                "按任务有放回重采样 {} 次，固定种子 {:#x}",
                stats::BOOTSTRAP_RESAMPLES,
                stats::BOOTSTRAP_SEED
            ),
        ),
    ];
    for (k, v) in rows {
        let _ = writeln!(out, "| {k} | {} |", v.replace('|', "\\|"));
    }
    if info.tasks.len() <= 8 {
        let _ = writeln!(
            out,
            "\n> 任务数 ≤ 8：小样本阶段只报告观察结果，不据此宣称显著性或选定参数默认值（0007 D3）。"
        );
    }

    let tier_labels: Vec<String> = info.tiers.iter().map(|t| t.label.clone()).collect();
    let by_tier = |label: &str| -> Vec<&RunRecord> {
        res.records.iter().filter(|r| r.tier == label).collect()
    };

    let _ = writeln!(
        out,
        "\n## 汇总：结果\n\n成功率 = 每个任务通过比例对任务取平均（不含无法判定的运行），括号内为 95% bootstrap 区间。耗时为通过运行的 agent 墙钟时间。\n\n| 档位 | 任务 | 运行 | 通过 | 失败 | 无法判定 | 成功率 [95% CI] | 至少通过 1 次 | 全部通过 | 耗时中位数 (s) | 耗时 P90 (s) |\n|---|---|---|---|---|---|---|---|---|---|---|"
    );
    for label in &tier_labels {
        let s = summarize(&by_tier(label));
        let _ = writeln!(
            out,
            "| {label} | {} | {} | {} | {} | {} | {} | {} | {} | {} | {} |",
            s.tasks,
            s.runs,
            s.pass,
            s.fail,
            s.invalid,
            ci_str(&s.success),
            pct(s.at_least_once),
            pct(s.all_pass),
            f1(s.time_median),
            f1(s.time_p90)
        );
    }

    let _ = writeln!(
        out,
        "\n## 汇总：过程指标（来自 events.jsonl，缺失记为 —）\n\n| 档位 | 有事件日志的运行 | 平均调用次数 | 平均输入 token | 平均输出 token | 单次最大输入 | 平均缓存命中率 | 格式错误 | edit 精确/忽略空白/失败 | stale_read | notes 附带率 | verify 附带率 |\n|---|---|---|---|---|---|---|---|---|---|---|---|"
    );
    for label in &tier_labels {
        let s = summarize(&by_tier(label));
        let _ = writeln!(
            out,
            "| {label} | {} | {} | {} | {} | {} | {} | {} | {}/{}/{} | {} | {} | {} |",
            s.runs_with_events,
            f1(s.mean_model_calls),
            f1(s.mean_input_tokens),
            f1(s.mean_output_tokens),
            num(s.max_input_tokens),
            pct(s.mean_cache_hit),
            num(s.format_errors),
            num(s.edit_exact),
            num(s.edit_whitespace),
            num(s.edit_failed),
            num(s.stale_read),
            pct(s.notes_rate),
            pct(s.verify_rate)
        );
    }
    let stop_lines: Vec<String> = tier_labels
        .iter()
        .filter_map(|label| {
            let s = summarize(&by_tier(label));
            (!s.stops.is_empty()).then(|| {
                let parts: Vec<String> = s.stops.iter().map(|(k, v)| format!("{k}: {v}")).collect();
                format!("- {label}：{}", parts.join("，"))
            })
        })
        .collect();
    if !stop_lines.is_empty() {
        let _ = writeln!(
            out,
            "\n停止次数（按停止条件）：\n\n{}",
            stop_lines.join("\n")
        );
    }

    let _ = writeln!(
        out,
        "\n## 分组\n\n组内任务数少于 {SMALL_GROUP} 时只报告计数。"
    );
    for label in &tier_labels {
        let recs = by_tier(label);
        let _ = writeln!(out, "\n### 档位 {label}");
        group_table(&mut out, "类别", &recs, &|r| r.category.clone());
        group_table(&mut out, "改动文件数", &recs, &|r| {
            files_bucket(r.files_touched).to_string()
        });
        group_table(&mut out, "划分", &recs, &|r| r.split.clone());
    }

    let invalid: Vec<&RunRecord> = res
        .records
        .iter()
        .filter(|r| r.verdict == Verdict::Invalid)
        .collect();
    let _ = writeln!(out, "\n## 无法判定的运行\n");
    if invalid.is_empty() {
        let _ = writeln!(out, "无。");
    } else {
        let _ = writeln!(out, "| 任务 | 档位 | 种子 | 原因 |\n|---|---|---|---|");
        for r in invalid {
            let reason = r
                .invalid_reason
                .clone()
                .unwrap_or_default()
                .replace('|', "\\|")
                .replace('\n', " ");
            let _ = writeln!(out, "| {} | {} | {} | {} |", r.task, r.tier, r.seed, reason);
        }
    }

    let failed: Vec<&RunRecord> = res
        .records
        .iter()
        .filter(|r| r.verdict == Verdict::Fail)
        .collect();
    let _ = writeln!(out, "\n## 失败的运行\n");
    if failed.is_empty() {
        let _ = writeln!(out, "无。");
    } else {
        let _ = writeln!(
            out,
            "| 任务 | 档位 | 种子 | agent 退出码 | 超时 | 失败的命令 | agent outcome | 最后阶段 | 最后停止原因 |\n|---|---|---|---|---|---|---|---|---|"
        );
        for r in failed {
            let failed_cmd = r
                .judge
                .iter()
                .map(|c| ("judge", c))
                .chain(r.check.iter().map(|c| ("check", c)))
                .find(|(_, c)| !c.ok())
                .map(|(k, c)| format!("{k}: `{}`", c.argv.join(" ")))
                .unwrap_or_else(|| "—".into());
            let _ = writeln!(
                out,
                "| {} | {} | {} | {} | {} | {} | {} | {} | {} |",
                r.task,
                r.tier,
                r.seed,
                num(r.agent_exit_code),
                if r.agent_timed_out { "是" } else { "否" },
                failed_cmd.replace('|', "\\|"),
                num(r.metrics.agent_outcome.clone()),
                num(r.metrics.last_stage.clone()),
                num(r.metrics.last_stop_reason.clone())
            );
        }
    }
    let cleanup_failed: Vec<&RunRecord> = res.records.iter().filter(|r| !r.cleanup_ok).collect();
    if !cleanup_failed.is_empty() {
        let _ = writeln!(out, "\n## 清理失败\n");
        for r in cleanup_failed {
            let _ = writeln!(
                out,
                "- {} {} {}：{}",
                r.task,
                r.tier,
                r.seed,
                r.cleanup_error.clone().unwrap_or_default()
            );
        }
    }
    let _ = writeln!(
        out,
        "\n每次运行的原始数据见 `results.json`，命令输出、diff 和事件日志见 `runs/<任务>/<档位>/<序号>-<种子>/`。"
    );
    out
}

/// One task's paired result in a comparison.
#[derive(Debug, Clone, PartialEq)]
pub struct PairedTask {
    pub task: String,
    pub pairs: usize,
    pub a: f64,
    pub b: f64,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Paired {
    pub tier_a: String,
    pub tier_b: String,
    pub tasks: Vec<PairedTask>,
    /// CI of the mean of (b − a) over tasks.
    pub diff: Option<Ci>,
}

/// Pair runs by task × seed (only seeds valid in both), then compare per-task pass fractions.
pub fn paired(a: &[RunRecord], b: &[RunRecord], tier_a: &str, tier_b: &str) -> Paired {
    let index = |rs: &[RunRecord], tier: &str| -> BTreeMap<(String, String), Verdict> {
        let mut m = BTreeMap::new();
        for r in rs.iter().filter(|r| r.tier == tier) {
            m.entry((r.task.clone(), r.seed.clone()))
                .or_insert(r.verdict);
        }
        m
    };
    let ia = index(a, tier_a);
    let ib = index(b, tier_b);
    let mut per_task: BTreeMap<String, (usize, usize, usize)> = BTreeMap::new();
    for (key, va) in &ia {
        let Some(vb) = ib.get(key) else { continue };
        if *va == Verdict::Invalid || *vb == Verdict::Invalid {
            continue;
        }
        let e = per_task.entry(key.0.clone()).or_default();
        e.0 += 1;
        e.1 += usize::from(*va == Verdict::Pass);
        e.2 += usize::from(*vb == Verdict::Pass);
    }
    let tasks: Vec<PairedTask> = per_task
        .into_iter()
        .map(|(task, (n, pa, pb))| PairedTask {
            task,
            pairs: n,
            a: pa as f64 / n as f64,
            b: pb as f64 / n as f64,
        })
        .collect();
    let diffs: Vec<f64> = tasks.iter().map(|t| t.b - t.a).collect();
    Paired {
        tier_a: tier_a.into(),
        tier_b: tier_b.into(),
        diff: stats::bootstrap_default(&diffs),
        tasks,
    }
}

/// Markdown for `cl-eval compare`. With explicit tiers only that pair is compared; otherwise
/// every tier present in both.
pub fn render_compare(
    a: &ResultsFile,
    b: &ResultsFile,
    name_a: &str,
    name_b: &str,
    tiers: Option<(&str, &str)>,
) -> String {
    let mut out = String::new();
    let _ = writeln!(
        out,
        "# cl-eval 配对对比\n\n- A：`{name_a}`（agent `{}`）\n- B：`{name_b}`（agent `{}`）",
        a.info.agent, b.info.agent
    );
    let _ = writeln!(
        out,
        "- 配对方式：任务 × 种子，只取两边都不是“无法判定”的组合；差值 = B − A；区间为按任务重采样的 bootstrap 95% 区间（{} 次，固定种子）。",
        stats::BOOTSTRAP_RESAMPLES
    );
    for (name, r) in [("A", a), ("B", b)] {
        if r.void {
            let _ = writeln!(
                out,
                "\n> **{name} 已作废**（无法判定占 {:.1}%），对比结果不可用于结论。",
                r.invalid_ratio * 100.0
            );
        }
    }
    let pairs: Vec<(String, String)> = match tiers {
        Some((ta, tb)) => vec![(ta.to_string(), tb.to_string())],
        None => {
            let tb: BTreeSet<&str> = b.info.tiers.iter().map(|t| t.label.as_str()).collect();
            a.info
                .tiers
                .iter()
                .filter(|t| tb.contains(t.label.as_str()))
                .map(|t| (t.label.clone(), t.label.clone()))
                .collect()
        }
    };
    if pairs.is_empty() {
        let _ = writeln!(out, "\n两边没有共同的档位。");
    }
    for (ta, tb) in pairs {
        let p = paired(&a.records, &b.records, &ta, &tb);
        let _ = writeln!(out, "\n## 档位 A={ta} / B={tb}\n");
        match &p.diff {
            Some(c) => {
                let mark = if c.excludes_zero() {
                    "（区间不跨 0）"
                } else {
                    ""
                };
                let _ = writeln!(
                    out,
                    "成功率差 B − A：**{:+.1} 个百分点** [{:+.1}, {:+.1}]{mark}，配对任务数 {}。\n",
                    c.mean * 100.0,
                    c.lo * 100.0,
                    c.hi * 100.0,
                    c.n
                );
            }
            None => {
                let _ = writeln!(out, "没有可配对的任务 × 种子。\n");
            }
        }
        if !p.tasks.is_empty() {
            let _ = writeln!(
                out,
                "| 任务 | 配对数 | A 通过率 | B 通过率 | 差 |\n|---|---|---|---|---|"
            );
            for t in &p.tasks {
                let _ = writeln!(
                    out,
                    "| {} | {} | {} | {} | {:+.1} |",
                    t.task,
                    t.pairs,
                    pct(Some(t.a)),
                    pct(Some(t.b)),
                    (t.b - t.a) * 100.0
                );
            }
        }
    }
    out
}

#[cfg(test)]
pub(crate) mod tests_support {
    use super::*;

    pub fn rec(task: &str, v: Verdict) -> RunRecord {
        tests::rec(task, "32k", "1", v)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::metrics::Metrics;

    pub(crate) fn rec(task: &str, tier: &str, seed: &str, v: Verdict) -> RunRecord {
        RunRecord {
            task: task.into(),
            category: "bugfix".into(),
            files_touched: 1,
            split: "dev".into(),
            tier: tier.into(),
            window: 32768,
            seed: seed.into(),
            repeat: 0,
            agent: "x".into(),
            verdict: v,
            invalid_reason: None,
            agent_argv: None,
            agent_exit_code: Some(0),
            agent_timed_out: false,
            agent_secs: Some(10.0),
            total_secs: 11.0,
            setup: vec![],
            judge: vec![],
            check: vec![],
            diff_file: None,
            diff_bytes: None,
            events_file: None,
            run_dir: String::new(),
            worktree: String::new(),
            cleanup_ok: true,
            cleanup_error: None,
            metrics: Metrics::default(),
        }
    }

    #[test]
    fn summary_rates() {
        use Verdict::*;
        let rs = [
            rec("a", "32k", "1", Pass),
            rec("a", "32k", "2", Pass),
            rec("a", "32k", "3", Fail),
            rec("b", "32k", "1", Fail),
            rec("b", "32k", "2", Fail),
            rec("b", "32k", "3", Invalid),
            rec("c", "32k", "1", Pass),
        ];
        let refs: Vec<&RunRecord> = rs.iter().collect();
        let s = summarize(&refs);
        // per-task fractions: a=2/3, b=0/2, c=1/1 → mean 5/9
        assert!((s.success.unwrap().mean - 5.0 / 9.0).abs() < 1e-12);
        assert_eq!(s.at_least_once, Some(2.0 / 3.0));
        assert_eq!(s.all_pass, Some(1.0 / 3.0));
        assert_eq!((s.pass, s.fail, s.invalid), (3, 3, 1));
        assert_eq!(s.time_median, Some(10.0));
        assert_eq!(s.mean_model_calls, None);
    }

    #[test]
    fn paired_compare_by_task_and_seed() {
        use Verdict::*;
        let a = vec![
            rec("t1", "32k", "1", Fail),
            rec("t1", "32k", "2", Fail),
            rec("t2", "32k", "1", Pass),
            rec("t2", "32k", "2", Invalid),
            rec("t3", "32k", "1", Pass),
        ];
        let b = vec![
            rec("t1", "32k", "1", Pass),
            rec("t1", "32k", "2", Pass),
            rec("t2", "32k", "1", Pass),
            rec("t2", "32k", "2", Fail),
            rec("t4", "32k", "1", Pass),
        ];
        let p = paired(&a, &b, "32k", "32k");
        assert_eq!(p.tasks.len(), 1 + 1); // t3/t4 unpaired
        assert_eq!(
            p.tasks[0],
            PairedTask {
                task: "t1".into(),
                pairs: 2,
                a: 0.0,
                b: 1.0
            }
        );
        assert_eq!(p.tasks[1].pairs, 1); // t2 seed 2 dropped (invalid in A)
        let d = p.diff.unwrap();
        assert!((d.mean - 0.5).abs() < 1e-12);
        assert!(d.lo >= 0.0 && d.hi <= 1.0);
        // Cross-tier comparison within one results set.
        let mut c = a.clone();
        c.extend(b.iter().map(|r| RunRecord {
            tier: "64k".into(),
            ..r.clone()
        }));
        assert_eq!(paired(&c, &c, "32k", "64k").diff.unwrap().mean, 0.5);
    }
}
