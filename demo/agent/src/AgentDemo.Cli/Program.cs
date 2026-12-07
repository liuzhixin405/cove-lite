using AgentDemo.Cli;
using AgentDemo.Core.Engine;
using AgentDemo.Core.Models;
using AgentDemo.Core.Services;
using AgentDemo.Core.Tools;
using Microsoft.Extensions.Configuration;

// Load configuration from appsettings.json
var config = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
    .Build();

var agentConfig = new AgentConfig();
config.GetSection("Agent").Bind(agentConfig);

var ui = new ConsoleUserInterface();

ui.Display("=== AgentDemo CLI ===");
ui.Display($"Model endpoint: {agentConfig.BaseUrl}");
ui.Display($"Model name: {agentConfig.ModelName}");
ui.Display($"Max steps: {agentConfig.MaxSteps}");
ui.Display("");

// Check model availability
var modelService = new ModelService(agentConfig);
try
{
    var available = await modelService.IsAvailableAsync();
    if (!available)
    {
        ui.DisplayError($"Model service not reachable at {agentConfig.BaseUrl}. Please ensure llama.cpp server is running.");
        return 1;
    }
}
catch (Exception ex)
{
    ui.DisplayError($"Failed to connect to model service: {ex.Message}");
    return 1;
}

ui.DisplaySuccess("Model service is available.");
ui.Display("");

// Interactive multi-turn conversation loop
var conversationHistory = new ConversationHistory();
var systemPrompt = BuildSystemPrompt();
var registry = ToolRegistry.CreateDefault();

while (true)
{
    var task = await ui.PromptAsync("Enter task (or 'exit' to quit): ");
    
    // Handle Ctrl+C/Ctrl+D (null return) and exit commands
    if (task == null)
    {
        ui.Display("\nSession interrupted. Goodbye!");
        break;
    }
    
    if (string.IsNullOrWhiteSpace(task))
    {
        // Empty input - just show prompt again
        continue;
    }
    
    if (task.Trim().ToLowerInvariant() is "exit" or "quit")
    {
        ui.Display("Goodbye!");
        break;
    }

    // Determine if this turn is related to history
    string? historyContext = null;
    if (conversationHistory.IsRelated(task))
    {
        historyContext = conversationHistory.BuildHistoryString();
        ui.Display("[Context: Using conversation history]\n");
    }
    else if (conversationHistory.HasHistory)
    {
        ui.Display("[Context: New topic, history cleared]\n");
        conversationHistory.Clear();
    }

    var loop = new AgentLoop(registry, maxSteps: agentConfig.MaxSteps);
    string? lastAgentResponse = null;

    loop.OnEvent = evt =>
    {
        switch (evt.Type)
        {
            case "step_start":
                ui.Display($"[Step {evt.Step}] Starting...");
                break;
            case "action_end":
                var status = evt.Data.TryGetValue("status", out var s) ? s?.ToString() : "unknown";
                if (status == "failure")
                {
                    var err = evt.Data.TryGetValue("error", out var e) ? e?.ToString() : "unknown error";
                    ui.DisplayError($"[Step {evt.Step}] Action failed: {err}");
                }
                else if (status == "done")
                {
                    var output = evt.Data.TryGetValue("output", out var o) ? o?.ToString() : "";
                    if (!string.IsNullOrEmpty(output))
                    {
                        ui.DisplaySuccess($"[Step {evt.Step}] {output}");
                        lastAgentResponse = output;
                    }
                    else
                    {
                        ui.DisplaySuccess($"[Step {evt.Step}] Action completed (done).");
                        lastAgentResponse = "Task completed.";
                    }
                }
                else
                {
                    ui.Display($"[Step {evt.Step}] Action {status}.");
                }
                break;
            case "completion":
                ui.Display($"[Loop] Agent loop finished.\n");
                break;
        }
    };

    ui.Display("Running agent loop...\n");

    var state = await loop.RunAsync(async ct =>
    {
        var userPrompt = $"{systemPrompt}\n\nTask: {task}\n\nCurrent step: {loop.State.CurrentStep + 1}";
        var response = await modelService.CompleteAsync(userPrompt, historyContext, ct);
        return response;
    }, CancellationToken.None);

    // Record this turn in history
    conversationHistory.AddTurn(task, lastAgentResponse ?? "No response");

    ui.Display($"Session: {state.SessionId}");
    ui.Display($"Steps: {state.CurrentStep}");
    ui.Display($"Actions: {state.TotalActions}\n");

    if (!string.IsNullOrEmpty(state.ErrorMessage))
    {
        ui.DisplayError(state.ErrorMessage);
    }
    else if (state.IsCompleted)
    {
        ui.DisplaySuccess("Task completed successfully.\n");
    }
}

return 0;

static string BuildSystemPrompt()
{
    return """
You are an AI agent that completes tasks by issuing JSON actions.
Available actions:
- {"action":"search","pattern":"regex","path":"optional/path"} - Search files
- {"action":"read","path":"file/path"} - Read a file
- {"action":"write","path":"file/path","content":"file content"} - Write a file
- {"action":"edit","path":"file/path","search":"old text","replace":"new text"} - Edit a file
- {"action":"note","content":"observation"} - Record a note
- {"action":"done","content":"final output"} - Mark task complete

Respond with ONLY a single JSON action object. No other text.
""";
}
