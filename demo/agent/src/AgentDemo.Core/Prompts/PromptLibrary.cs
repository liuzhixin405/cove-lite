using System.Text;

namespace AgentDemo.Core.Prompts;

/// <summary>
/// Loads prompt templates by name from <c>&lt;directory&gt;/&lt;name&gt;.md</c>, falling back to built-in defaults.
/// Names may contain sub-folders, for example <c>roles/reviewer</c>.
/// </summary>
public sealed class PromptLibrary
{
    private readonly string? _promptsDirectory;
    private readonly IReadOnlyDictionary<string, string> _builtInDefaults;

    /// <summary>Creates the library.</summary>
    /// <param name="promptsDirectory">Directory with <c>.md</c> prompt files; <c>null</c> to use only defaults.</param>
    /// <param name="builtInDefaults">Default prompt texts by name, used when no file exists.</param>
    public PromptLibrary(string? promptsDirectory, IReadOnlyDictionary<string, string> builtInDefaults)
    {
        _promptsDirectory = promptsDirectory;
        _builtInDefaults = builtInDefaults;
    }

    /// <summary>
    /// Returns the template called <paramref name="name"/>. The file wins over the built-in default.
    /// Throws <see cref="ArgumentException"/> for names that are empty, whitespace-only, rooted paths,
    /// or contain <c>..</c>; throws <see cref="KeyNotFoundException"/> (message contains the name)
    /// when neither a file nor a default exists.
    /// </summary>
    public PromptTemplate Get(string name)
    {
        ValidateName(name);
        if (_promptsDirectory != null)
        {
            string filePath = Path.Combine(_promptsDirectory, name + ".md");
            if (File.Exists(filePath))
            {
                return new PromptTemplate(File.ReadAllText(filePath, Encoding.UTF8));
            }
        }
        if (_builtInDefaults.TryGetValue(name, out string? defaultText))
        {
            return new PromptTemplate(defaultText);
        }
        throw new KeyNotFoundException($"Prompt not found: {name}");
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Name must not be empty or whitespace.", nameof(name));
        }
        if (Path.IsPathRooted(name))
        {
            throw new ArgumentException($"Name must not be a rooted path: {name}", nameof(name));
        }
        if (name.Contains(".."))
        {
            throw new ArgumentException($"Name contains '..': {name}", nameof(name));
        }
    }
}
