namespace AgentDemo.Core.Reflection;

/// <summary>The producer of the producer–critic pattern (chapter 4, reflection): writes a draft.</summary>
public interface IProducer
{
    /// <summary>
    /// Writes a draft for <paramref name="input"/>: the task in the first round, later the task together with the
    /// previous draft and the critic's issues.
    /// </summary>
    Task<string> ProduceAsync(string input, CancellationToken cancellationToken);
}
