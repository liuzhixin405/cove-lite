// Copied from cove src/process/stdio.rs @ c1af460. Removed: `clean_environment` (replaced
// by the allowlist in `crate::env`) and `ManagedChild` (cove's MCP servers). Added:
// `STDIO_HOST_FLAG`.

use std::process::Stdio;

use crate::domain::{Error, Result};

/// The argument that makes the cove-lite binary act as the gated host of
/// [`super::run_argv`]: `cove-lite --internal-stdio-host <program> <args>…`. The binary's
/// `main` must check for it first and exit with [`stdio_host`]'s code.
pub const STDIO_HOST_FLAG: &str = "--internal-stdio-host";

/// The host side of a gated start: waits for the gate byte (sent once this process
/// joined the caller's Job Object / process group), acknowledges it, then runs the
/// program with inherited stdio and returns its exit code.
pub fn stdio_host() -> Result<i32> {
    use std::io::{Read, Write};
    // Only the gate byte is available until this acknowledgement, so stdin cannot
    // buffer bytes that must subsequently be inherited by the real program.
    let mut gate = [0];
    std::io::stdin().read_exact(&mut gate)?;
    if gate != *b"+" {
        return Err(Error::Tool("invalid stdio host gate".into()));
    }
    std::io::stdout().write_all(b"+")?;
    std::io::stdout().flush()?;
    let mut args = std::env::args_os().skip(2);
    let program = args
        .next()
        .ok_or_else(|| Error::Tool("missing stdio command".into()))?;
    let status = std::process::Command::new(program)
        .args(args)
        .stdin(Stdio::inherit())
        .stdout(Stdio::inherit())
        .stderr(Stdio::inherit())
        .status()?;
    Ok(status.code().unwrap_or(1))
}
