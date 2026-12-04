//! The per-step read ledger behind "read before edit" (0003 §3.4, 0005 §5).
//!
//! Every region the model read with `read` (and every target region the program
//! injected into the task context) is recorded as a 1-based inclusive line range bound
//! to the file's content hash at that time. An `edit` must touch a recorded region of
//! the file, and the file must still have that hash; otherwise it is `not_read` or
//! `stale_read`. After a successful edit the ledger takes the new hash, shifts the other
//! regions of the file by the edit's line delta and adds the post-edit window, so a
//! second edit of the same file needs no new `read`.

use std::collections::HashMap;

/// Lines on each side of an applied change that count as read afterwards.
pub const POST_EDIT_CONTEXT: usize = 20;

/// The verdict of [`ReadLedger::check_edit`].
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum EditCheck {
    Ok,
    /// Nothing overlapping the matched range was read in this step.
    NotRead,
    /// The file changed since it was read (by `shell` or outside the agent).
    StaleRead,
}

/// One replaced region in old and new line numbers (1-based, inclusive). A deletion of
/// whole lines has `new_last = new_first - 1`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Change {
    pub old_first: usize,
    pub old_last: usize,
    pub new_first: usize,
    pub new_last: usize,
}

#[derive(Clone, Debug, Default)]
struct FileRecord {
    hash: String,
    /// Sorted, merged, 1-based inclusive ranges.
    regions: Vec<(usize, usize)>,
}

impl FileRecord {
    fn add(&mut self, start: usize, end: usize) {
        if end < start {
            return;
        }
        self.regions.push((start.max(1), end));
        self.regions.sort_unstable();
        let mut merged: Vec<(usize, usize)> = Vec::with_capacity(self.regions.len());
        for &(s, e) in &self.regions {
            match merged.last_mut() {
                Some(last) if s <= last.1 + 1 => last.1 = last.1.max(e),
                _ => merged.push((s, e)),
            }
        }
        self.regions = merged;
    }
}

/// Read regions of the current step, by file.
#[derive(Clone, Debug, Default)]
pub struct ReadLedger {
    files: HashMap<String, FileRecord>,
}

/// Comparison key of a workspace-relative path: `/`-separated, without `./`, and case
/// folded on Windows.
pub fn file_key(rel: &str) -> String {
    let path = rel.replace('\\', "/");
    let path = path.trim_start_matches("./").to_owned();
    if cfg!(windows) {
        path.to_lowercase()
    } else {
        path
    }
}

impl ReadLedger {
    pub fn new() -> Self {
        Self::default()
    }

    /// Records that lines `start..=end` of `file` (workspace-relative) were read while the
    /// file had content hash `hash`. A different hash than recorded replaces the old
    /// regions: they described content that no longer exists.
    pub fn record_read(&mut self, file: &str, start: usize, end: usize, hash: &str) {
        let record = self.files.entry(file_key(file)).or_default();
        if record.hash != hash {
            *record = FileRecord {
                hash: hash.to_owned(),
                regions: Vec::new(),
            };
        }
        record.add(start, end);
    }

    /// Records a target region the program injected into the context (counts as read).
    pub fn record_injected(&mut self, file: &str, start: usize, end: usize, hash: &str) {
        self.record_read(file, start, end, hash);
    }

    /// Whether an edit of lines `first..=last` of `file`, whose content hash is now
    /// `current_hash`, is allowed. A changed hash wins over a missing overlap.
    pub fn check_edit(
        &self,
        file: &str,
        first: usize,
        last: usize,
        current_hash: &str,
    ) -> EditCheck {
        let Some(record) = self.files.get(&file_key(file)) else {
            return EditCheck::NotRead;
        };
        if record.hash != current_hash {
            return EditCheck::StaleRead;
        }
        let last = last.max(first);
        if record.regions.iter().any(|&(s, e)| s <= last && first <= e) {
            EditCheck::Ok
        } else {
            EditCheck::NotRead
        }
    }

    /// Whether `file` has a record whose hash differs from `current_hash`.
    pub fn is_stale(&self, file: &str, current_hash: &str) -> bool {
        self.files
            .get(&file_key(file))
            .is_some_and(|record| record.hash != current_hash)
    }

    /// Refreshes `file` after a successful edit: binds `new_hash`, maps every recorded
    /// region through `changes` (sorted by `old_first`, non-overlapping) and adds each
    /// post-edit window (replacement ± [`POST_EDIT_CONTEXT`] lines, clamped to
    /// `new_total_lines`).
    pub fn on_edit(
        &mut self,
        file: &str,
        changes: &[Change],
        new_hash: &str,
        new_total_lines: usize,
    ) {
        let record = self.files.entry(file_key(file)).or_default();
        let old = std::mem::take(&mut record.regions);
        record.hash = new_hash.to_owned();
        for (s, e) in old {
            let start = map_line(changes, s, true);
            let end = map_line(changes, e, false);
            if end >= start {
                record.add(start, end.min(new_total_lines.max(1)));
            }
        }
        for change in changes {
            let first = change.new_first.saturating_sub(POST_EDIT_CONTEXT).max(1);
            let last = (change.new_last.max(change.new_first) + POST_EDIT_CONTEXT)
                .min(new_total_lines.max(1));
            record.add(first, last);
        }
    }

    /// Forgets `files` (e.g. those a non-read-only shell changed, 0008 §4).
    pub fn invalidate<S: AsRef<str>>(&mut self, files: &[S]) {
        for file in files {
            self.files.remove(&file_key(file.as_ref()));
        }
    }

    /// Clears everything; called when a new step starts.
    pub fn reset(&mut self) {
        self.files.clear();
    }

    /// The recorded regions of `file` (for tests and diagnostics).
    pub fn regions(&self, file: &str) -> Vec<(usize, usize)> {
        self.files
            .get(&file_key(file))
            .map(|record| record.regions.clone())
            .unwrap_or_default()
    }
}

/// Maps old line `line` to the new file. A line inside a replaced region maps to the
/// replacement's first (`start`) or last line.
fn map_line(changes: &[Change], line: usize, start: bool) -> usize {
    let mut delta: isize = 0;
    for change in changes {
        if line < change.old_first {
            break;
        }
        if line <= change.old_last {
            let mapped = if start {
                change.new_first
            } else {
                change.new_last.max(change.new_first)
            };
            return mapped;
        }
        // New numbers are absolute, so this is the cumulative shift below the change.
        delta = change.new_last as isize - change.old_last as isize;
    }
    (line as isize + delta).max(1) as usize
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn overlap_hash_and_invalidate() {
        let mut ledger = ReadLedger::new();
        ledger.record_read("src/a.rs", 10, 20, "h1");
        assert_eq!(ledger.check_edit("src/a.rs", 18, 25, "h1"), EditCheck::Ok);
        assert_eq!(
            ledger.check_edit("src/a.rs", 30, 31, "h1"),
            EditCheck::NotRead
        );
        assert_eq!(
            ledger.check_edit("src/a.rs", 18, 18, "h2"),
            EditCheck::StaleRead
        );
        assert_eq!(
            ledger.check_edit("src/b.rs", 1, 1, "h1"),
            EditCheck::NotRead
        );
        ledger.invalidate(&["src/a.rs"]);
        assert_eq!(
            ledger.check_edit("src/a.rs", 18, 18, "h1"),
            EditCheck::NotRead
        );
    }

    #[test]
    fn edit_shifts_other_regions_and_adds_window() {
        let mut ledger = ReadLedger::new();
        ledger.record_read("a.rs", 1, 5, "h1");
        ledger.record_read("a.rs", 100, 110, "h1");
        ledger.record_read("a.rs", 200, 210, "h1");
        // Lines 100-101 replaced by 5 lines: +3 below.
        let change = Change {
            old_first: 100,
            old_last: 101,
            new_first: 100,
            new_last: 104,
        };
        ledger.on_edit("a.rs", &[change], "h2", 400);
        assert_eq!(ledger.regions("a.rs"), [(1, 5), (80, 124), (203, 213)]);
        assert_eq!(ledger.check_edit("a.rs", 213, 213, "h2"), EditCheck::Ok);
        assert_eq!(
            ledger.check_edit("a.rs", 214, 214, "h2"),
            EditCheck::NotRead
        );
        assert_eq!(ledger.check_edit("a.rs", 3, 3, "h1"), EditCheck::StaleRead);
    }
}
