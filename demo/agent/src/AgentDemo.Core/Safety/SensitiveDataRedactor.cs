using System.Text.RegularExpressions;

namespace AgentDemo.Core.Safety;

/// <summary>Replaces secrets and personal data in a text by <c>[REDACTED:&lt;kind&gt;]</c> (chapter 18, output filtering; chapter 13, anonymise before a person sees it).</summary>
public sealed class SensitiveDataRedactor
{
    /// <summary>
    /// The kinds, in the order they are applied (the order also decides the order of <c>Kinds</c> in the result), and their patterns:
    /// <c>private_key</c> <c>-----BEGIN [A-Z ]*PRIVATE KEY-----</c> up to the matching <c>-----END [A-Z ]*PRIVATE KEY-----</c> (the whole block, line breaks included), or to the end of the text when there is no END line;
    /// <c>openai_key</c> <c>(?&lt;![A-Za-z0-9])sk-[A-Za-z0-9_-]{20,}</c>;
    /// <c>github_token</c> <c>(?&lt;![A-Za-z0-9])gh[pousr]_[A-Za-z0-9]{36}</c>;
    /// <c>aws_access_key</c> <c>(?&lt;![A-Za-z0-9])AKIA[0-9A-Z]{16}</c>;
    /// <c>bearer_token</c> <c>Bearer\s+[A-Za-z0-9._-]{20,}</c> (ignoring case; the whole match is replaced);
    /// <c>password</c> <c>(password|passwd|pwd|密码)\s*[:=：]\s*(?!\[REDACTED:)\S+</c> (ignoring case; only the value after the separator is replaced, the key and separator stay; a value that is already <c>[REDACTED:…]</c> is skipped);
    /// <c>cn_mobile</c> <c>(?&lt;!\d)1[3-9]\d{9}(?!\d)</c>;
    /// <c>cn_id_card</c> <c>(?&lt;!\d)\d{17}[\dXx](?!\d)</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> KindNames =
    [
        "private_key", "openai_key", "github_token", "aws_access_key", "bearer_token", "password", "cn_mobile", "cn_id_card"
    ];

    private static readonly (string Kind, Regex Regex, bool IsPassword)[] _rules =
    [
        // Without its END line (output cut at its size limit, a line range of a key file) the key runs to the end of the text.
        ("private_key", new Regex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----(?:.*?-----END [A-Z ]*PRIVATE KEY-----|.*)", RegexOptions.Singleline), false),
        ("openai_key", new Regex(@"(?<![A-Za-z0-9])sk-[A-Za-z0-9_-]{20,}"), false),
        ("github_token", new Regex(@"(?<![A-Za-z0-9])gh[pousr]_[A-Za-z0-9]{36}"), false),
        ("aws_access_key", new Regex(@"(?<![A-Za-z0-9])AKIA[0-9A-Z]{16}"), false),
        ("bearer_token", new Regex(@"Bearer\s+[A-Za-z0-9._-]{20,}", RegexOptions.IgnoreCase), false),
        ("password", new Regex(@"(password|passwd|pwd|密码)\s*[:=：]\s*(?!\[REDACTED:)\S+", RegexOptions.IgnoreCase), true),
        ("cn_mobile", new Regex(@"(?<!\d)1[3-9]\d{9}(?!\d)"), false),
        ("cn_id_card", new Regex(@"(?<!\d)\d{17}[\dXx](?!\d)"), false)
    ];

    /// <summary>
    /// Replaces every finding. The replacement is <c>[REDACTED:&lt;kind&gt;]</c>. A <c>null</c> or empty text gives an empty result
    /// without kinds. Redacting a text that was already redacted changes nothing. Text without findings is returned unchanged.
    /// </summary>
    public RedactionResult Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new RedactionResult("", []);
        }

        var result = text;
        var foundKinds = new List<string>();

        foreach (var (kind, regex, isPassword) in _rules)
        {
            if (isPassword)
            {
                var newPassword = regex.Replace(result, match =>
                {
                    var fullMatch = match.Value;
                    var separatorIndex = fullMatch.IndexOfAny([':', '=', '：']);
                    if (separatorIndex < 0)
                    {
                        return fullMatch;
                    }
                    var prefix = fullMatch[..(separatorIndex + 1)];
                    var suffix = fullMatch[(separatorIndex + 1)..];
                    var leadingSpaces = suffix.Length - suffix.TrimStart().Length;
                    return prefix + new string(' ', leadingSpaces) + "[REDACTED:password]";
                });
                if (newPassword != result)
                {
                    result = newPassword;
                    foundKinds.Add(kind);
                }
            }
            else
            {
                var newResult = regex.Replace(result, $"[REDACTED:{kind}]");
                if (newResult != result)
                {
                    result = newResult;
                    foundKinds.Add(kind);
                }
            }
        }

        return new RedactionResult(result, foundKinds);
    }
}
