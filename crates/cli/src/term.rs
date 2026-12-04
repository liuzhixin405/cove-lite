//! Simple terminal output (0001: no TUI): stage transitions, one line per action,
//! check results, the final summary or stop report.

use std::io::{BufRead, IsTerminal, Write};

use cl_stage::{Confirm, Say, Ui};

pub struct TerminalUi {
    /// Show the "... calling the model" lines.
    pub verbose: bool,
}

impl Ui for TerminalUi {
    fn say(&mut self, kind: Say, text: &str) {
        if kind == Say::Info && !self.verbose && text.trim_start().starts_with("...") {
            return;
        }
        let mut out = std::io::stdout().lock();
        let _ = match kind {
            Say::Warn => writeln!(out, "warning: {text}"),
            Say::Report => writeln!(out, "\n{text}\n"),
            _ => writeln!(out, "{text}"),
        };
        let _ = out.flush();
    }

    fn confirm(&mut self, question: &str) -> Confirm {
        if !std::io::stdin().is_terminal() {
            return Confirm::No;
        }
        print!("{question} ");
        let _ = std::io::stdout().flush();
        let mut line = String::new();
        if std::io::stdin().lock().read_line(&mut line).is_err() {
            return Confirm::No;
        }
        match line.trim().to_lowercase().as_str() {
            "y" | "yes" => Confirm::Yes,
            "a" | "always" => Confirm::Always,
            _ => Confirm::No,
        }
    }

    fn answer(&mut self, question: &str) -> Option<String> {
        if !std::io::stdin().is_terminal() {
            return None;
        }
        print!("Question: {question}\n> ");
        let _ = std::io::stdout().flush();
        let mut line = String::new();
        std::io::stdin().lock().read_line(&mut line).ok()?;
        let line = line.trim();
        (!line.is_empty()).then(|| line.to_owned())
    }
}
