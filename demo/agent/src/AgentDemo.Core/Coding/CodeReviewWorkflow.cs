using System.Text.Json.Serialization;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Prompts;

namespace AgentDemo.Core.Coding;

/// <summary>How serious a finding of a code review is.</summary>
public enum ReviewSeverity
{
    /// <summary>Data loss, security hole or crash: fix before merging.</summary>
    P0,

    /// <summary>Functional error or clear defect: should be fixed.</summary>
    P1,

    /// <summary>Maintainability, naming, style: can wait.</summary>
    P2
}

/// <summary>One problem found in a diff.</summary>
/// <param name="Severity">How serious it is.</param>
/// <param name="File">The file.</param>
/// <param name="Line">The line in the new version of the file; <c>null</c> when not known.</param>
/// <param name="Issue">What is wrong.</param>
/// <param name="Suggestion">How to fix it.</param>
public sealed record ReviewFinding(ReviewSeverity Severity, string File, int? Line, string Issue, string Suggestion);

/// <summary>The outcome of a code review.</summary>
/// <param name="Findings">The final findings, most serious first, then by file and line.</param>
/// <param name="Summary">The findings as text: one heading per severity.</param>
public sealed record CodeReviewResult(IReadOnlyList<ReviewFinding> Findings, string Summary);

/// <summary>
/// Reviews a diff in two rounds (appendix G: critical analysis, then deep reflection, then a summary ordered by priority; chapter 4, reflection).
/// </summary>
public sealed class CodeReviewWorkflow
{
    /// <summary>The prompt template of the review round; variable <c>diff</c>.</summary>
    public const string ReviewerTemplateName = "roles/reviewer";

    /// <summary>The longest diff that is sent to the model, in characters; the rest is cut off.</summary>
    public const int MaximumDiffCharacters = 60000;

    /// <summary>The summary of a diff without anything to review.</summary>
    public const string NothingToReviewText = "没有需要审查的改动";

    /// <summary>The summary when the review found nothing.</summary>
    public const string NoFindingsText = "没有发现问题";

    private readonly PromptLibrary _prompts;
    private readonly StructuredOutputRunner _runner;

    /// <summary>Creates the workflow.</summary>
    /// <param name="model">Writes the review and reflects on it.</param>
    /// <param name="prompts">Provides the template <c>roles/reviewer</c> (variable <c>diff</c>).</param>
    public CodeReviewWorkflow(IChatModel model, PromptLibrary prompts)
    {
        ArgumentNullException.ThrowIfNull(model);
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
        _runner = new StructuredOutputRunner(model);
    }

    /// <summary>
    /// A blank diff gives an empty result with <see cref="NothingToReviewText"/> as summary and does not call the model. A diff longer than
    /// <see cref="MaximumDiffCharacters"/> is cut to that length first. Then <see cref="ReviewCoreAsync"/> finds the findings; they are sorted (severity, file
    /// with ordinal comparison, line with <c>null</c> first) and <see cref="BuildSummary"/> writes the summary; <paramref name="cancellationToken"/> is passed on.
    /// A model that never gives valid JSON throws <see cref="StructuredOutputException"/> (not caught).
    /// </summary>
    public async Task<CodeReviewResult> ReviewAsync(string diff, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(diff))
        {
            return new CodeReviewResult([], NothingToReviewText);
        }

        var truncated = diff.Length > MaximumDiffCharacters;
        var text = truncated ? diff[..MaximumDiffCharacters] : diff;
        var findings = await ReviewCoreAsync(text, cancellationToken);
        var sorted = findings
            .OrderBy(finding => finding.Severity)
            .ThenBy(finding => finding.File, StringComparer.Ordinal)
            .ThenBy(finding => finding.Line ?? 0)
            .ToList();
        return new CodeReviewResult(sorted, BuildSummary(sorted, truncated));
    }

    /// <summary>
    /// The two requests. 1: the messages are one system message, the template <c>roles/reviewer</c> rendered with <c>diff</c> (so the system prompt
    /// contains the diff), and one user message <c>请审查上面的 diff，只输出 JSON 数组。</c>; <see cref="RequestFindingsAsync"/> gives the first findings.
    /// 2 (reflection): the same two messages, then an assistant message with the first findings as JSON (<c>JsonSerializer.Serialize</c> of the
    /// findings with <c>JsonStringEnumConverter</c> and camelCase property names), then a user message that asks the model to look at its findings once more:
    /// remove the false alarms, add what is missing, and give the final JSON array in the same format (<c>只输出 JSON 数组</c>). Returns the findings of
    /// the second request. The model is called exactly twice, also when the first request found nothing.
    /// </summary>
    private async Task<IReadOnlyList<ReviewFinding>> ReviewCoreAsync(string diff, CancellationToken cancellationToken)
    {
        var prompt = _prompts.Get(ReviewerTemplateName).Render(new Dictionary<string, string> { ["diff"] = diff });
        List<ChatMessage> messages = [ChatMessage.System(prompt), ChatMessage.User("请审查上面的 diff，只输出 JSON 数组。")];
        var first = await RequestFindingsAsync(messages, cancellationToken);

        var options = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };
        options.Converters.Add(new JsonStringEnumConverter());
        List<ChatMessage> reflection =
        [
            .. messages,
            ChatMessage.Assistant(System.Text.Json.JsonSerializer.Serialize(first, options)),
            ChatMessage.User("请再检查一遍你给出的发现：删除误报，补充遗漏的问题，然后给出最终的 JSON 数组。格式不变，只输出 JSON 数组。")
        ];
        return await RequestFindingsAsync(reflection, cancellationToken);
    }

    /// <summary>
    /// The text of the findings (already sorted). No findings: <see cref="NoFindingsText"/>. Otherwise one block per severity that has findings, in
    /// the order P0, P1, P2, separated by one blank line; a block is the heading <c>## P0</c> and then one line per finding
    /// <c>- &lt;file&gt;:&lt;line&gt; &lt;issue&gt;（建议：&lt;suggestion&gt;）</c>; a finding without a line is written <c>- &lt;file&gt; &lt;issue&gt;（建议：&lt;suggestion&gt;）</c>; a finding without a
    /// suggestion has no <c>（建议：…）</c> part. When <paramref name="truncated"/> is true the text ends with a blank line and
    /// <c>（diff 超过 60000 字符，已截断，只审查了前 60000 个字符）</c>. No line break at the very end. Line breaks are <c>\n</c>.
    /// </summary>
    private static string BuildSummary(IReadOnlyList<ReviewFinding> findings, bool truncated)
    {
        var blocks = new List<string>();
        foreach (var severity in new[] { ReviewSeverity.P0, ReviewSeverity.P1, ReviewSeverity.P2 })
        {
            var lines = findings
                .Where(finding => finding.Severity == severity)
                .Select(finding =>
                {
                    var place = finding.Line == null ? finding.File : $"{finding.File}:{finding.Line}";
                    var suggestion = string.IsNullOrEmpty(finding.Suggestion) ? "" : $"（建议：{finding.Suggestion}）";
                    return $"- {place} {finding.Issue}{suggestion}";
                })
                .ToList();
            if (lines.Count > 0)
            {
                blocks.Add($"## {severity}\n{string.Join("\n", lines)}");
            }
        }

        var text = blocks.Count == 0 ? NoFindingsText : string.Join("\n\n", blocks);
        return truncated ? $"{text}\n\n（diff 超过 {MaximumDiffCharacters} 字符，已截断，只审查了前 {MaximumDiffCharacters} 个字符）" : text;
    }

    /// <summary>
    /// Sends the messages and reads the reply as a JSON array of findings (<c>severity</c>, <c>file</c>, <c>line</c>, <c>issue</c>, <c>suggestion</c>).
    /// A reply is invalid when it is not an array, a severity is not P0, P1 or P2, or a file or an issue is blank.
    /// </summary>
    private async Task<IReadOnlyList<ReviewFinding>> RequestFindingsAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
    {
        var raw = await _runner.RunAsync<List<RawFinding>>(messages, Validate, cancellationToken);
        return raw.Select(item => new ReviewFinding(item.Severity!.Value, item.File!.Trim(), item.Line, item.Issue!.Trim(), item.Suggestion?.Trim() ?? "")).ToList();
    }

    private static IReadOnlyList<string> Validate(List<RawFinding> findings)
    {
        var errors = new List<string>();
        for (var index = 0; index < findings.Count; index++)
        {
            if (findings[index] == null)
            {
                errors.Add($"第 {index + 1} 条是空的");
                continue;
            }

            // A missing severity must not become the enum's first value (P0), and the converter also accepts numbers such as 7.
            if (findings[index].Severity is not { } severity || !Enum.IsDefined(severity))
            {
                errors.Add($"第 {index + 1} 条的 severity 缺失或不是 P0、P1、P2");
            }

            if (string.IsNullOrWhiteSpace(findings[index].File))
            {
                errors.Add($"第 {index + 1} 条缺少 file");
            }

            if (string.IsNullOrWhiteSpace(findings[index].Issue))
            {
                errors.Add($"第 {index + 1} 条缺少 issue");
            }
        }

        return errors;
    }

    private sealed record RawFinding(
        ReviewSeverity? Severity,
        string? File,
        int? Line,
        string? Issue,
        string? Suggestion);
}
