//! Secret redaction for event logs and saved tool outputs (design 0008 §7).
//!
//! Patterns start from cove src/safety/permission/safety.rs `SECRETS` @ c1af460, extended
//! with `Bearer` tokens, more GitHub/AWS/Slack/Google key shapes, private key blocks and
//! credentials embedded in URLs. Matches are replaced through regex captures only, so
//! the result never splits a UTF-8 character.

use std::sync::LazyLock;

use regex::{Captures, Regex};

const MASK: &str = "***";

struct Rule {
    pattern: Regex,
    /// Builds the replacement from the match: keeps a recognizable prefix, masks the rest.
    replace: Replace,
}

type Replace = fn(&Captures<'_>) -> String;

fn keep_prefix(caps: &Captures<'_>) -> String {
    format!("{}{MASK}", &caps["keep"])
}

static RULES: LazyLock<Vec<Rule>> = LazyLock::new(|| {
    let rules: [(&str, Replace); 9] = [
        (
            r"-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----(?:[\s\S]*?-----END (?:[A-Z0-9]+ )*PRIVATE KEY-----|[\s\S]*\z)",
            |_| "[REDACTED PRIVATE KEY]".to_owned(),
        ),
        (
            r"(?i)(?P<keep>\bbearer\s+)[A-Za-z0-9\-._~+/]{8,}=*",
            keep_prefix,
        ),
        (r"(?P<keep>\bsk-)[A-Za-z0-9_\-]{16,}", keep_prefix),
        (r"(?P<keep>\b(?:AKIA|ASIA))[0-9A-Z]{16}\b", keep_prefix),
        (r"(?P<keep>\bgh[pousr]_)[A-Za-z0-9]{30,}", keep_prefix),
        (r"(?P<keep>\bgithub_pat_)[A-Za-z0-9_]{22,}", keep_prefix),
        (r"(?P<keep>\bxox[abposr]-)[A-Za-z0-9-]{10,}", keep_prefix),
        (
            r#"(?i)(?P<keep>(?:api[_-]?key|apikey|secret|token|password|passwd|credential)s?["']?\s*[:=]\s*["']?)[A-Za-z0-9_\-./+=]{8,}"#,
            keep_prefix,
        ),
        (
            r"(?P<keep>[A-Za-z][A-Za-z0-9+.\-]*://[^\s:/@]+:)[^\s@/]+@",
            |caps| format!("{}{MASK}@", &caps["keep"]),
        ),
    ];
    rules
        .into_iter()
        .map(|(pattern, replace)| Rule {
            pattern: Regex::new(pattern).expect("redaction pattern"),
            replace,
        })
        .collect()
});

/// `text` with every recognized secret masked: `sk-***`, `Bearer ***`, `ghp_***`,
/// `api_key=***`, `https://user:***@host`, `[REDACTED PRIVATE KEY]`.
pub fn redact(text: &str) -> String {
    let mut out = text.to_owned();
    for rule in RULES.iter() {
        if rule.pattern.is_match(&out) {
            out = rule
                .pattern
                .replace_all(&out, |caps: &Captures<'_>| (rule.replace)(caps))
                .into_owned();
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn common_key_formats_are_masked() {
        for (text, expected) in [
            (
                "key sk-abcdefghijklmnopqrstuvwxyz0123456789 end",
                "key sk-*** end",
            ),
            ("sk-proj-AbCdEf0123456789_xyz", "sk-***"),
            (
                "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.sig",
                "Authorization: Bearer ***",
            ),
            ("id AKIAABCDEFGHIJKLMNOP.", "id AKIA***."),
            ("ghp_0123456789abcdefghijABCDEFGHIJ012345", "ghp_***"),
            (
                "github_pat_11ABCDEFG0123456789_abcdefghijklmnopqrstuvwxyz",
                "github_pat_***",
            ),
            ("slack xoxb-1234567890-abcdef", "slack xoxb-***"),
            ("API_KEY=abcd1234efgh5678", "API_KEY=***"),
            (r#""password": "hunter22hunter""#, r#""password": "***""#),
            (
                "HTTPS_PROXY=http://alice:s3cret@proxy:8080",
                "HTTPS_PROXY=http://alice:***@proxy:8080",
            ),
        ] {
            assert_eq!(redact(text), expected, "{text}");
        }
    }

    #[test]
    fn private_key_blocks_are_removed_even_when_truncated() {
        let text = "before\n-----BEGIN RSA PRIVATE KEY-----\nMIIEow\nAAAA\n-----END RSA PRIVATE KEY-----\nafter";
        assert_eq!(redact(text), "before\n[REDACTED PRIVATE KEY]\nafter");
        let cut = "x\n-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXk";
        assert_eq!(redact(cut), "x\n[REDACTED PRIVATE KEY]");
    }

    #[test]
    fn ordinary_text_is_unchanged() {
        for text in [
            "cargo test --workspace",
            "task-123 ask-me desk-lamp",
            "the token was rejected",
            "password: short",
            "https://example.com/path?q=1",
            "Bearer",
            "",
        ] {
            assert_eq!(redact(text), text);
        }
    }

    /// `(?i)` folds `k` to the Kelvin sign and `s` to the long s, both wider than one
    /// byte; masking must keep the text valid around them.
    #[test]
    fn wide_case_variants_and_multibyte_text_stay_intact() {
        assert_eq!(
            redact("to\u{212A}en=abcdefghijklmnopqrstuvwxyz"),
            "to\u{212A}en=***"
        );
        assert_eq!(
            redact("\u{17F}ecret: abcdefghijklmnopqrstuvwxyz"),
            "\u{17F}ecret: ***"
        );
        assert_eq!(
            redact("密钥 sk-abcdefghijklmnopqrstuv，请勿泄露"),
            "密钥 sk-***，请勿泄露"
        );
    }
}
