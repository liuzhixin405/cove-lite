using System.Text;

namespace AgentDemo.Core.Prompts;

/// <summary>Raised when a template cannot be rendered because variables are missing.</summary>
public sealed class PromptTemplateException : Exception
{
    /// <summary>Creates the exception.</summary>
    public PromptTemplateException(string message) : base(message)
    {
    }
}

/// <summary>
/// A prompt text with <c>{{name}}</c> placeholders. Spaces inside the braces are allowed (<c>{{ name }}</c>);
/// <c>{{{{</c> is an escape for the literal text <c>{{</c>.
/// </summary>
public sealed class PromptTemplate
{
    private readonly string _text;

    /// <summary>Creates a template from <paramref name="text"/>.</summary>
    public PromptTemplate(string text)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <summary>Distinct variable names in order of first appearance.</summary>
    public IReadOnlyList<string> VariableNames
    {
        get
        {
            var names = new List<string>();
            var seen = new HashSet<string>();
            foreach (Token token in Tokenize())
            {
                if (token.Kind == TokenKind.Variable && seen.Add(token.Text))
                {
                    names.Add(token.Text);
                }
            }
            return names;
        }
    }

    /// <summary>
    /// Replaces every placeholder with its value.
    /// Throws <see cref="PromptTemplateException"/> listing all missing variable names (<c>缺少变量：a, b</c>).
    /// </summary>
    public string Render(IReadOnlyDictionary<string, string> variables)
    {
        var result = new StringBuilder();
        var missingNames = new List<string>();
        foreach (Token token in Tokenize())
        {
            switch (token.Kind)
            {
                case TokenKind.Literal:
                    result.Append(token.Text);
                    break;
                case TokenKind.Escape:
                    result.Append("{{");
                    break;
                case TokenKind.Variable:
                    if (variables.TryGetValue(token.Text, out string? value))
                    {
                        result.Append(value);
                    }
                    else if (!missingNames.Contains(token.Text))
                    {
                        missingNames.Add(token.Text);
                    }
                    break;
            }
        }
        if (missingNames.Count > 0)
        {
            throw new PromptTemplateException($"缺少变量：{string.Join(", ", missingNames)}");
        }
        return result.ToString();
    }

    private enum TokenKind
    {
        Literal,
        Escape,
        Variable
    }

    private readonly record struct Token(TokenKind Kind, string Text);

    /// <summary>
    /// Splits the text into runs of plain text, escapes (<c>{{{{</c> gives <c>{{</c>) and variables (<c>{{name}}</c>). A braces
    /// pair that is not a valid variable stays plain text.
    /// </summary>
    private IEnumerable<Token> Tokenize()
    {
        int literalStart = 0;
        int position = 0;
        while (position < _text.Length)
        {
            if (!TryReadSpecialToken(position, out Token specialToken, out int specialLength))
            {
                position++;
                continue;
            }

            if (position > literalStart)
            {
                yield return new Token(TokenKind.Literal, _text[literalStart..position]);
            }

            yield return specialToken;
            position += specialLength;
            literalStart = position;
        }

        if (_text.Length > literalStart)
        {
            yield return new Token(TokenKind.Literal, _text[literalStart..]);
        }
    }

    /// <summary>Reads an escape or a variable that starts at <paramref name="position"/>; <c>false</c> when plain text starts there.</summary>
    private bool TryReadSpecialToken(int position, out Token token, out int length)
    {
        token = default;
        length = 0;
        if (string.CompareOrdinal(_text, position, "{{{{", 0, 4) == 0)
        {
            token = new Token(TokenKind.Escape, "");
            length = 4;
            return true;
        }

        if (string.CompareOrdinal(_text, position, "{{", 0, 2) != 0)
        {
            return false;
        }

        int endIndex = _text.IndexOf("}}", position + 2, StringComparison.Ordinal);
        if (endIndex < 0)
        {
            return false;
        }

        string name = _text[(position + 2)..endIndex].Trim();
        if (name.Length == 0 || !name.All(IsVariableNameCharacter))
        {
            return false;
        }

        token = new Token(TokenKind.Variable, name);
        length = endIndex + 2 - position;
        return true;
    }

    private static bool IsVariableNameCharacter(char character)
    {
        return char.IsLetterOrDigit(character) || character == '_';
    }
}
