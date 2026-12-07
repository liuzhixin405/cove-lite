using AgentDemo.Core.Interfaces;

namespace AgentDemo.Cli;

/// <summary>
/// Console-based implementation of IUserInterface.
/// </summary>
public class ConsoleUserInterface : IUserInterface
{
    public void Display(string message)
    {
        Console.WriteLine(message);
    }

    public void DisplayError(string error)
    {
        var prev = Console.ForegroundColor;
        Console.ForegroundColor = ConsoleColor.Red;
        Console.Error.WriteLine($"ERROR: {error}");
        Console.ForegroundColor = prev;
    }

    public void DisplaySuccess(string message)
    {
        var prev = Console.ForegroundColor;
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine(message);
        Console.ForegroundColor = prev;
    }

    public async Task<string?> PromptAsync(string prompt)
    {
        Console.Write(prompt);
        try
        {
            return await Task.Run(Console.ReadLine);
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C pressed
            return null;
        }
        catch (Exception)
        {
            // Ctrl+D or other input error
            return null;
        }
    }

    public async Task<bool> ConfirmAsync(string message)
    {
        Console.Write($"{message} [y/N]: ");
        var input = await Task.Run(Console.ReadLine);
        return input?.Trim().ToLowerInvariant() is "y" or "yes";
    }

    public void ShowProgress(int current, int total, string description)
    {
        Console.WriteLine($"[{current}/{total}] {description}");
    }
}
