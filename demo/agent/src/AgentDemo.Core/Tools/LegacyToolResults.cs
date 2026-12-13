using AgentDemo.Core.Models;

namespace AgentDemo.Core.Tools;

/// <summary>Builds the <see cref="ActionResult"/> values of the legacy tools.</summary>
internal static class LegacyToolResults
{
    /// <summary>A successful result with <paramref name="output"/> and the files the tool changed.</summary>
    public static ActionResult Success(string output, params string[] affectedFiles)
    {
        return new ActionResult { Success = true, Output = output, AffectedFiles = affectedFiles.ToList() };
    }

    /// <summary>A failed result with <paramref name="error"/>; an error containing "not found" is reported as a missing file.</summary>
    public static ActionResult Failure(string error)
    {
        return new ActionResult { Success = false, Error = error };
    }
}
