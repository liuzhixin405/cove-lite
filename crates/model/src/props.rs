//! llama.cpp probing (0006 §2/§3, L1, L2): `/props`, `/apply-template`, `/tokenize`.
//!
//! L2 field names are 调研 status, so the response parsers accept every shape that
//! seems plausible; requests send the documented fields.

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

use crate::config::Message;
use crate::error::ModelError;

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct ServerProps {
    /// `default_generation_settings.n_ctx` (L1). With `--parallel N` every slot sees
    /// the full value (unified KV, L9).
    pub n_ctx: usize,
    pub total_slots: Option<u32>,
    pub model_path: Option<String>,
    pub model_alias: Option<String>,
    /// Model path + `n_ctx` (0006 §3); a change means probe again.
    pub fingerprint: String,
    /// User-facing warnings, e.g. several slots.
    pub warnings: Vec<String>,
}

impl ServerProps {
    pub fn parse(value: &Value) -> Result<Self, ModelError> {
        let n_ctx = value
            .pointer("/default_generation_settings/n_ctx")
            .or_else(|| value.get("n_ctx"))
            .and_then(Value::as_u64)
            .and_then(|n| usize::try_from(n).ok())
            .filter(|n| *n > 0)
            .ok_or_else(|| {
                ModelError::Protocol(
                    "/props has no default_generation_settings.n_ctx; is base_url a llama.cpp server?"
                        .into(),
                )
            })?;
        let total_slots = value
            .get("total_slots")
            .and_then(Value::as_u64)
            .and_then(|n| u32::try_from(n).ok());
        let text = |key: &str| value.get(key).and_then(Value::as_str).map(str::to_owned);
        let model_path = text("model_path");
        let model_alias = text("model_alias");
        let mut warnings = Vec::new();
        if let Some(slots) = total_slots.filter(|n| *n > 1) {
            // L9: slots share one unified KV cache and each sees the full n_ctx, but a
            // request on another slot evicts this slot's prefix cache.
            warnings.push(format!(
                "llama.cpp runs {slots} slots: the {n_ctx}-token window is not split, but \
                 requests on other slots evict each other's prefix cache (slower prefill). \
                 Start llama-server with --parallel 1, or pin one id_slot for the session"
            ));
        }
        let fingerprint = format!("{}|{n_ctx}", model_path.as_deref().unwrap_or("?"));
        Ok(Self {
            n_ctx,
            total_slots,
            model_path,
            model_alias,
            fingerprint,
            warnings,
        })
    }
}

/// `POST /apply-template` body (L2).
pub(crate) fn apply_template_body(messages: &[Message], kwargs: Option<Value>) -> Value {
    let mut body = json!({ "messages": messages });
    if let Some(kwargs) = kwargs {
        body["chat_template_kwargs"] = kwargs;
    }
    body
}

/// The rendered prompt: `{"prompt": …}`, `{"text"|"content": …}` or a bare string.
pub fn parse_apply_template(value: &Value) -> Result<String, ModelError> {
    value
        .as_str()
        .or_else(|| value.get("prompt").and_then(Value::as_str))
        .or_else(|| value.get("text").and_then(Value::as_str))
        .or_else(|| value.get("content").and_then(Value::as_str))
        .map(str::to_owned)
        .ok_or_else(|| ModelError::Protocol("/apply-template returned no prompt".into()))
}

/// `POST /tokenize` body: the rendered prompt as chat completions tokenizes it
/// (special tokens parsed; BOS added when the model wants one — to confirm).
pub(crate) fn tokenize_body(prompt: &str) -> Value {
    json!({ "content": prompt, "add_special": true, "parse_special": true })
}

/// Token count from `{"tokens":[ids]}`, `{"tokens":[{"id","piece"}]}` or a bare array.
pub fn parse_tokenize(value: &Value) -> Result<usize, ModelError> {
    value
        .get("tokens")
        .unwrap_or(value)
        .as_array()
        .filter(|tokens| tokens.iter().all(|t| t.is_u64() || t.get("id").is_some()))
        .map(Vec::len)
        .ok_or_else(|| ModelError::Protocol("/tokenize returned no token list".into()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_props_and_warns_on_slots() {
        let value = json!({
            "default_generation_settings": {"params": {}, "n_ctx": 32768},
            "total_slots": 4,
            "model_alias": "qwythos-9b-v2",
            "model_path": "D:\\models\\q.gguf"
        });
        let props = ServerProps::parse(&value).unwrap();
        assert_eq!(props.n_ctx, 32768);
        assert_eq!(props.total_slots, Some(4));
        assert_eq!(props.fingerprint, "D:\\models\\q.gguf|32768");
        assert!(props.warnings[0].contains("--parallel 1"));
        assert!(props.warnings[0].contains("prefix cache"));
        assert!(!props.warnings[0].contains("split the"));
        let single = json!({"default_generation_settings": {"n_ctx": 8192}, "total_slots": 1});
        assert!(ServerProps::parse(&single).unwrap().warnings.is_empty());
        assert!(ServerProps::parse(&json!({"data": []})).is_err());
    }

    #[test]
    fn parses_template_and_token_shapes() {
        assert_eq!(parse_apply_template(&json!({"prompt": "<s>hi"})).unwrap(), "<s>hi");
        assert_eq!(parse_apply_template(&json!("raw")).unwrap(), "raw");
        assert!(parse_apply_template(&json!({})).is_err());
        assert_eq!(parse_tokenize(&json!({"tokens": [1, 2, 3]})).unwrap(), 3);
        assert_eq!(
            parse_tokenize(&json!({"tokens": [{"id": 1, "piece": "a"}, {"id": 2, "piece": [98]}]}))
                .unwrap(),
            2
        );
        assert_eq!(parse_tokenize(&json!([5, 6])).unwrap(), 2);
        assert!(parse_tokenize(&json!({"tokens": "x"})).is_err());
    }

    #[test]
    fn apply_template_body_carries_kwargs() {
        let body = apply_template_body(
            &[Message::user("hi")],
            Some(json!({"enable_thinking": false})),
        );
        assert_eq!(body["messages"][0]["role"], "user");
        assert_eq!(body["chat_template_kwargs"]["enable_thinking"], false);
    }
}
