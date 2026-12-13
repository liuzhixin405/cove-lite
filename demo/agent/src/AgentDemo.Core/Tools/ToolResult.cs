namespace AgentDemo.Core.Tools;

/// <summary>Why a tool call failed. Part of the observation the model sees.</summary>
public enum ToolErrorKind
{
    /// <summary>No error.</summary>
    None,

    /// <summary>Arguments missing, of the wrong type, or not allowed.</summary>
    InvalidArguments,

    /// <summary>The file, task or other target does not exist.</summary>
    NotFound,

    /// <summary>The call is outside what the sandbox allows.</summary>
    PermissionDenied,

    /// <summary>The user refused the call.</summary>
    DeniedByUser,

    /// <summary>A guardrail or policy blocked the call.</summary>
    Blocked,

    /// <summary>A temporary problem; trying again may work.</summary>
    Transient,

    /// <summary>Any other failure.</summary>
    Failed
}

/// <summary>The result of one tool call.</summary>
public sealed record ToolResult
{
    /// <summary>Whether the tool did what was asked.</summary>
    public bool Success { get; init; }

    /// <summary>Output text (empty on failure).</summary>
    public string Output { get; init; } = "";

    /// <summary>Error description when <see cref="Success"/> is <c>false</c>.</summary>
    public string? Error { get; init; }

    /// <summary>Kind of error; <see cref="ToolErrorKind.None"/> on success.</summary>
    public ToolErrorKind ErrorKind { get; init; }

    /// <summary>Workspace-relative paths of files the call changed (used for checkpoints and diffs).</summary>
    public IReadOnlyList<string> AffectedFiles { get; init; } = [];

    /// <summary>Creates a successful result.</summary>
    public static ToolResult Ok(string output, IReadOnlyList<string>? affectedFiles = null) =>
        new() { Success = true, Output = output, AffectedFiles = affectedFiles ?? [] };

    /// <summary>Creates a failed result.</summary>
    public static ToolResult Fail(ToolErrorKind kind, string error) =>
        new() { Success = false, Error = error, ErrorKind = kind };

    /// <summary>
    /// Text sent back to the model: the output on success, or <c>ERROR(kind): message</c> on failure.
    /// </summary>
    public string ToObservation() => Success ? Output : $"ERROR({ErrorKind}): {Error}";
}
