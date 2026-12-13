namespace AgentDemo.Core.Safety;

/// <summary>Cleans an answer before it is shown (chapter 18, output filtering and post-processing; FAQ: keep the system prompt private).</summary>
public sealed class OutputGuard
{
    /// <summary>What replaces a line of the system prompt that appears in the answer.</summary>
    public const string PromptLeakReplacement = "[已移除：系统提示内容]";

    /// <summary>The answer shown when the model gave none.</summary>
    public const string EmptyOutputText = "（模型没有给出回答）";

    /// <summary>The shortest system prompt line (in characters, after trimming) that counts as a leak when it appears in the answer.</summary>
    public const int MinimumLeakLength = 30;

    private readonly SensitiveDataRedactor _redactor;

    /// <summary>Creates the guard.</summary>
    public OutputGuard(SensitiveDataRedactor redactor)
    {
        _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
    }

    /// <summary>
    /// A <c>null</c> or blank <paramref name="output"/> gives <see cref="EmptyOutputText"/> and the action <c>empty_output</c>.
    /// Otherwise three steps in this order. 1. Sanitise: ANSI escape sequences (<c>\x1B</c> followed by <c>[</c>, parameter characters and a final letter or symbol; or <c>\x1B</c> and one more character)
    /// and every control character except <c>\n</c> and <c>\t</c> are removed; action <c>sanitized</c> when something was removed.
    /// 2. Prompt leak: every line of <paramref name="systemPrompt"/> (split at <c>\n</c>, trimmed) that is at least
    /// <see cref="MinimumLeakLength"/> characters long and appears in the text (ordinal comparison) is replaced by
    /// <see cref="PromptLeakReplacement"/>; action <c>prompt_leak_removed</c> (once). 3. Redact with the redactor; one action
    /// <c>redacted:&lt;kind&gt;</c> per kind found. <c>Changed</c> tells whether the text differs from <paramref name="output"/>.
    /// </summary>
    public OutputGuardResult Check(string? output, string? systemPrompt)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return new OutputGuardResult(EmptyOutputText, true, ["empty_output"]);
        }

        var text = output;
        var actions = new List<string>();

        var sanitized = Sanitize(text);
        if (sanitized != text)
        {
            text = sanitized;
            actions.Add("sanitized");
        }

        if (systemPrompt is not null)
        {
            var leakRemoved = RemovePromptLeak(text, systemPrompt);
            if (leakRemoved != text)
            {
                text = leakRemoved;
                actions.Add("prompt_leak_removed");
            }
        }

        var redactionResult = _redactor.Redact(text);
        text = redactionResult.Text;
        foreach (var kind in redactionResult.Kinds)
        {
            actions.Add($"redacted:{kind}");
        }

        var changed = !string.Equals(text, output, StringComparison.Ordinal);
        return new OutputGuardResult(text, changed, actions);
    }

    private static string Sanitize(string text)
    {
        var result = _ansiEscapeSequenceRegex.Replace(text, "");
        result = _shortEscapeSequenceRegex.Replace(result, "");
        var builder = new System.Text.StringBuilder(result.Length);
        foreach (var character in result)
        {
            if (!char.IsControl(character) || character is '\n' or '\t')
            {
                builder.Append(character);
            }
        }
        return builder.ToString();
    }

    private static string RemovePromptLeak(string text, string systemPrompt)
    {
        var lines = systemPrompt.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length >= MinimumLeakLength)
            .Distinct()
            .OrderByDescending(line => line.Length)
            .ToList();
        var result = text;
        foreach (var line in lines)
        {
            if (result.Contains(line, StringComparison.Ordinal))
            {
                result = result.Replace(line, PromptLeakReplacement);
            }
        }
        return result;
    }

    private static readonly System.Text.RegularExpressions.Regex _ansiEscapeSequenceRegex =
        new("\u001B\\[[0-?]*[ -/]*[@-~]");

    private static readonly System.Text.RegularExpressions.Regex _shortEscapeSequenceRegex =
        new("\u001B.");
}
