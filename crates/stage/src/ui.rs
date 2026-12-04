//! The user side of the stage machine (0003 §9): progress lines, confirmations and
//! answers to clarify questions.

/// What kind of line is shown.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Say {
    /// Stage transitions.
    Stage,
    /// One line per model action.
    Action,
    /// The outcome of an action (short).
    Result,
    /// Check runs and results.
    Check,
    Info,
    Warn,
    /// The final summary or stop report (multi-line).
    Report,
}

/// The answer to a confirmation.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Confirm {
    Yes,
    No,
    /// Yes, and the same class for the rest of the session.
    Always,
}

pub trait Ui {
    fn say(&mut self, kind: Say, text: &str);
    /// Asked only in interactive mode.
    fn confirm(&mut self, question: &str) -> Confirm;
    /// Asked only in interactive mode; `None` = no answer.
    fn answer(&mut self, question: &str) -> Option<String>;
}

/// Collects lines; confirmations get a fixed answer. For tests and quiet runs.
#[derive(Debug)]
pub struct RecordingUi {
    pub lines: Vec<(Say, String)>,
    pub confirm_with: Confirm,
    pub answers: Vec<String>,
    pub questions: Vec<String>,
}

impl Default for RecordingUi {
    fn default() -> Self {
        Self {
            lines: Vec::new(),
            confirm_with: Confirm::No,
            answers: Vec::new(),
            questions: Vec::new(),
        }
    }
}

impl RecordingUi {
    pub fn text(&self) -> String {
        self.lines
            .iter()
            .map(|(_, line)| line.as_str())
            .collect::<Vec<_>>()
            .join("\n")
    }
}

impl Ui for RecordingUi {
    fn say(&mut self, kind: Say, text: &str) {
        self.lines.push((kind, text.to_owned()));
    }

    fn confirm(&mut self, question: &str) -> Confirm {
        self.questions.push(question.to_owned());
        self.confirm_with
    }

    fn answer(&mut self, question: &str) -> Option<String> {
        self.questions.push(question.to_owned());
        (!self.answers.is_empty()).then(|| self.answers.remove(0))
    }
}

impl<T: Ui + ?Sized> Ui for &mut T {
    fn say(&mut self, kind: Say, text: &str) {
        (**self).say(kind, text);
    }

    fn confirm(&mut self, question: &str) -> Confirm {
        (**self).confirm(question)
    }

    fn answer(&mut self, question: &str) -> Option<String> {
        (**self).answer(question)
    }
}
