// Copied from cove src/domain.rs @ c1af460 (subset). Kept: `Error` (only the variants the
// copied infrastructure uses), `Result`, and `Progress` (live output for `process`).
// Removed: messages, blocks, providers, prompts, events and every other model/UI type;
// `Progress` now sends its own small `ProgressEvent` instead of cove's `Event`.

use tokio::sync::mpsc;

pub type Result<T> = std::result::Result<T, Error>;

/// Errors of the infrastructure layer.
#[derive(Debug, thiserror::Error)]
pub enum Error {
    /// The operation was cancelled (user interrupt, stage timeout, task stopped).
    #[error("已取消")]
    Cancelled,
    /// A tool or child process failed in a way the model may read.
    #[error("{0}")]
    Tool(String),
    /// Persisted state could not be read or written as expected.
    #[error("{0}")]
    Session(String),
    /// A workspace file or path problem (including boundary violations).
    #[error("工作区：{0}")]
    Workspace(String),
    #[error(transparent)]
    Io(#[from] std::io::Error),
    #[error(transparent)]
    Json(#[from] serde_json::Error),
}

/// What [`Progress`] forwards while a command runs.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum ProgressEvent {
    /// One line of live command output; the final result is returned separately.
    Output { line: String, stderr: bool },
    /// Status-row text (`<label> · <elapsed> · 活跃`).
    Activity(String),
}

/// Forwards live command output to whoever is displaying it, when attached.
#[derive(Default)]
pub struct Progress {
    sender: std::sync::Mutex<Option<mpsc::Sender<ProgressEvent>>>,
}

impl Progress {
    /// Attach for the duration of a task; detach before awaiting the consumer, or it never ends.
    pub fn attach(&self, sender: Option<mpsc::Sender<ProgressEvent>>) {
        if let Ok(mut current) = self.sender.lock() {
            *current = sender;
        }
    }

    pub async fn line(&self, line: String, stderr: bool) {
        self.send(ProgressEvent::Output { line, stderr }).await;
    }

    /// The status-row text.
    pub async fn activity(&self, text: String) {
        self.send(ProgressEvent::Activity(text)).await;
    }

    async fn send(&self, event: ProgressEvent) {
        let sender = self.sender.lock().ok().and_then(|current| current.clone());
        if let Some(sender) = sender {
            // A closed display must not fail the command itself.
            let _ = sender.send(event).await;
        }
    }
}
