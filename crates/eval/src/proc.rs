//! The single child-process entry point used by the runner.
//!
//! Every command is an argv array (no shell strings), runs with a cleared environment plus an
//! allowlist (0008 §6), a timeout, and has its whole process tree killed on timeout. Keeping
//! this in one function lets the runner switch to `cl-infra`'s process module later.

use std::ffi::OsString;
use std::fs::File;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

use crate::util::{Error, Result};

/// Variables inherited from the runner's environment (case-insensitive on Windows).
/// `CARGO_TARGET_DIR` is deliberately absent: tasks get their own target dir unless the
/// user passes `--env CARGO_TARGET_DIR=...` explicitly.
pub const ENV_ALLOWLIST: &[&str] = &[
    // Windows
    "PATH",
    "PATHEXT",
    "SystemRoot",
    "SystemDrive",
    "windir",
    "ComSpec",
    "TEMP",
    "TMP",
    "USERPROFILE",
    "USERNAME",
    "HOMEDRIVE",
    "HOMEPATH",
    "LOCALAPPDATA",
    "APPDATA",
    "ProgramData",
    "ProgramFiles",
    "ProgramFiles(x86)",
    "ProgramW6432",
    "CommonProgramFiles",
    "CommonProgramFiles(x86)",
    "NUMBER_OF_PROCESSORS",
    "PROCESSOR_ARCHITECTURE",
    "OS",
    // POSIX
    "HOME",
    "USER",
    "LOGNAME",
    "SHELL",
    "TMPDIR",
    "TERM",
    "LANG",
    "TZ",
    "XDG_CONFIG_HOME",
    "XDG_CACHE_HOME",
    "XDG_DATA_HOME",
    // toolchains
    "CARGO_HOME",
    "RUSTUP_HOME",
    "RUSTUP_TOOLCHAIN",
    "GOPATH",
    "GOROOT",
    "GOCACHE",
    "GOMODCACHE",
    "GOFLAGS",
    "GOPROXY",
    "NODE_PATH",
    "JAVA_HOME",
    "SSL_CERT_FILE",
    "SSL_CERT_DIR",
    // MSVC developer prompt
    "INCLUDE",
    "LIB",
    "LIBPATH",
    "VCINSTALLDIR",
    "VSINSTALLDIR",
    "WindowsSdkDir",
];

const SENSITIVE: &[&str] = &[
    "KEY",
    "TOKEN",
    "SECRET",
    "PASSWORD",
    "PASSWD",
    "CREDENTIAL",
    "AUTH",
];

pub fn is_sensitive(name: &str) -> bool {
    let up = name.to_ascii_uppercase();
    SENSITIVE.iter().any(|s| up.contains(s))
}

fn allowed(name: &str) -> bool {
    if name.starts_with("LC_") {
        return true;
    }
    ENV_ALLOWLIST.iter().any(|a| {
        if cfg!(windows) {
            a.eq_ignore_ascii_case(name)
        } else {
            *a == name
        }
    })
}

/// The environment handed to every child process.
#[derive(Debug, Clone, Default)]
pub struct ChildEnv {
    vars: Vec<(OsString, OsString)>,
}

impl ChildEnv {
    /// Allowlisted variables from the current process plus explicit extras, minus sensitive names.
    pub fn from_current(extra: &[(String, String)]) -> ChildEnv {
        let mut env = ChildEnv::default();
        for (k, v) in std::env::vars_os() {
            if let Some(name) = k.to_str()
                && allowed(name)
                && !is_sensitive(name)
            {
                env.vars.push((k.clone(), v));
            }
        }
        for (k, v) in extra {
            env.set(k, v);
        }
        env
    }

    /// Set (or replace) a variable. Sensitive names are dropped.
    pub fn set(&mut self, key: &str, value: impl Into<OsString>) {
        if is_sensitive(key) {
            return;
        }
        self.vars.retain(|(k, _)| {
            let k = k.to_string_lossy();
            if cfg!(windows) {
                !k.eq_ignore_ascii_case(key)
            } else {
                k != key
            }
        });
        self.vars.push((key.into(), value.into()));
    }

    pub fn with(&self, extra: &[(&str, String)]) -> ChildEnv {
        let mut e = self.clone();
        for (k, v) in extra {
            e.set(k, v.clone());
        }
        e
    }

    pub fn get(&self, key: &str) -> Option<&OsString> {
        self.vars
            .iter()
            .find(|(k, _)| k.to_string_lossy().eq_ignore_ascii_case(key))
            .map(|(_, v)| v)
    }

    pub fn names(&self) -> Vec<String> {
        self.vars
            .iter()
            .map(|(k, _)| k.to_string_lossy().into_owned())
            .collect()
    }
}

#[derive(Debug, Clone)]
pub struct CmdRequest<'a> {
    pub argv: &'a [String],
    pub cwd: &'a Path,
    pub env: &'a ChildEnv,
    pub timeout: Duration,
    /// stdout goes here; stderr too unless `stderr_path` is set.
    pub stdout_path: PathBuf,
    pub stderr_path: Option<PathBuf>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct CmdOutcome {
    pub exit_code: Option<i32>,
    pub timed_out: bool,
    pub duration: Duration,
}

impl CmdOutcome {
    pub fn success(&self) -> bool {
        !self.timed_out && self.exit_code == Some(0)
    }
}

/// Run one command. `Err` means it could not be started (infra problem); a non-zero exit or
/// a timeout is reported in `CmdOutcome`.
pub fn run(req: &CmdRequest<'_>) -> Result<CmdOutcome> {
    let Some((program, args)) = req.argv.split_first() else {
        return Err(Error("empty argv".into()));
    };
    if let Some(parent) = req.stdout_path.parent() {
        std::fs::create_dir_all(parent)?;
    }
    let out = File::create(&req.stdout_path)?;
    let err = match &req.stderr_path {
        Some(p) => File::create(p)?,
        None => out.try_clone()?,
    };
    let mut cmd = Command::new(resolve_program(program, req.env));
    cmd.args(args)
        .current_dir(req.cwd)
        .env_clear()
        .envs(req.env.vars.iter().map(|(k, v)| (k, v)))
        .stdin(Stdio::null())
        .stdout(Stdio::from(out))
        .stderr(Stdio::from(err));
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        cmd.process_group(0);
    }
    let start = Instant::now();
    let mut child = cmd.spawn().map_err(|e| {
        Error(format!(
            "failed to start {program:?} in {}: {e}",
            req.cwd.display()
        ))
    })?;
    loop {
        match child.try_wait()? {
            Some(status) => {
                return Ok(CmdOutcome {
                    exit_code: status.code(),
                    timed_out: false,
                    duration: start.elapsed(),
                });
            }
            None if start.elapsed() >= req.timeout => {
                kill_tree(&mut child);
                return Ok(CmdOutcome {
                    exit_code: None,
                    timed_out: true,
                    duration: start.elapsed(),
                });
            }
            None => std::thread::sleep(Duration::from_millis(50)),
        }
    }
}

/// Resolve a bare program name against the child's PATH (and PATHEXT on Windows) so that the
/// lookup does not depend on the runner's own environment.
fn resolve_program(program: &str, env: &ChildEnv) -> PathBuf {
    let p = Path::new(program);
    if p.components().count() > 1 || p.is_absolute() {
        return p.to_path_buf();
    }
    let Some(path) = env.get("PATH") else {
        return p.to_path_buf();
    };
    let exts: Vec<String> = if cfg!(windows) {
        if p.extension().is_some() {
            vec![String::new()]
        } else {
            let pathext = env
                .get("PATHEXT")
                .map(|s| s.to_string_lossy().into_owned())
                .unwrap_or_else(|| ".COM;.EXE;.BAT;.CMD".into());
            // Only real executables: .bat/.cmd would need a shell to run safely.
            pathext
                .split(';')
                .filter(|e| e.eq_ignore_ascii_case(".exe") || e.eq_ignore_ascii_case(".com"))
                .map(|e| e.to_ascii_lowercase())
                .collect()
        }
    } else {
        vec![String::new()]
    };
    for dir in std::env::split_paths(path) {
        for ext in &exts {
            let cand = dir.join(format!("{program}{ext}"));
            if cand.is_file() {
                return cand;
            }
        }
    }
    p.to_path_buf()
}

/// Kill the child and all of its descendants.
pub fn kill_tree(child: &mut Child) {
    let pid = child.id().to_string();
    #[cfg(windows)]
    {
        let root = std::env::var_os("SystemRoot").unwrap_or_else(|| "C:\\Windows".into());
        let taskkill = PathBuf::from(root).join("System32").join("taskkill.exe");
        let _ = Command::new(taskkill)
            .args(["/T", "/F", "/PID", &pid])
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .status();
    }
    #[cfg(unix)]
    {
        let _ = Command::new("kill")
            .args(["-KILL", "--", &format!("-{pid}")])
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .status();
    }
    let _ = child.kill();
    let _ = child.wait();
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sensitive_names_are_dropped() {
        assert!(is_sensitive("OPENAI_API_KEY"));
        assert!(is_sensitive("GITHUB_TOKEN"));
        assert!(!is_sensitive("GOPROXY"));
        let mut e = ChildEnv::default();
        e.set("MY_SECRET", "x");
        e.set("FOO", "1");
        e.set("FOO", "2");
        assert_eq!(e.names(), vec!["FOO".to_string()]);
        assert_eq!(e.get("FOO").unwrap(), "2");
    }

    #[test]
    fn allowlist_is_case_insensitive_on_windows() {
        assert!(allowed("PATH"));
        assert!(allowed("LC_ALL"));
        assert!(!allowed("CARGO_TARGET_DIR"));
        if cfg!(windows) {
            assert!(allowed("Path"));
            assert!(allowed("SYSTEMROOT"));
        }
    }
}
