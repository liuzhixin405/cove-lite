//! The workspace lock (0004 §1): `<data dir>/locks/<hash of workspace key>.lock`, holding
//! the owner's pid, process start time and session. One session per workspace may hold
//! it. A lock whose process no longer exists is stale; taking it over first runs crash
//! recovery (0004 §6) on the session that held it, which [`StaleLock::recover_and_take_over`]
//! enforces: there is no way to get a [`WorkspaceLock`] from a stale lock without it.

use std::path::{Path, PathBuf};

use cl_infra::{Error, Result, persist};
use serde::{Deserialize, Serialize};

use crate::{session::Session, store::DataDir, util};

/// What a lock file records.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct LockInfo {
    pub pid: u32,
    /// Creation time of the holding process (ms since the epoch) where the platform
    /// reports it; guards against a reused pid.
    #[serde(default)]
    pub process_start_ms: Option<u64>,
    /// When the lock was taken (UTC).
    pub acquired: String,
    pub session: String,
    pub workspace: String,
    /// Distinguishes holders inside one process.
    pub token: String,
}

/// The result of trying to take the lock.
#[derive(Debug)]
pub enum LockAttempt {
    Acquired(WorkspaceLock),
    /// A live process holds it.
    Busy(LockInfo),
    /// The holder is gone; recover its session before taking over.
    Stale(StaleLock),
}

/// A lock left by a process that no longer exists.
#[derive(Debug)]
pub struct StaleLock {
    path: PathBuf,
    pub holder: LockInfo,
    session: String,
    workspace: String,
}

/// A held workspace lock; released on drop.
#[derive(Debug)]
pub struct WorkspaceLock {
    path: PathBuf,
    info: LockInfo,
    released: bool,
}

/// `locks/<first 16 hex of sha256(workspace key)>.lock`.
pub fn lock_path(data: &DataDir, workspace_key: &str) -> PathBuf {
    let hash = util::hash_bytes(workspace_key.as_bytes());
    data.locks_dir().join(format!("{}.lock", &hash[7..23]))
}

/// Tries to take the lock of `workspace_key` for `session`.
pub fn acquire(data: &DataDir, workspace_key: &str, session: &str) -> Result<LockAttempt> {
    let path = lock_path(data, workspace_key);
    persist::with_lock(&path, || -> Result<LockAttempt> {
        if let Some(holder) = read_info(&path)? {
            if alive(&holder) {
                return Ok(LockAttempt::Busy(holder));
            }
            return Ok(LockAttempt::Stale(StaleLock {
                path: path.clone(),
                holder,
                session: session.to_owned(),
                workspace: workspace_key.to_owned(),
            }));
        }
        write_new(&path, workspace_key, session).map(LockAttempt::Acquired)
    })
}

impl StaleLock {
    /// Runs crash recovery on the session that held the lock (if it still exists), then
    /// takes the lock over. Returns the lock and that session's recovery result (which
    /// may need the user, e.g. a conflict, before the old session is resumed).
    pub fn recover_and_take_over(
        self,
        data: &DataDir,
    ) -> Result<(WorkspaceLock, Option<crate::ops::Recovery>)> {
        let recovery = if data.session(&self.holder.session).state().is_file() {
            let mut previous = Session::open(data, &self.holder.session)?;
            Some(previous.recover()?)
        } else {
            None
        };
        let lock = persist::with_lock(&self.path, || -> Result<WorkspaceLock> {
            match read_info(&self.path)? {
                Some(current) if current != self.holder => Err(Error::Session(format!(
                    "workspace lock changed hands during takeover (now session {})",
                    current.session
                ))),
                _ => write_new(&self.path, &self.workspace, &self.session),
            }
        })?;
        Ok((lock, recovery))
    }
}

impl WorkspaceLock {
    pub fn info(&self) -> &LockInfo {
        &self.info
    }

    /// Releases the lock (also done on drop).
    pub fn release(mut self) -> Result<()> {
        self.release_inner()
    }

    fn release_inner(&mut self) -> Result<()> {
        if self.released {
            return Ok(());
        }
        self.released = true;
        persist::with_lock(&self.path, || -> Result<()> {
            if read_info(&self.path)?.is_some_and(|current| current.token == self.info.token) {
                std::fs::remove_file(&self.path)
                    .map_err(|err| persist::io_context("remove", &self.path, err))?;
            }
            Ok(())
        })
    }
}

impl Drop for WorkspaceLock {
    fn drop(&mut self) {
        let _ = self.release_inner();
    }
}

/// Who holds the lock of `workspace_key`, if anyone alive does.
pub fn holder(data: &DataDir, workspace_key: &str) -> Result<Option<LockInfo>> {
    Ok(read_info(&lock_path(data, workspace_key))?.filter(alive))
}

fn read_info(path: &Path) -> Result<Option<LockInfo>> {
    match std::fs::read(path) {
        Ok(bytes) if bytes.is_empty() => Ok(None),
        // An unreadable lock file (torn by a crash) belongs to nobody.
        Ok(bytes) => Ok(serde_json::from_slice(&bytes).ok()),
        Err(err) if err.kind() == std::io::ErrorKind::NotFound => Ok(None),
        Err(err) => Err(persist::io_context("read", path, err)),
    }
}

fn write_new(path: &Path, workspace: &str, session: &str) -> Result<WorkspaceLock> {
    let pid = std::process::id();
    let acquired = util::now_utc();
    let info = LockInfo {
        pid,
        process_start_ms: process_start_ms(pid),
        token: util::hash_bytes(format!("{pid}:{acquired}:{session}:{:p}", &acquired).as_bytes())
            [7..23]
            .to_owned(),
        acquired,
        session: session.to_owned(),
        workspace: workspace.to_owned(),
    };
    persist::write_atomic(path, &serde_json::to_vec(&info)?, true)?;
    Ok(WorkspaceLock {
        path: path.to_path_buf(),
        info,
        released: false,
    })
}

/// Whether the process that wrote `info` still runs (same pid, same start time).
fn alive(info: &LockInfo) -> bool {
    if !pid_alive(info.pid) {
        return false;
    }
    match (info.process_start_ms, process_start_ms(info.pid)) {
        (Some(recorded), Some(now)) => recorded.abs_diff(now) < 2_000,
        _ => true,
    }
}

#[cfg(windows)]
fn with_process<T>(
    pid: u32,
    f: impl FnOnce(windows_sys::Win32::Foundation::HANDLE) -> T,
) -> Option<T> {
    use windows_sys::Win32::{
        Foundation::CloseHandle,
        System::Threading::{OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION},
    };
    // The handle is checked for null and closed before returning.
    unsafe {
        let handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if handle.is_null() {
            return None;
        }
        let result = f(handle);
        CloseHandle(handle);
        Some(result)
    }
}

#[cfg(windows)]
fn pid_alive(pid: u32) -> bool {
    use windows_sys::Win32::{
        Foundation::{ERROR_ACCESS_DENIED, GetLastError, STILL_ACTIVE},
        System::Threading::GetExitCodeProcess,
    };
    let status = with_process(pid, |handle| {
        let mut code = 0_u32;
        // `handle` is a valid process handle for the duration of the call.
        let ok = unsafe { GetExitCodeProcess(handle, &mut code) };
        ok == 0 || code == STILL_ACTIVE as u32
    });
    match status {
        Some(alive) => alive,
        // Exists but belongs to someone we may not query.
        None => (unsafe { GetLastError() }) == ERROR_ACCESS_DENIED,
    }
}

#[cfg(windows)]
fn process_start_ms(pid: u32) -> Option<u64> {
    use windows_sys::Win32::{Foundation::FILETIME, System::Threading::GetProcessTimes};
    with_process(pid, |handle| {
        let zero = FILETIME {
            dwLowDateTime: 0,
            dwHighDateTime: 0,
        };
        let (mut created, mut exited, mut kernel, mut user) = (zero, zero, zero, zero);
        // All out-pointers refer to live locals.
        let ok =
            unsafe { GetProcessTimes(handle, &mut created, &mut exited, &mut kernel, &mut user) };
        (ok != 0).then(|| {
            let ticks =
                (u64::from(created.dwHighDateTime) << 32) | u64::from(created.dwLowDateTime);
            // 100 ns ticks since 1601-01-01.
            (ticks / 10_000).saturating_sub(11_644_473_600_000)
        })
    })
    .flatten()
}

#[cfg(unix)]
fn pid_alive(pid: u32) -> bool {
    let Ok(pid) = libc::pid_t::try_from(pid) else {
        return false;
    };
    // Signal 0 only checks for existence and permission.
    let result = unsafe { libc::kill(pid, 0) };
    result == 0 || std::io::Error::last_os_error().raw_os_error() == Some(libc::EPERM)
}

#[cfg(unix)]
fn process_start_ms(_pid: u32) -> Option<u64> {
    None
}

#[cfg(not(any(unix, windows)))]
fn pid_alive(_pid: u32) -> bool {
    true
}

#[cfg(not(any(unix, windows)))]
fn process_start_ms(_pid: u32) -> Option<u64> {
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    fn dead_pid() -> u32 {
        let mut child = if cfg!(windows) {
            std::process::Command::new("cmd")
                .args(["/C", "exit"])
                .spawn()
        } else {
            std::process::Command::new("true").spawn()
        }
        .unwrap();
        let pid = child.id();
        child.wait().unwrap();
        pid
    }

    #[test]
    fn second_acquire_is_busy_until_released() {
        let dir = tempfile::tempdir().unwrap();
        let data = DataDir::open(dir.path().join("data")).unwrap();
        let LockAttempt::Acquired(lock) = acquire(&data, "c:/w", "s1").unwrap() else {
            panic!("first acquire");
        };
        assert!(matches!(
            acquire(&data, "c:/w", "s2").unwrap(),
            LockAttempt::Busy(info) if info.session == "s1"
        ));
        assert!(matches!(
            acquire(&data, "c:/other", "s2").unwrap(),
            LockAttempt::Acquired(_)
        ));
        assert_eq!(holder(&data, "c:/w").unwrap().unwrap().session, "s1");
        lock.release().unwrap();
        assert!(holder(&data, "c:/w").unwrap().is_none());
        assert!(matches!(
            acquire(&data, "c:/w", "s2").unwrap(),
            LockAttempt::Acquired(_)
        ));
    }

    #[test]
    fn a_dead_holder_is_stale_and_taken_over_after_recovery() {
        let dir = tempfile::tempdir().unwrap();
        let data = DataDir::open(dir.path().join("data")).unwrap();
        let path = lock_path(&data, "c:/w");
        let dead = LockInfo {
            pid: dead_pid(),
            process_start_ms: None,
            acquired: util::now_utc(),
            session: "gone".into(),
            workspace: "c:/w".into(),
            token: "t".into(),
        };
        std::fs::write(&path, serde_json::to_vec(&dead).unwrap()).unwrap();
        let LockAttempt::Stale(stale) = acquire(&data, "c:/w", "s2").unwrap() else {
            panic!("expected stale");
        };
        assert_eq!(stale.holder.session, "gone");
        let (lock, recovery) = stale.recover_and_take_over(&data).unwrap();
        assert!(recovery.is_none());
        assert_eq!(lock.info().session, "s2");
        assert!(matches!(
            acquire(&data, "c:/w", "s3").unwrap(),
            LockAttempt::Busy(_)
        ));
    }
}
