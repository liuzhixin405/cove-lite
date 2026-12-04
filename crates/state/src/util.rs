//! Small shared helpers: UTC time stamps, content hashes and synchronous git calls.

use std::{
    path::Path,
    time::{Duration, SystemTime, UNIX_EPOCH},
};

use cl_infra::{Error, Result, process::git::Git};
use sha2::{Digest, Sha256};

/// Hash value of a file that does not exist (op targets, 0004 §2).
pub const ABSENT: &str = "absent";
/// Hash value of a dirty file git reports as deleted (task baseline, 0008 §4).
pub const DELETED: &str = "deleted";

/// `sha256:<hex>` of `bytes`.
pub fn hash_bytes(bytes: &[u8]) -> String {
    let digest = Sha256::digest(bytes);
    let mut out = String::with_capacity(7 + 64);
    out.push_str("sha256:");
    for byte in digest {
        out.push_str(&format!("{byte:02x}"));
    }
    out
}

/// [`hash_bytes`] of the file at `path`, or [`ABSENT`] when it does not exist.
pub fn hash_file(path: &Path) -> Result<String> {
    match std::fs::read(path) {
        Ok(bytes) => Ok(hash_bytes(&bytes)),
        Err(err) if err.kind() == std::io::ErrorKind::NotFound => Ok(ABSENT.to_owned()),
        Err(err) => Err(cl_infra::persist::io_context("read", path, err)),
    }
}

/// `root` joined with the `/`-separated relative path `rel`, component by component (a
/// Windows verbatim `\\?\` root does not accept `/`).
pub fn join_rel(root: &Path, rel: &str) -> std::path::PathBuf {
    rel.split('/')
        .filter(|part| !part.is_empty())
        .fold(root.to_path_buf(), |path, part| path.join(part))
}

/// Milliseconds since the Unix epoch.
pub fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or(Duration::ZERO)
        .as_millis() as u64
}

/// The current UTC time as `YYYY-MM-DDTHH:MM:SS.mmmZ` (storage is always UTC, 0004 §2).
pub fn now_utc() -> String {
    format_utc(now_ms())
}

/// `ms` since the epoch as `YYYY-MM-DDTHH:MM:SS.mmmZ`.
pub fn format_utc(ms: u64) -> String {
    let (y, mo, d, h, mi, s) = civil(ms / 1000);
    format!(
        "{y:04}-{mo:02}-{d:02}T{h:02}:{mi:02}:{s:02}.{:03}Z",
        ms % 1000
    )
}

/// Parses what [`format_utc`] writes (milliseconds optional) back to ms since the epoch.
pub fn parse_utc(text: &str) -> Option<u64> {
    let text = text.strip_suffix('Z')?;
    let (date, time) = text.split_once('T')?;
    let mut date = date.split('-').map(|p| p.parse::<i64>().ok());
    let (y, mo, d) = (date.next()??, date.next()??, date.next()??);
    let (time, millis) = match time.split_once('.') {
        Some((time, ms)) => (time, ms.parse::<u64>().ok()?),
        None => (time, 0),
    };
    let mut time = time.split(':').map(|p| p.parse::<i64>().ok());
    let (h, mi, s) = (time.next()??, time.next()??, time.next()??);
    let days = days_from_civil(y, mo, d);
    let secs = days * 86_400 + h * 3600 + mi * 60 + s;
    u64::try_from(secs).ok().map(|secs| secs * 1000 + millis)
}

/// The session id time part, `YYYYMMDD-HHMMSS` (UTC).
pub fn compact_utc(ms: u64) -> String {
    let (y, mo, d, h, mi, s) = civil(ms / 1000);
    format!("{y:04}{mo:02}{d:02}-{h:02}{mi:02}{s:02}")
}

fn civil(secs: u64) -> (i64, i64, i64, i64, i64, i64) {
    let days = (secs / 86_400) as i64;
    let rest = (secs % 86_400) as i64;
    // Howard Hinnant's civil_from_days.
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let y = yoe + era * 400 + i64::from(m <= 2);
    (y, m, d, rest / 3600, rest % 3600 / 60, rest % 60)
}

fn days_from_civil(y: i64, m: i64, d: i64) -> i64 {
    let y = if m <= 2 { y - 1 } else { y };
    let era = y.div_euclid(400);
    let yoe = y - era * 400;
    let mp = if m > 2 { m - 3 } else { m + 9 };
    let doy = (153 * mp + 2) / 5 + d - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146_097 + doe - 719_468
}

/// What a git run printed; `ok` is false for a non-zero exit.
pub struct GitRun {
    pub ok: bool,
    pub stdout: Vec<u8>,
}

/// Runs `git <args>` in `dir` through [`Git`] (fsmonitor off, allowlisted environment)
/// and waits for it. Runs on its own thread with its own runtime, so it works from
/// synchronous code and from inside an async runtime alike. Only failing to start git
/// (or a timeout) is an error.
pub fn git(dir: &Path, args: &[&str]) -> Result<GitRun> {
    let dir = dir.to_path_buf();
    let args: Vec<String> = args.iter().map(|arg| (*arg).to_owned()).collect();
    std::thread::spawn(move || -> Result<GitRun> {
        let runtime = tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()?;
        let cancel = tokio_util::sync::CancellationToken::new();
        let output = runtime.block_on(
            Git::new(&dir)
                .args(&args)
                .limit(256 * 1024 * 1024)
                .output(&cancel),
        )?;
        Ok(GitRun {
            ok: output.ok,
            stdout: output.stdout,
        })
    })
    .join()
    .map_err(|_| Error::Tool("git thread panicked".into()))?
}

/// Where a workspace sits in its git repository.
#[derive(Clone, Debug)]
pub struct GitInfo {
    /// The workspace's path below the repository root, `/`-separated, ending in `/`
    /// (empty when the workspace is the root).
    pub prefix: String,
}

/// `Some` when `root` is inside a git work tree.
pub fn git_info(root: &Path) -> Result<Option<GitInfo>> {
    let run = git(
        root,
        &["rev-parse", "--is-inside-work-tree", "--show-prefix"],
    )?;
    if !run.ok {
        return Ok(None);
    }
    let text = String::from_utf8_lossy(&run.stdout).into_owned();
    let mut lines = text.lines();
    if lines.next().map(str::trim) != Some("true") {
        return Ok(None);
    }
    let prefix = lines.next().unwrap_or("").trim().to_owned();
    Ok(Some(GitInfo { prefix }))
}

/// The commit `HEAD` names, or `None` (no commits yet).
pub fn git_head(root: &Path) -> Result<Option<String>> {
    let run = git(root, &["rev-parse", "--verify", "-q", "HEAD"])?;
    Ok(run
        .ok
        .then(|| String::from_utf8_lossy(&run.stdout).trim().to_owned())
        .filter(|head| !head.is_empty()))
}

/// The bytes of workspace-relative `rel` at `HEAD` as a checkout would write them
/// (`git cat-file --filters`: line-ending and smudge filters applied, so a CRLF checkout
/// stays byte-exact), or `None` when it is not there.
pub fn git_show_head(root: &Path, info: &GitInfo, rel: &str) -> Result<Option<Vec<u8>>> {
    let spec = format!("HEAD:{}{rel}", info.prefix);
    let run = git(root, &["cat-file", "--filters", &spec])?;
    Ok(run.ok.then_some(run.stdout))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn utc_round_trip() {
        let ms = 1_796_355_012_345; // 2026-12-04T03:30:12.345Z
        let text = format_utc(ms);
        assert_eq!(text, "2026-12-04T03:30:12.345Z");
        assert_eq!(parse_utc(&text), Some(ms));
        assert_eq!(compact_utc(ms), "20261204-033012");
        assert_eq!(parse_utc("1970-01-01T00:00:00Z"), Some(0));
    }

    #[test]
    fn hashes() {
        assert_eq!(
            hash_bytes(b""),
            "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
        );
        let dir = tempfile::tempdir().unwrap();
        assert_eq!(hash_file(&dir.path().join("none")).unwrap(), ABSENT);
    }
}
