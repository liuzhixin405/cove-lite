//! Child-process environment (0008 §6). New for cove-lite: it replaces cove's
//! "inherit everything, strip the API key" (cove src/process/secrets.rs) with an
//! allowlist. A child gets only:
//!
//! 1. the platform base allowlist and the toolchain allowlist,
//! 2. proxy variables, only when [`EnvPolicy::allow_proxy`] is set,
//! 3. the names the user added ([`EnvPolicy::extra`]),
//!
//! and then, last and overriding all of the above, every variable whose name contains
//! `KEY`, `TOKEN`, `SECRET`, `PASSWORD`, `PASSWD`, `CREDENTIAL` or `AUTH`, or is one of
//! the configured API key variables ([`EnvPolicy::api_key_vars`]), is removed.
//! Names match case-insensitively on Windows and exactly on POSIX (`LC_*` is a prefix).

use std::sync::RwLock;

/// Which platform's rules apply.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Platform {
    Windows,
    Posix,
}

impl Platform {
    /// The platform this process runs on.
    pub fn current() -> Self {
        if cfg!(windows) {
            Self::Windows
        } else {
            Self::Posix
        }
    }
}

/// Base allowlist on Windows (matched case-insensitively).
pub const WINDOWS_BASE: &[&str] = &[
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
];

/// Base allowlist on POSIX; `LC_*` stands for every name starting with `LC_`.
pub const POSIX_BASE: &[&str] = &[
    "PATH",
    "HOME",
    "USER",
    "LOGNAME",
    "SHELL",
    "TMPDIR",
    "TERM",
    "LANG",
    "LC_*",
    "TZ",
    "XDG_CONFIG_HOME",
    "XDG_CACHE_HOME",
    "XDG_DATA_HOME",
];

/// Toolchain variables passed on both platforms.
pub const TOOLCHAIN: &[&str] = &[
    "CARGO_HOME",
    "RUSTUP_HOME",
    "RUSTUP_TOOLCHAIN",
    "CARGO_TARGET_DIR",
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
];

/// MSVC developer-prompt variables, Windows only.
pub const WINDOWS_TOOLCHAIN: &[&str] = &[
    "INCLUDE",
    "LIB",
    "LIBPATH",
    "VCINSTALLDIR",
    "VSINSTALLDIR",
    "WindowsSdkDir",
];

/// Proxy variables, passed only when the configuration allows them.
pub const PROXY: &[&str] = &[
    "HTTP_PROXY",
    "HTTPS_PROXY",
    "NO_PROXY",
    "http_proxy",
    "https_proxy",
    "no_proxy",
];

/// Words that make a variable name sensitive (matched case-insensitively, anywhere in
/// the name). The strip wins over every allowlist and the user's additions.
pub const SENSITIVE_WORDS: &[&str] = &[
    "KEY",
    "TOKEN",
    "SECRET",
    "PASSWORD",
    "PASSWD",
    "CREDENTIAL",
    "AUTH",
];

/// What the configuration adds to the built-in rules.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct EnvPolicy {
    /// Extra variable names to pass (project build variables); still subject to the strip.
    pub extra: Vec<String>,
    /// Pass `HTTP_PROXY`/`HTTPS_PROXY`/`NO_PROXY` (and lower case forms).
    pub allow_proxy: bool,
    /// Variables holding the model API key; always removed.
    pub api_key_vars: Vec<String>,
}

impl EnvPolicy {
    /// Whether `name` is removed whatever the allowlists say.
    pub fn is_sensitive(&self, name: &str) -> bool {
        let upper = name.to_ascii_uppercase();
        SENSITIVE_WORDS.iter().any(|word| upper.contains(word))
            || self
                .api_key_vars
                .iter()
                .any(|key| key.eq_ignore_ascii_case(name))
    }
}

/// Whether `name` is allowed by `pattern` (`LC_*`-style trailing wildcard supported).
fn matches(platform: Platform, pattern: &str, name: &str) -> bool {
    let same = |a: &str, b: &str| match platform {
        Platform::Windows => a.eq_ignore_ascii_case(b),
        Platform::Posix => a == b,
    };
    match pattern.strip_suffix('*') {
        Some(prefix) => {
            name.len() >= prefix.len()
                && name.is_char_boundary(prefix.len())
                && same(&name[..prefix.len()], prefix)
        }
        None => same(pattern, name),
    }
}

fn allowed(policy: &EnvPolicy, platform: Platform, name: &str) -> bool {
    let base: &[&str] = match platform {
        Platform::Windows => WINDOWS_BASE,
        Platform::Posix => POSIX_BASE,
    };
    let windows_tools: &[&str] = match platform {
        Platform::Windows => WINDOWS_TOOLCHAIN,
        Platform::Posix => &[],
    };
    let proxy: &[&str] = if policy.allow_proxy { PROXY } else { &[] };
    base.iter()
        .chain(TOOLCHAIN)
        .chain(windows_tools)
        .chain(proxy)
        .copied()
        .chain(policy.extra.iter().map(String::as_str))
        .any(|pattern| matches(platform, pattern, name))
}

/// The environment of a child process on this platform: the variables of `source`
/// that `policy` lets through (see the module docs). Order of `source` is kept; on
/// Windows a name appearing twice in different case is kept once.
pub fn build_child_env(
    policy: &EnvPolicy,
    source: impl IntoIterator<Item = (String, String)>,
) -> Vec<(String, String)> {
    build_child_env_for(Platform::current(), policy, source)
}

/// [`build_child_env`] with the platform's rules chosen explicitly.
pub fn build_child_env_for(
    platform: Platform,
    policy: &EnvPolicy,
    source: impl IntoIterator<Item = (String, String)>,
) -> Vec<(String, String)> {
    let mut out: Vec<(String, String)> = Vec::new();
    for (name, value) in source {
        if name.is_empty() || !allowed(policy, platform, &name) || policy.is_sensitive(&name) {
            continue;
        }
        if out
            .iter()
            .any(|(kept, _)| matches(platform, kept, &name) && !kept.ends_with('*'))
        {
            continue;
        }
        out.push((name, value));
    }
    out
}

static POLICY: RwLock<Option<EnvPolicy>> = RwLock::new(None);

/// Installs the process-wide policy used by [`child_env`] (and so by `process::Argv`,
/// `process::git` and `process::RunOptions::new`). Call once at startup from the config.
pub fn install_policy(policy: EnvPolicy) {
    if let Ok(mut slot) = POLICY.write() {
        *slot = Some(policy);
    }
}

/// The installed policy, or the default (no extras, no proxy, no API key names).
pub fn current_policy() -> EnvPolicy {
    POLICY
        .read()
        .ok()
        .and_then(|slot| slot.clone())
        .unwrap_or_default()
}

/// This process's variables as Unicode pairs (non-Unicode entries are skipped).
pub fn process_vars() -> impl Iterator<Item = (String, String)> {
    std::env::vars_os()
        .filter_map(|(name, value)| Some((name.into_string().ok()?, value.into_string().ok()?)))
}

/// The child environment under the installed policy, from this process's variables.
pub fn child_env() -> Vec<(String, String)> {
    build_child_env(&current_policy(), process_vars())
}

/// `value` with the user and password of a URL (`http://user:pass@host`) masked, for
/// logging proxy variables.
pub fn redact_url(value: &str) -> String {
    let Some(scheme_end) = value.find("://").map(|at| at + 3) else {
        return value.to_owned();
    };
    let rest = &value[scheme_end..];
    let host_end = rest.find(['/', '?', '#']).unwrap_or(rest.len());
    match rest[..host_end].rfind('@') {
        Some(at) => format!("{}***{}", &value[..scheme_end], &rest[at..]),
        None => value.to_owned(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn vars(pairs: &[(&str, &str)]) -> Vec<(String, String)> {
        pairs
            .iter()
            .map(|(k, v)| ((*k).to_owned(), (*v).to_owned()))
            .collect()
    }

    fn names(env: &[(String, String)]) -> Vec<&str> {
        env.iter().map(|(name, _)| name.as_str()).collect()
    }

    #[test]
    fn windows_names_match_case_insensitively() {
        let source = vars(&[
            ("Path", "C:\\bin"),
            ("SYSTEMROOT", "C:\\Windows"),
            ("windir", "C:\\Windows"),
            ("programfiles(x86)", "C:\\PF86"),
            ("Lib", "C:\\lib"),
            ("RANDOM_THING", "x"),
            ("PATH", "duplicate"),
        ]);
        let env = build_child_env_for(Platform::Windows, &EnvPolicy::default(), source.clone());
        assert_eq!(
            names(&env),
            ["Path", "SYSTEMROOT", "windir", "programfiles(x86)", "Lib"]
        );
        // POSIX matching is exact: none of these spellings is on its list but PATH.
        let posix = build_child_env_for(Platform::Posix, &EnvPolicy::default(), source);
        assert_eq!(names(&posix), ["PATH"]);
    }

    #[test]
    fn posix_base_toolchain_and_lc_wildcard() {
        let source = vars(&[
            ("HOME", "/home/me"),
            ("LC_ALL", "C"),
            ("LC_CTYPE", "UTF-8"),
            ("lc_all", "x"),
            ("CARGO_HOME", "/c"),
            ("GOPROXY", "https://proxy.golang.org"),
            ("INCLUDE", "/inc"),
            ("USERPROFILE", "/x"),
        ]);
        let env = build_child_env_for(Platform::Posix, &EnvPolicy::default(), source);
        assert_eq!(
            names(&env),
            ["HOME", "LC_ALL", "LC_CTYPE", "CARGO_HOME", "GOPROXY"]
        );
    }

    #[test]
    fn sensitive_strip_overrides_allowlist_and_extras() {
        let policy = EnvPolicy {
            extra: vec![
                "MY_BUILD_FLAG".into(),
                "GITHUB_TOKEN".into(),
                "AWS_SECRET_ACCESS_KEY".into(),
                "MODEL_ENDPOINT".into(),
            ],
            allow_proxy: false,
            api_key_vars: vec!["MODEL_ENDPOINT".into()],
        };
        let source = vars(&[
            ("MY_BUILD_FLAG", "1"),
            ("GITHUB_TOKEN", "t"),
            ("AWS_SECRET_ACCESS_KEY", "s"),
            ("MODEL_ENDPOINT", "k"),
            ("OPENAI_API_KEY", "k"),
            ("PATH", "/bin"),
        ]);
        for platform in [Platform::Windows, Platform::Posix] {
            let env = build_child_env_for(platform, &policy, source.clone());
            assert_eq!(names(&env), ["MY_BUILD_FLAG", "PATH"], "{platform:?}");
        }
        // A sensitive word inside an allowlisted-by-extra name is stripped in any case.
        let lower = EnvPolicy {
            extra: vec!["my_api_key".into()],
            ..EnvPolicy::default()
        };
        let env = build_child_env_for(Platform::Posix, &lower, vars(&[("my_api_key", "k")]));
        assert!(env.is_empty());
        // Configured API key names match case-insensitively everywhere.
        let named = EnvPolicy {
            extra: vec!["llm_endpoint".into()],
            api_key_vars: vec!["LLM_ENDPOINT".into()],
            ..EnvPolicy::default()
        };
        let env = build_child_env_for(Platform::Posix, &named, vars(&[("llm_endpoint", "k")]));
        assert!(env.is_empty());
    }

    #[test]
    fn proxies_are_passed_only_when_allowed() {
        let source = vars(&[
            ("HTTPS_PROXY", "http://u:p@proxy:8080"),
            ("no_proxy", "localhost"),
            ("PATH", "/bin"),
        ]);
        let off = build_child_env_for(Platform::Posix, &EnvPolicy::default(), source.clone());
        assert_eq!(names(&off), ["PATH"]);
        let policy = EnvPolicy {
            allow_proxy: true,
            ..EnvPolicy::default()
        };
        let on = build_child_env_for(Platform::Posix, &policy, source);
        assert_eq!(names(&on), ["HTTPS_PROXY", "no_proxy", "PATH"]);
        assert_eq!(
            redact_url("http://u:p@proxy:8080/x"),
            "http://***@proxy:8080/x"
        );
        assert_eq!(redact_url("http://proxy:8080"), "http://proxy:8080");
        assert_eq!(redact_url("localhost"), "localhost");
    }
}
