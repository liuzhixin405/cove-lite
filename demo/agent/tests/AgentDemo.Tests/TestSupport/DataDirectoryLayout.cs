namespace AgentDemo.Tests.TestSupport;

/// <summary>
/// The file and directory names inside the data directory, as the design fixes them (0001, section 6). The tests keep their own copy on
/// purpose: when the code renames one, the tests fail, because the layout of existing data directories would change.
/// </summary>
public static class DataDirectoryLayout
{
    public const string MemoryFile = "memory.json";
    public const string ExperiencesFile = "experiences.json";
    public const string FeedbackFile = "feedback.jsonl";
    public const string AuditFile = "audit.jsonl";
    public const string SessionsDirectory = "sessions";
    public const string TracesDirectory = "traces";
}
