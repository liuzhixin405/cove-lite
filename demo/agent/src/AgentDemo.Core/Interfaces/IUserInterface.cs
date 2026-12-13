namespace AgentDemo.Core.Interfaces;

/// <summary>
/// How the agent talks to the user: messages, errors, progress and the task prompt.
/// </summary>
/// <remarks>
/// 这个文件原本是空的（cove-lite 生成时只创建了文件、没写入内容），导致
/// <c>IUserInterface</c> 不存在、CLI 编译失败；成员按
/// <c>ConsoleUserInterface</c> 的实现和 <c>Program.cs</c> 的调用补全。
/// </remarks>
public interface IUserInterface
{
    /// <summary>Show a normal message.</summary>
    void Display(string message);

    /// <summary>Show an error.</summary>
    void DisplayError(string error);

    /// <summary>Show a success message.</summary>
    void DisplaySuccess(string message);

    /// <summary>Ask the user for a line of input; null when input is not available.</summary>
    Task<string?> PromptAsync(string prompt);

    /// <summary>Ask a yes/no question.</summary>
    Task<bool> ConfirmAsync(string message);

    /// <summary>Report progress of a long step.</summary>
    void ShowProgress(int current, int total, string description);
}
