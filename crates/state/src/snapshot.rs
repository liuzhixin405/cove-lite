//! Lightweight workspace snapshots (0008 §4): the task baseline and the shell
//! before/after snapshots, both built from `git status --porcelain -z`. They only see
//! what git sees (ignored files are not tracked, on purpose); a non-git workspace has
//! neither.

use std::{collections::BTreeMap, path::Path};

use cl_infra::Result;
use serde::{Deserialize, Serialize};

use crate::{
    schema::{Baseline, BaselineEntry},
    util::{self, ABSENT, DELETED, GitInfo},
};

/// One `git status` entry with the file's metadata at snapshot time.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SnapEntry {
    /// The two-letter porcelain status (`" M"`, `"??"`, `" D"`, …).
    pub status: String,
    /// `None` when the file does not exist.
    pub size: Option<u64>,
    pub mtime_ms: Option<u64>,
    /// `sha256:…` or `absent`.
    pub hash: String,
}

/// A pre/post shell snapshot: every path git lists as changed or untracked.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Snapshot {
    /// Workspace-relative path -> entry.
    pub entries: BTreeMap<String, SnapEntry>,
}

/// How a shell command changed a file.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum FileEffect {
    Modified,
    Created,
    Deleted,
}

/// One file a shell command changed.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ShellChange {
    pub file: String,
    pub effect: FileEffect,
    /// Hash before the command (`absent` if it did not exist).
    pub before_hash: String,
    /// Hash after the command (`absent` if deleted).
    pub after_hash: String,
    /// It was a clean tracked file before, so `HEAD` holds its previous content.
    pub restorable: bool,
}

/// What a shell command changed, as far as the snapshots can tell.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ShellEffects {
    /// `false` for a non-git workspace: effects unknown (`shell_effects = true`).
    pub known: bool,
    pub files: Vec<ShellChange>,
}

/// Status entries of the workspace (paths relative to it), or `None` outside git.
pub fn git_status(root: &Path, info: &GitInfo) -> Result<Vec<(String, String)>> {
    let run = util::git(
        root,
        &[
            "status",
            "--porcelain=v1",
            "-z",
            "--untracked-files=all",
            "--no-renames",
            "--",
            ".",
        ],
    )?;
    if !run.ok {
        return Err(cl_infra::Error::Tool("git status failed".into()));
    }
    let mut out = Vec::new();
    let mut fields = run
        .stdout
        .split(|byte| *byte == 0)
        .filter(|f| !f.is_empty());
    while let Some(field) = fields.next() {
        if field.len() < 4 {
            continue;
        }
        let status = String::from_utf8_lossy(&field[..2]).into_owned();
        let path = String::from_utf8_lossy(&field[3..]).into_owned();
        if status.starts_with('R') || status.starts_with('C') {
            fields.next();
        }
        let rel = path.strip_prefix(&info.prefix).unwrap_or(&path).to_owned();
        // A directory entry (nested repository) ends in '/'; it is not a file we track.
        if rel.ends_with('/') {
            continue;
        }
        out.push((rel, status));
    }
    Ok(out)
}

fn meta(path: &Path) -> (Option<u64>, Option<u64>) {
    match std::fs::metadata(path) {
        Ok(meta) if meta.is_file() => (
            Some(meta.len()),
            meta.modified()
                .ok()
                .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
                .map(|d| d.as_millis() as u64),
        ),
        _ => (None, None),
    }
}

/// Takes a snapshot of `root`; `None` for a non-git workspace.
pub fn take(root: &Path) -> Result<Option<Snapshot>> {
    let Some(info) = util::git_info(root)? else {
        return Ok(None);
    };
    let mut snapshot = Snapshot::default();
    for (rel, status) in git_status(root, &info)? {
        let path = util::join_rel(root, &rel);
        let (size, mtime_ms) = meta(&path);
        let hash = if size.is_some() {
            util::hash_file(&path)?
        } else {
            ABSENT.to_owned()
        };
        snapshot.entries.insert(
            rel,
            SnapEntry {
                status,
                size,
                mtime_ms,
                hash,
            },
        );
    }
    Ok(Some(snapshot))
}

/// The changes between `before` and `after`. A path listed only after was a clean
/// tracked file (restorable from `HEAD`, whose content gives its previous hash) unless git now calls it untracked (`??`, new).
pub fn diff(
    root: &Path,
    info: &GitInfo,
    before: &Snapshot,
    after: &Snapshot,
) -> Result<Vec<ShellChange>> {
    let mut changes = Vec::new();
    let mut paths: Vec<&String> = before.entries.keys().chain(after.entries.keys()).collect();
    paths.sort();
    paths.dedup();
    for path in paths {
        let (old, new) = (before.entries.get(path), after.entries.get(path));
        let (before_hash, restorable) = match old {
            Some(old) => (old.hash.clone(), false),
            None => match new {
                Some(new) if new.status == "??" => (ABSENT.to_owned(), false),
                _ => (
                    util::git_show_head(root, info, path)?
                        .map_or_else(|| ABSENT.to_owned(), |bytes| util::hash_bytes(&bytes)),
                    true,
                ),
            },
        };
        let after_hash = match new {
            Some(new) => new.hash.clone(),
            // Clean now: hash the file as it is.
            None => util::hash_file(&util::join_rel(root, path))?,
        };
        if old.is_some() && before_hash == after_hash {
            continue;
        }
        let effect = if after_hash == ABSENT {
            FileEffect::Deleted
        } else if before_hash == ABSENT {
            FileEffect::Created
        } else {
            FileEffect::Modified
        };
        changes.push(ShellChange {
            file: path.clone(),
            effect,
            // A clean tracked file's previous hash is HEAD's; filled in by the caller
            // when needed, recorded here as unknown-but-restorable.
            before_hash: if before_hash.is_empty() {
                "head".to_owned()
            } else {
                before_hash
            },
            after_hash,
            restorable,
        });
    }
    Ok(changes)
}

/// The task baseline (0008 §4): `HEAD` and the hash of every dirty file; `None` for a
/// non-git workspace ("no baseline").
pub fn baseline(root: &Path) -> Result<Option<Baseline>> {
    let Some(info) = util::git_info(root)? else {
        return Ok(None);
    };
    let head = util::git_head(root)?;
    let mut dirty = Vec::new();
    for (rel, _) in git_status(root, &info)? {
        let hash = util::hash_file(&util::join_rel(root, &rel))?;
        dirty.push(BaselineEntry {
            hash: if hash == ABSENT {
                DELETED.to_owned()
            } else {
                hash
            },
            file: rel,
        });
    }
    Ok(Some(Baseline { head, dirty }))
}
