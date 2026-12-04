//! Storage layout (0004 §1): the data directory, session directories and ids,
//! permissions and retention.
//!
//! ```text
//! <data dir>/sessions/<id>/{state.json, events.jsonl, checkpoints/, outputs/}
//! <data dir>/locks/<hash of workspace key>.lock
//! ```

use std::{
    path::{Path, PathBuf},
    sync::atomic::{AtomicU64, Ordering},
};

use cl_infra::{Error, Result, persist};

use crate::{schema::Stage, schema::TaskState, util};

/// Completed sessions keep `checkpoints/` and `outputs/` this many days by default.
pub const DEFAULT_RETENTION_DAYS: u64 = 14;

/// The cove-lite data directory (default `~/.cove-lite`). Nothing is ever written to
/// the workspace itself.
#[derive(Clone, Debug)]
pub struct DataDir {
    root: PathBuf,
}

impl DataDir {
    /// `~/.cove-lite` (`%USERPROFILE%\.cove-lite` on Windows), if a home is known.
    pub fn default_location() -> Option<PathBuf> {
        let home = if cfg!(windows) {
            std::env::var_os("USERPROFILE").or_else(|| std::env::var_os("HOME"))
        } else {
            std::env::var_os("HOME")
        }?;
        Some(PathBuf::from(home).join(".cove-lite"))
    }

    /// Opens (creating it if needed) the data directory at `root`. A directory created
    /// here is restricted to the current user ([`restrict_to_owner`]).
    pub fn open(root: impl Into<PathBuf>) -> Result<Self> {
        let root = root.into();
        if !root.is_dir() {
            std::fs::create_dir_all(&root)
                .map_err(|err| persist::io_context("create", &root, err))?;
            restrict_to_owner(&root);
        }
        std::fs::create_dir_all(root.join("sessions"))?;
        std::fs::create_dir_all(root.join("locks"))?;
        Ok(Self { root })
    }

    pub fn root(&self) -> &Path {
        &self.root
    }

    pub fn sessions_dir(&self) -> PathBuf {
        self.root.join("sessions")
    }

    pub fn locks_dir(&self) -> PathBuf {
        self.root.join("locks")
    }

    /// The directory paths of session `id` (which need not exist).
    pub fn session(&self, id: &str) -> SessionPaths {
        SessionPaths {
            id: id.to_owned(),
            dir: self.sessions_dir().join(id),
        }
    }

    /// Creates a new, empty session directory with a fresh id
    /// (`YYYYMMDD-HHMMSS-xxxx`, UTC time and a random hex suffix).
    pub fn create_session_dir(&self) -> Result<SessionPaths> {
        for _ in 0..64 {
            let id = new_session_id();
            let paths = self.session(&id);
            match std::fs::create_dir(&paths.dir) {
                Ok(()) => {
                    std::fs::create_dir_all(paths.checkpoints())?;
                    std::fs::create_dir_all(paths.outputs())?;
                    return Ok(paths);
                }
                Err(err) if err.kind() == std::io::ErrorKind::AlreadyExists => continue,
                Err(err) => return Err(persist::io_context("create", &paths.dir, err)),
            }
        }
        Err(Error::Session("could not allocate a session id".into()))
    }

    /// Ids of all session directories, oldest first (ids sort by time).
    pub fn session_ids(&self) -> Result<Vec<String>> {
        let mut ids = Vec::new();
        let entries = match std::fs::read_dir(self.sessions_dir()) {
            Ok(entries) => entries,
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => return Ok(ids),
            Err(err) => return Err(err.into()),
        };
        for entry in entries.flatten() {
            if entry.path().join("state.json").is_file()
                && let Some(name) = entry.file_name().to_str()
            {
                ids.push(name.to_owned());
            }
        }
        ids.sort();
        Ok(ids)
    }

    /// Retention (0004 §1): for every completed (`done`) session last updated more than
    /// `days` days ago, deletes the contents of `checkpoints/` and `outputs/` (which hold
    /// source text); `state.json` and `events.jsonl` stay. Returns the cleaned ids.
    pub fn cleanup_retention(&self, days: u64) -> Result<Vec<String>> {
        let cutoff = util::now_ms().saturating_sub(days * 86_400_000);
        let mut cleaned = Vec::new();
        for id in self.session_ids()? {
            let paths = self.session(&id);
            let Ok(state) = persist::read_json::<TaskState>(&paths.state()) else {
                continue;
            };
            let old = util::parse_utc(&state.updated).is_some_and(|ms| ms < cutoff);
            if state.stage != Stage::Done || !old {
                continue;
            }
            let mut removed = false;
            for dir in [paths.checkpoints(), paths.outputs()] {
                if let Ok(entries) = std::fs::read_dir(&dir) {
                    for entry in entries.flatten() {
                        let path = entry.path();
                        let result = if path.is_dir() {
                            std::fs::remove_dir_all(&path)
                        } else {
                            std::fs::remove_file(&path)
                        };
                        result.map_err(|err| persist::io_context("remove", &path, err))?;
                        removed = true;
                    }
                }
            }
            if removed {
                cleaned.push(id);
            }
        }
        Ok(cleaned)
    }
}

/// Where one session's files live.
#[derive(Clone, Debug)]
pub struct SessionPaths {
    pub id: String,
    pub dir: PathBuf,
}

impl SessionPaths {
    pub fn state(&self) -> PathBuf {
        self.dir.join("state.json")
    }
    pub fn events(&self) -> PathBuf {
        self.dir.join("events.jsonl")
    }
    pub fn checkpoints(&self) -> PathBuf {
        self.dir.join("checkpoints")
    }
    pub fn outputs(&self) -> PathBuf {
        self.dir.join("outputs")
    }
    /// `checkpoints/<op_id>/`.
    pub fn checkpoint(&self, op_id: &str) -> PathBuf {
        self.checkpoints().join(op_id)
    }
}

static ID_COUNTER: AtomicU64 = AtomicU64::new(0);

fn new_session_id() -> String {
    let ms = util::now_ms();
    let nanos = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.subsec_nanos())
        .unwrap_or(0);
    let seed = format!(
        "{ms}:{nanos}:{}:{}",
        std::process::id(),
        ID_COUNTER.fetch_add(1, Ordering::Relaxed)
    );
    let hash = util::hash_bytes(seed.as_bytes());
    format!("{}-{}", util::compact_utc(ms), &hash[7..11])
}

/// Restricts `dir` to the current user: mode `0700` on Unix; on Windows, best effort,
/// `icacls` removes inherited entries and grants only the current user full control
/// (failures are ignored: the directory stays usable with the default ACL).
pub fn restrict_to_owner(dir: &Path) {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let _ = std::fs::set_permissions(dir, std::fs::Permissions::from_mode(0o700));
    }
    #[cfg(windows)]
    {
        let Some(user) = std::env::var_os("USERNAME") else {
            return;
        };
        let mut account = std::ffi::OsString::new();
        if let Some(domain) = std::env::var_os("USERDOMAIN") {
            account.push(domain);
            account.push("\\");
        }
        account.push(user);
        let mut grant = account;
        grant.push(":(OI)(CI)F");
        let _ = std::process::Command::new("icacls")
            .arg(cl_infra::paths::plain(dir))
            .arg("/inheritance:r")
            .arg("/grant:r")
            .arg(grant)
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .status();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn layout_and_ids() {
        let dir = tempfile::tempdir().unwrap();
        let data = DataDir::open(dir.path().join("data")).unwrap();
        let a = data.create_session_dir().unwrap();
        let b = data.create_session_dir().unwrap();
        assert_ne!(a.id, b.id);
        let parts: Vec<&str> = a.id.split('-').collect();
        assert_eq!(parts.len(), 3);
        assert_eq!((parts[0].len(), parts[1].len(), parts[2].len()), (8, 6, 4));
        assert!(a.checkpoints().is_dir() && a.outputs().is_dir());
        // Writable by us after the permission change.
        std::fs::write(data.root().join("probe"), "x").unwrap();
    }

    #[test]
    fn retention_cleans_old_completed_sessions_only() {
        let dir = tempfile::tempdir().unwrap();
        let data = DataDir::open(dir.path().join("data")).unwrap();
        let mut ids = Vec::new();
        for (stage, age_days) in [(Stage::Done, 20), (Stage::Done, 1), (Stage::Stopped, 20)] {
            let paths = data.create_session_dir().unwrap();
            let mut state = TaskState::new("w", "r");
            state.stage = stage;
            state.updated = util::format_utc(util::now_ms() - age_days * 86_400_000);
            persist::atomic_json(&paths.state(), &state).unwrap();
            std::fs::create_dir_all(paths.checkpoint("op-0001")).unwrap();
            std::fs::write(paths.checkpoint("op-0001").join("original"), "x").unwrap();
            std::fs::write(paths.outputs().join("1.txt"), "x").unwrap();
            ids.push(paths);
        }
        let cleaned = data.cleanup_retention(DEFAULT_RETENTION_DAYS).unwrap();
        assert_eq!(cleaned, vec![ids[0].id.clone()]);
        assert!(!ids[0].checkpoint("op-0001").exists());
        assert!(!ids[0].outputs().join("1.txt").exists());
        assert!(ids[0].state().exists());
        assert!(ids[1].checkpoint("op-0001").exists());
        assert!(ids[2].outputs().join("1.txt").exists());
    }
}
