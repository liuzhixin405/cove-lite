namespace AgentDemo.Core.Models;

/// <summary>
/// Configuration for the agent.
/// </summary>
public class AgentConfig
{
    /// <summary>Base URL for the LLM API.</summary>
    public string BaseUrl { get; set; } = "http://localhost:8080/v1";
    
    /// <summary>Model name to use.</summary>
    public string ModelName { get; set; } = "default";
    
    /// <summary>Maximum number of actions per step.</summary>
    public int MaxActionsPerStep { get; set; } = 10;
    
    /// <summary>Maximum number of steps before forcing completion.</summary>
    public int MaxSteps { get; set; } = 50;
    
    /// <summary>Timeout for model calls in seconds.</summary>
    public int ModelTimeoutSeconds { get; set; } = 60;
    
    /// <summary>Whether to enable verbose logging.</summary>
    public bool Verbose { get; set; } = false;

    /// <summary>Optional API key for the model endpoint.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Fallback context window size in tokens when model info is unavailable.</summary>
    public int ContextWindowTokens { get; set; } = 128000;

    /// <summary>Threshold ratio (0-1) of context window usage that triggers compression. Default 0.8 (80%).</summary>
    public double CompressionThreshold { get; set; } = 0.8;
}