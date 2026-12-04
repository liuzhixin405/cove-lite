//! The event log (0004 §5): `events.jsonl`, append only, one JSON event per line. It is
//! for audit, replay and evaluation statistics; `state.json` stays the only source of
//! truth. Every string is passed through the redaction hook before it is written, and
//! observation originals go to `outputs/<seq>.txt` (redacted too), not into the log.

use std::path::PathBuf;

use cl_infra::{Result, persist};
use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::records::ObservationData;
use crate::util;

/// Masks secrets in text before it is persisted (0008 §7).
pub type Redactor = fn(&str) -> String;

/// The default redactor: [`cl_safety::redact::redact`].
pub fn default_redactor() -> Redactor {
    cl_safety::redact::redact
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum EventKind {
    /// Token counts (estimated and server-reported), duration, cache hits, finish reason.
    ModelCall,
    /// The full action JSON including `reason`.
    Action,
    /// A summary and where the original is stored (`outputs/<seq>.txt`); the flat
    /// [`ObservationData`] fields.
    Observation,
    Check,
    Escalation,
    User,
    StateChange,
    /// Operation state machine transitions (0004 §6), keyed by `op_id`.
    Op,
}

/// One line of `events.jsonl`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Event {
    pub seq: u64,
    /// UTC.
    pub t: String,
    pub stage: String,
    pub step: u32,
    pub kind: EventKind,
    pub data: Value,
}

/// Object keys whose values are never logged (API keys, request headers).
const SECRET_KEYS: &[&str] = &[
    "api_key",
    "apikey",
    "authorization",
    "headers",
    "header",
    "x-api-key",
    "cookie",
];

/// Appends events to one session's `events.jsonl`.
#[derive(Debug)]
pub struct EventLog {
    path: PathBuf,
    outputs: PathBuf,
    /// Length of the valid (newline-terminated) part; a torn last line is cut off.
    valid: u64,
    next_seq: u64,
    redact: Redactor,
}

impl EventLog {
    /// Opens the log at `path` (created on first append), saving originals in `outputs`.
    pub fn open(path: PathBuf, outputs: PathBuf, redact: Redactor) -> Result<Self> {
        let (valid, next_seq) = match std::fs::read(&path) {
            Ok(bytes) => {
                let valid = bytes
                    .iter()
                    .rposition(|byte| *byte == b'\n')
                    .map_or(0, |at| at + 1);
                let last = bytes[..valid]
                    .split(|byte| *byte == b'\n')
                    .filter(|line| !line.is_empty())
                    .filter_map(|line| serde_json::from_slice::<Event>(line).ok())
                    .map(|event| event.seq)
                    .max();
                (valid as u64, last.map_or(1, |seq| seq + 1))
            }
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => (0, 1),
            Err(err) => return Err(persist::io_context("read", &path, err)),
        };
        Ok(Self {
            path,
            outputs,
            valid,
            next_seq,
            redact,
        })
    }

    /// The sequence number the next event gets.
    pub fn next_seq(&self) -> u64 {
        self.next_seq
    }

    /// Appends an event (redacted) and returns its sequence number.
    pub fn append(&mut self, stage: &str, step: u32, kind: EventKind, data: Value) -> Result<u64> {
        let seq = self.next_seq;
        let event = Event {
            seq,
            t: util::now_utc(),
            stage: stage.to_owned(),
            step,
            kind,
            data: self.clean(data),
        };
        let mut line = serde_json::to_vec(&event)?;
        line.push(b'\n');
        self.valid = persist::with_lock(&self.path, || {
            persist::append_at(&self.path, self.valid, &line)
        })?;
        self.next_seq += 1;
        Ok(seq)
    }

    /// Logs an observation: the redacted `original` goes to `outputs/<seq>.txt`, the event
    /// carries the flat [`ObservationData`] with `"output": "outputs/<seq>.txt"`.
    pub fn observation(
        &mut self,
        stage: &str,
        step: u32,
        mut data: ObservationData,
        original: &str,
    ) -> Result<u64> {
        let seq = self.next_seq;
        let name = format!("{seq}.txt");
        persist::write_atomic(
            &self.outputs.join(&name),
            (self.redact)(original).as_bytes(),
            true,
        )?;
        data.output = format!("outputs/{name}");
        self.append(stage, step, EventKind::Observation, serde_json::to_value(data)?)
    }

    /// Reads all valid events.
    pub fn read_all(&self) -> Result<Vec<Event>> {
        let bytes = match std::fs::read(&self.path) {
            Ok(bytes) => bytes,
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => return Ok(Vec::new()),
            Err(err) => return Err(err.into()),
        };
        Ok(bytes
            .split(|byte| *byte == b'\n')
            .filter(|line| !line.is_empty())
            .filter_map(|line| serde_json::from_slice(line).ok())
            .collect())
    }

    fn clean(&self, value: Value) -> Value {
        match value {
            Value::String(text) => Value::String((self.redact)(&text)),
            Value::Array(items) => Value::Array(items.into_iter().map(|v| self.clean(v)).collect()),
            Value::Object(map) => Value::Object(
                map.into_iter()
                    .filter(|(key, _)| !SECRET_KEYS.contains(&key.to_ascii_lowercase().as_str()))
                    .map(|(key, v)| (key, self.clean(v)))
                    .collect(),
            ),
            other => other,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn appends_redacts_and_survives_a_torn_line() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("events.jsonl");
        let outputs = dir.path().join("outputs");
        let mut log = EventLog::open(path.clone(), outputs.clone(), default_redactor()).unwrap();
        let data = serde_json::json!({
            "cmd": "curl -H 'Authorization: Bearer abcdefghijklmnop'",
            "headers": {"x": "y"},
            "api_key": "k",
        });
        assert_eq!(
            log.append("execute", 1, EventKind::Action, data).unwrap(),
            1
        );
        let seq = log
            .observation(
                "execute",
                1,
                ObservationData {
                    tool: "edit".into(),
                    error_code: Some("not_found".into()),
                    ..ObservationData::default()
                },
                "token=abcdefghijk123 out",
            )
            .unwrap();
        assert_eq!(seq, 2);
        let saved = std::fs::read_to_string(outputs.join("2.txt")).unwrap();
        assert_eq!(saved, "token=*** out");
        // The observation fields are flat in `data` and read back with the same type.
        let events = log.read_all().unwrap();
        assert_eq!(events[1].data["tool"], "edit");
        assert_eq!(events[1].data["error_code"], "not_found");
        let back: ObservationData = serde_json::from_value(events[1].data.clone()).unwrap();
        assert_eq!(back.output, "outputs/2.txt");
        let text = std::fs::read_to_string(&path).unwrap();
        assert!(!text.contains("abcdefghijklmnop") && !text.contains("headers"));
        assert!(!text.contains("api_key") && text.contains("outputs/2.txt"));
        // A torn append is cut off; numbering continues.
        std::fs::OpenOptions::new()
            .append(true)
            .open(&path)
            .and_then(|mut f| std::io::Write::write_all(&mut f, b"{\"seq\":3,"))
            .unwrap();
        let mut log = EventLog::open(path.clone(), outputs, default_redactor()).unwrap();
        assert_eq!(
            log.append("execute", 1, EventKind::User, Value::Null)
                .unwrap(),
            3
        );
        let events = log.read_all().unwrap();
        assert_eq!(events.iter().map(|e| e.seq).collect::<Vec<_>>(), [1, 2, 3]);
    }
}
