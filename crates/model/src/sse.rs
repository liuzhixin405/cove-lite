//! SSE decoding and collection of an OpenAI-compatible chat stream.
//!
//! Adapted from cove src/model/provider.rs (`SseDecoder`, `Collector`) @ c1af460,
//! trimmed to the OpenAI protocol and extended with llama.cpp `timings` and
//! `<think>` separation (0006 §6).

use std::time::Instant;

use serde_json::Value;

use crate::error::{ModelError, snippet, stream_error_status};
use crate::usage::{ReasoningSource, ReasoningStats, ReportedUsage, Timings};

const FRAME_LIMIT: usize = 1024 * 1024;
pub(crate) const RESPONSE_LIMIT: usize = 8 * 1024 * 1024;

#[derive(Default)]
pub(crate) struct SseDecoder {
    pending: Vec<u8>,
    data: Vec<u8>,
}

impl SseDecoder {
    /// Feeds bytes; returns the `data:` payload of every completed event.
    pub(crate) fn push(&mut self, bytes: &[u8]) -> Result<Vec<String>, ModelError> {
        self.pending.extend_from_slice(bytes);
        let mut frames = Vec::new();
        let mut consumed = 0;
        while let Some(end) = self.pending[consumed..].iter().position(|b| *b == b'\n') {
            let end = consumed + end;
            let line = self.pending[consumed..end]
                .strip_suffix(b"\r")
                .unwrap_or(&self.pending[consumed..end]);
            if line.is_empty() {
                if !self.data.is_empty() {
                    self.data.pop();
                    frames.push(String::from_utf8(std::mem::take(&mut self.data)).map_err(
                        |_| ModelError::Protocol("invalid UTF-8 in SSE frame".into()),
                    )?);
                }
            } else if let Some(data) = line.strip_prefix(b"data:") {
                let data = data.strip_prefix(b" ").unwrap_or(data);
                if self.data.len() + data.len() > FRAME_LIMIT {
                    return Err(ModelError::Protocol("SSE frame exceeds 1 MiB".into()));
                }
                self.data.extend_from_slice(data);
                self.data.push(b'\n');
            }
            consumed = end + 1;
        }
        self.pending.drain(..consumed);
        if self.pending.len() > FRAME_LIMIT {
            return Err(ModelError::Protocol("SSE line exceeds 1 MiB".into()));
        }
        Ok(frames)
    }

    /// A last event not followed by a blank line (some servers close right after it).
    pub(crate) fn finish(&mut self) -> Option<String> {
        if !self.pending.is_empty() {
            let line = std::mem::take(&mut self.pending);
            let line = line.strip_suffix(b"\r").unwrap_or(&line);
            if let Some(data) = line.strip_prefix(b"data:") {
                self.data
                    .extend_from_slice(data.strip_prefix(b" ").unwrap_or(data));
                self.data.push(b'\n');
            }
        }
        if self.data.is_empty() {
            return None;
        }
        self.data.pop();
        String::from_utf8(std::mem::take(&mut self.data)).ok()
    }
}

/// What a stream delivered so far.
#[derive(Debug)]
pub(crate) enum Delta {
    Content(String),
    Reasoning(String),
}

pub(crate) struct Collector {
    /// Raw content, `<think>` tags included.
    content: String,
    reasoning_field: String,
    pub(crate) finish_reason: Option<String>,
    pub(crate) usage: Option<ReportedUsage>,
    pub(crate) timings: Option<Timings>,
    pub(crate) done: bool,
    pub(crate) first_token_at: Option<Instant>,
    first_content_at: Option<Instant>,
    first_reasoning_at: Option<Instant>,
    think_end_at: Option<Instant>,
}

/// The collected answer with reasoning removed.
#[derive(Debug)]
pub(crate) struct Collected {
    pub(crate) answer: String,
    pub(crate) reasoning: ReasoningStats,
    pub(crate) finish_reason: Option<String>,
    pub(crate) usage: Option<ReportedUsage>,
    pub(crate) timings: Option<Timings>,
    pub(crate) first_token_at: Option<Instant>,
}

impl Collector {
    pub(crate) fn new() -> Self {
        Self {
            content: String::new(),
            reasoning_field: String::new(),
            finish_reason: None,
            usage: None,
            timings: None,
            done: false,
            first_token_at: None,
            first_content_at: None,
            first_reasoning_at: None,
            think_end_at: None,
        }
    }

    /// Accepts one SSE `data:` payload. Returns the text deltas it carried.
    pub(crate) fn accept(&mut self, data: &str) -> Result<Vec<Delta>, ModelError> {
        self.accept_at(data, Instant::now())
    }

    fn accept_at(&mut self, data: &str, now: Instant) -> Result<Vec<Delta>, ModelError> {
        let data = data.trim();
        if data == "[DONE]" {
            self.done = true;
            return Ok(Vec::new());
        }
        let value: Value = serde_json::from_str(data).map_err(|err| {
            ModelError::Protocol(format!("stream frame was not valid JSON ({err})"))
        })?;
        if value.get("error").is_some_and(|e| !e.is_null()) {
            return Err(ModelError::Http {
                status: stream_error_status(&value),
                body: snippet(data),
            });
        }
        if let Some(usage) = value.get("usage").and_then(ReportedUsage::from_value) {
            self.usage = Some(usage);
        }
        if let Some(timings) = value.get("timings").and_then(Timings::from_value) {
            self.timings = Some(timings);
        }
        let mut content_delta = None;
        let mut reasoning_delta = None;
        if let Some(choice) = value["choices"].as_array().and_then(|c| c.first()) {
            let delta = &choice["delta"];
            // `reasoning` is what some newer servers call the field.
            let reasoning = delta["reasoning_content"]
                .as_str()
                .or_else(|| delta["reasoning"].as_str())
                .filter(|s| !s.is_empty());
            if let Some(text) = reasoning {
                self.first_token_at.get_or_insert(now);
                self.first_reasoning_at.get_or_insert(now);
                self.reasoning_field.push_str(text);
                reasoning_delta = Some(text.to_owned());
            }
            if let Some(text) = delta["content"].as_str().filter(|s| !s.is_empty()) {
                self.first_token_at.get_or_insert(now);
                self.first_content_at.get_or_insert(now);
                let tail_from = self.content.len().saturating_sub(7);
                self.content.push_str(text);
                if self.think_end_at.is_none() {
                    let mut from = tail_from;
                    while !self.content.is_char_boundary(from) {
                        from -= 1;
                    }
                    if self.content[from..].contains("</think>") {
                        self.think_end_at = Some(now);
                    }
                }
                content_delta = Some(text.to_owned());
            }
            if let Some(reason) = choice["finish_reason"].as_str() {
                self.finish_reason = Some(reason.to_owned());
            }
        }
        if self.content.len() + self.reasoning_field.len() > RESPONSE_LIMIT {
            return Err(ModelError::Protocol("response exceeds 8 MiB".into()));
        }
        Ok(reasoning_delta
            .map(Delta::Reasoning)
            .into_iter()
            .chain(content_delta.map(Delta::Content))
            .collect())
    }

    pub(crate) fn finish(self, end: Instant) -> Collected {
        let (answer, tag_reasoning) = split_think(&self.content);
        let mut reasoning = ReasoningStats::default();
        if !self.reasoning_field.is_empty() {
            reasoning.source = ReasoningSource::Field;
            reasoning.chars = self.reasoning_field.chars().count();
            if let Some(start) = self.first_reasoning_at {
                let stop = self.first_content_at.filter(|t| *t >= start).unwrap_or(end);
                reasoning.duration_ms = millis(stop - start);
            }
        }
        if let Some(think) = tag_reasoning {
            reasoning.source = ReasoningSource::Tags;
            reasoning.chars += think.chars().count();
            if let Some(start) = self.first_content_at {
                let stop = self.think_end_at.unwrap_or(end);
                reasoning.duration_ms += millis(stop.saturating_duration_since(start));
            }
        }
        Collected {
            answer,
            reasoning,
            finish_reason: self.finish_reason,
            usage: self.usage,
            timings: self.timings,
            first_token_at: self.first_token_at,
        }
    }
}

pub(crate) fn millis(duration: std::time::Duration) -> u64 {
    u64::try_from(duration.as_millis()).unwrap_or(u64::MAX)
}

/// Splits `<think>…</think>` reasoning off the content.
///
/// Rules:
/// - content that starts (after whitespace) with `<think>` is reasoning up to the first
///   `</think>`; unclosed, all of it is reasoning and the answer is empty;
/// - otherwise, a `</think>` whose preceding text does not start with `{` closes an
///   implicit block: templates such as Qwen3's put `<think>` in the generation prompt,
///   so the stream begins inside the reasoning;
/// - anything else is answer, so an action that merely mentions `</think>` survives.
pub fn split_think(content: &str) -> (String, Option<String>) {
    const OPEN: &str = "<think>";
    const CLOSE: &str = "</think>";
    let trimmed = content.trim_start();
    if let Some(rest) = trimmed.strip_prefix(OPEN) {
        return match rest.find(CLOSE) {
            Some(at) => (
                rest[at + CLOSE.len()..].trim_start().to_owned(),
                Some(rest[..at].to_owned()),
            ),
            None => (String::new(), Some(rest.to_owned())),
        };
    }
    if let Some(at) = content.find(CLOSE)
        && !content[..at].trim_start().starts_with('{')
    {
        return (
            content[at + CLOSE.len()..].trim_start().to_owned(),
            Some(content[..at].to_owned()),
        );
    }
    (content.to_owned(), None)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Duration;

    #[test]
    fn decoder_handles_split_lines_crlf_and_multiline_data() {
        let mut decoder = SseDecoder::default();
        assert!(decoder.push(b"data: {\"a\"").unwrap().is_empty());
        assert_eq!(decoder.push(b":1}\r\n\r\n").unwrap(), vec!["{\"a\":1}"]);
        let frames = decoder
            .push(b": comment\nevent: x\ndata: one\ndata: two\n\ndata: [DONE]\n\n")
            .unwrap();
        assert_eq!(frames, vec!["one\ntwo", "[DONE]"]);
        decoder.push(b"data: tail").unwrap();
        assert_eq!(decoder.finish().as_deref(), Some("tail"));
    }

    fn frame(delta: &str) -> String {
        format!(r#"{{"choices":[{{"index":0,"delta":{delta},"finish_reason":null}}]}}"#)
    }

    #[test]
    fn collects_reasoning_field_usage_and_timings() {
        let t0 = Instant::now();
        let mut c = Collector::new();
        c.accept_at(&frame(r#"{"role":"assistant","content":null}"#), t0)
            .unwrap();
        assert!(c.first_token_at.is_none());
        c.accept_at(&frame(r#"{"reasoning_content":"let me "}"#), t0)
            .unwrap();
        c.accept_at(&frame(r#"{"reasoning_content":"think"}"#), t0)
            .unwrap();
        let t1 = t0 + Duration::from_millis(250);
        c.accept_at(&frame(r#"{"content":"{\"action\":"}"#), t1)
            .unwrap();
        c.accept_at(&frame(r#"{"content":"\"done\"}"}"#), t1).unwrap();
        c.accept_at(
            r#"{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"timings":{"cache_n":100,"prompt_n":20,"prompt_ms":50.5,"prompt_per_second":396.0,"predicted_n":12,"predicted_ms":80.0,"predicted_per_second":150.0}}"#,
            t1,
        )
        .unwrap();
        c.accept_at(
            r#"{"choices":[],"usage":{"prompt_tokens":120,"completion_tokens":12,"total_tokens":132,"prompt_tokens_details":{"cached_tokens":100}}}"#,
            t1,
        )
        .unwrap();
        c.accept_at("[DONE]", t1).unwrap();
        assert!(c.done);
        let out = c.finish(t1);
        assert_eq!(out.answer, r#"{"action":"done"}"#);
        assert_eq!(out.reasoning.source, ReasoningSource::Field);
        assert_eq!(out.reasoning.chars, "let me think".len());
        assert_eq!(out.reasoning.duration_ms, 250);
        assert_eq!(out.finish_reason.as_deref(), Some("stop"));
        let usage = out.usage.unwrap();
        assert_eq!(usage.prompt_tokens, Some(120));
        assert_eq!(usage.cached_tokens, Some(100));
        let timings = out.timings.unwrap();
        assert_eq!(timings.cache_n, Some(100));
        assert_eq!(timings.prompt_n, Some(20));
        assert_eq!(timings.predicted_per_second, Some(150.0));
    }

    #[test]
    fn think_tags_split_across_chunks() {
        let t0 = Instant::now();
        let mut c = Collector::new();
        for (i, piece) in ["<thi", "nk>plan it</th", "ink>\n{\"action\":", "\"done\"}"]
            .iter()
            .enumerate()
        {
            let delta = serde_json::json!({ "content": piece }).to_string();
            c.accept_at(&frame(&delta), t0 + Duration::from_millis(100 * i as u64))
                .unwrap();
        }
        let out = c.finish(t0 + Duration::from_secs(1));
        assert_eq!(out.answer, r#"{"action":"done"}"#);
        assert_eq!(out.reasoning.source, ReasoningSource::Tags);
        assert_eq!(out.reasoning.chars, "plan it".len());
        assert_eq!(out.reasoning.duration_ms, 200);
    }

    #[test]
    fn split_think_rules() {
        assert_eq!(
            split_think("  <think>a</think> b"),
            ("b".to_owned(), Some("a".to_owned()))
        );
        assert_eq!(
            split_think("<think>never closed"),
            (String::new(), Some("never closed".to_owned()))
        );
        assert_eq!(
            split_think("implicit\n</think>\n\n{}"),
            ("{}".to_owned(), Some("implicit\n".to_owned()))
        );
        let action = r#"{"action":"write","content":"</think>"}"#;
        assert_eq!(split_think(action), (action.to_owned(), None));
    }

    #[test]
    fn error_frame_becomes_http_error() {
        let mut c = Collector::new();
        let err = c
            .accept(r#"{"error":{"code":500,"message":"boom"}}"#)
            .unwrap_err();
        assert!(matches!(err, ModelError::Http { status: 500, .. }));
        assert!(matches!(
            c.accept("not json"),
            Err(ModelError::Protocol(_))
        ));
    }
}
