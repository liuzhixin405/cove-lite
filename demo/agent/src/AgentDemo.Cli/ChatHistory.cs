using AgentDemo.Core.Llm;

namespace AgentDemo.Cli;

/// <summary>What the next chat turn sees of the conversation so far.</summary>
public static class ChatHistory
{
    /// <summary>
    /// The messages to pass as <c>PriorMessages</c> of the next turn: the messages of the finished run without its system
    /// message. A run that kept no messages (a plan, a question back to the user, a failed route) leaves only the user's
    /// task and the answer, so the next turn still knows what was asked.
    /// </summary>
    public static IReadOnlyList<ChatMessage> After(string task, Core.Runtime.RunResult result)
    {
        if (result.Messages.Count == 0)
        {
            return [ChatMessage.User(task), ChatMessage.Assistant(result.FinalAnswer)];
        }

        return result.Messages.Where(message => message.Role != ChatRole.System).ToArray();
    }
}
