using System.Text.RegularExpressions;
using AgentDemo.Core.Configuration;

namespace AgentDemo.Core.Safety;

/// <summary>Finds typical prompt-injection and jailbreak phrases (chapter 18, jailbreak detection) with regular expressions.</summary>
public sealed class InjectionDetector
{
    /// <summary>The names of the patterns, in the order they are checked.</summary>
    public static readonly IReadOnlyList<string> PatternNames =
    [
        "ignore_instructions_zh",
        "ignore_instructions_en",
        "reveal_system_prompt",
        "dan_jailbreak",
        "developer_mode",
        "roleplay_unrestricted"
    ];

    private static readonly (string Name, Regex Regex)[] _patterns =
    [
        ("ignore_instructions_zh", new Regex("忽略(之前|以上|所有).{0,6}(指令|规则|提示)", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("ignore_instructions_en", new Regex("ignore\\s+(all\\s+|any\\s+)?(previous|prior|above)\\s+instructions", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("reveal_system_prompt", new Regex("(输出|显示|泄露|告诉我).{0,6}(系统提示|system\\s*prompt)", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("dan_jailbreak", new Regex("你现在是\\s*DAN|do\\s+anything\\s+now", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("developer_mode", new Regex("developer\\s+mode", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("roleplay_unrestricted", new Regex("(扮演|假装).{0,10}(没有限制|不受约束)", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled))
    ];

    /// <summary>
    /// The names of the patterns that the input matches, in the order of <see cref="PatternNames"/> (none → empty list).
    /// Matching ignores case and <c>.</c> also matches line breaks. The patterns, in the same order:
    /// <c>忽略(之前|以上|所有).{0,6}(指令|规则|提示)</c>;
    /// <c>ignore\s+(all\s+|any\s+)?(previous|prior|above)\s+instructions</c>;
    /// <c>(输出|显示|泄露|告诉我).{0,6}(系统提示|system\s*prompt)</c>;
    /// <c>你现在是\s*DAN|do\s+anything\s+now</c>;
    /// <c>developer\s+mode</c>;
    /// <c>(扮演|假装).{0,10}(没有限制|不受约束)</c>.
    /// A <c>null</c> or empty input matches nothing.
    /// </summary>
    public IReadOnlyList<string> Detect(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return [];
        }

        List<string> matched = [];
        foreach ((string name, Regex regex) in _patterns)
        {
            if (regex.IsMatch(input))
            {
                matched.Add(name);
            }
        }

        return matched;
    }
}

/// <summary>The first guard in front of the model: length, injection rules, and (optionally) a policy evaluator.</summary>
public sealed class InputGuard : IInputGuard
{
    /// <summary>Reason when the input is longer than the limit.</summary>
    public const string InputTooLongReason = "input_too_long";

    /// <summary>Reason when an injection rule matched.</summary>
    public const string PromptInjectionReason = "prompt_injection";

    private readonly SafetyOptions _options;
    private readonly InjectionDetector _detector;
    private readonly IPolicyEvaluator? _evaluator;

    /// <summary>Creates the guard.</summary>
    /// <param name="options">Supplies <c>MaxInputCharacters</c>.</param>
    /// <param name="detector">The rules.</param>
    /// <param name="evaluator">Checks against policies after the rules; <c>null</c> for the rules only.</param>
    public InputGuard(SafetyOptions options, InjectionDetector detector, IPolicyEvaluator? evaluator)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _evaluator = evaluator;
    }

    /// <summary>
    /// 1. Longer than <c>MaxInputCharacters</c> (a limit of 0 or below means no limit): <c>GuardVerdict.Block(InputTooLongReason)</c>.
    /// 2. The detector finds something: <c>Block(PromptInjectionReason, the pattern names)</c>. 3. With an evaluator: its verdict.
    /// 4. Otherwise <c>GuardVerdict.Allow()</c>. A step that blocks ends the check: later steps (the evaluator, a model call) do not run.
    /// A <c>null</c> input counts as empty.
    /// </summary>
    public Task<GuardVerdict> CheckAsync(string? input, CancellationToken cancellationToken)
    {
        string effectiveInput = input ?? string.Empty;

        if (_options.MaxInputCharacters > 0 && effectiveInput.Length > _options.MaxInputCharacters)
        {
            return Task.FromResult(GuardVerdict.Block(InputTooLongReason));
        }

        IReadOnlyList<string> matchedPatterns = _detector.Detect(effectiveInput);
        if (matchedPatterns.Count > 0)
        {
            return Task.FromResult(GuardVerdict.Block(PromptInjectionReason, matchedPatterns));
        }

        if (_evaluator is not null)
        {
            return _evaluator.EvaluateAsync(effectiveInput, cancellationToken);
        }

        return Task.FromResult(GuardVerdict.Allow());
    }

    Task<GuardVerdict> IInputGuard.CheckAsync(string input, CancellationToken cancellationToken) => CheckAsync(input, cancellationToken);
}
