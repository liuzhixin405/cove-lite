using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Chains;

/// <summary>One step of a <see cref="PromptChain"/>; step names are unique within a chain.</summary>
public interface IChainStep
{
    /// <summary>Name of the step; later steps can use its output as the template variable <c>{{name}}</c>.</summary>
    string Name { get; }
}

/// <summary>A step that asks the model.</summary>
/// <param name="Name">Step name, also the variable name of its output.</param>
/// <param name="Template">
/// Prompt text with <c>{{variable}}</c> placeholders (see <see cref="Prompts.PromptTemplate"/>); variables are the
/// chain inputs and the outputs of earlier steps.
/// </param>
/// <param name="Validate">Checks the output; returns error messages, an empty list when the output is fine.</param>
/// <param name="JsonMode">Ask the model for a JSON reply.</param>
public sealed record ChainStep(
    string Name,
    string Template,
    Func<string, IReadOnlyList<string>>? Validate = null,
    bool JsonMode = false) : IChainStep;

/// <summary>A deterministic step written in code (for example parsing or formatting); it does not call the model.</summary>
/// <param name="Name">Step name, also the variable name of its output.</param>
/// <param name="Run">Computes the output from the variables so far; an exception makes the step fail.</param>
public sealed record FunctionStep(string Name, Func<IReadOnlyDictionary<string, string>, string> Run) : IChainStep;

/// <summary>Outcome of <see cref="PromptChain.RunAsync"/>.</summary>
/// <param name="Success">Every step succeeded.</param>
/// <param name="Outputs">Outputs of the steps that succeeded, by step name (the inputs are not included).</param>
/// <param name="FailedStep">Name of the step that failed, or <c>null</c>.</param>
/// <param name="Error">Why it failed, or <c>null</c>.</param>
public sealed record ChainResult(bool Success, IReadOnlyDictionary<string, string> Outputs, string? FailedStep, string? Error);

/// <summary>
/// Prompt chaining (chapter 1): runs steps in the order added, each step seeing the inputs and the outputs of the
/// steps before it. A model step whose output fails validation is retried with the error; a failed step stops the chain.
/// </summary>
public sealed class PromptChain
{
    private readonly IChatModel _model;
    private readonly int _maxAttemptsPerStep;
    private readonly List<IChainStep> _steps = [];

    /// <summary>Creates an empty chain.</summary>
    /// <param name="model">Model used by the <see cref="ChainStep"/> steps.</param>
    /// <param name="maxAttemptsPerStep">Attempts per model step, including the first (at least 1).</param>
    public PromptChain(IChatModel model, int maxAttemptsPerStep = 2)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttemptsPerStep, 1);
        _model = model;
        _maxAttemptsPerStep = maxAttemptsPerStep;
    }

    /// <summary>Adds a model step; a step name used before throws <see cref="ArgumentException"/>.</summary>
    public PromptChain AddStep(ChainStep step)
    {
        return Add(step);
    }

    /// <summary>Adds a code step; a step name used before throws <see cref="ArgumentException"/>.</summary>
    public PromptChain AddFunction(FunctionStep step)
    {
        return Add(step);
    }

    private PromptChain Add(IChainStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (_steps.Any(existing => existing.Name == step.Name))
        {
            throw new ArgumentException($"步骤名重复：{step.Name}");
        }

        _steps.Add(step);
        return this;
    }

    /// <summary>Runs the steps in order and stops at the first one that fails.</summary>
    /// <param name="inputs">Initial template variables.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    public async Task<ChainResult> RunAsync(IReadOnlyDictionary<string, string> inputs, CancellationToken cancellationToken)
    {
        var variables = new Dictionary<string, string>(inputs, StringComparer.Ordinal);
        var outputs = new Dictionary<string, string>();

        foreach (var step in _steps)
        {
            cancellationToken.ThrowIfCancellationRequested();

            StepOutcome outcome = step switch
            {
                ChainStep promptStep => await RunPromptStepAsync(promptStep, variables, cancellationToken),
                FunctionStep functionStep => RunFunctionStep(functionStep, variables),
                _ => throw new InvalidOperationException($"未知步骤类型：{step.GetType()}")
            };

            if (!outcome.Success)
            {
                return new ChainResult(false, outputs, step.Name, outcome.Error);
            }

            variables[step.Name] = outcome.Output!;
            outputs[step.Name] = outcome.Output!;
        }

        return new ChainResult(true, outputs, null, null);
    }

    private sealed record StepOutcome(bool Success, string? Output, string? Error);

    private async Task<StepOutcome> RunPromptStepAsync(ChainStep step, Dictionary<string, string> variables, CancellationToken cancellationToken)
    {
        string prompt;
        try
        {
            prompt = new Prompts.PromptTemplate(step.Template).Render(variables);
        }
        catch (Prompts.PromptTemplateException exception)
        {
            return new StepOutcome(false, null, exception.Message);
        }

        var messages = new List<ChatMessage> { ChatMessage.User(prompt) };
        List<string>? lastErrors = null;

        for (int attempt = 0; attempt < _maxAttemptsPerStep; attempt++)
        {
            var request = new ChatRequest { Messages = [.. messages], JsonMode = step.JsonMode };
            var response = await _model.CompleteAsync(request, cancellationToken);
            var output = response.Content.Trim();

            if (step.Validate is null)
            {
                return new StepOutcome(true, output, null);
            }

            var errors = step.Validate(output);
            if (errors.Count == 0)
            {
                return new StepOutcome(true, output, null);
            }

            lastErrors = [.. errors];
            messages = BuildRetryMessages(prompt, output, errors);
        }

        return new StepOutcome(false, null, string.Join("；", lastErrors!));
    }

    private StepOutcome RunFunctionStep(FunctionStep step, Dictionary<string, string> variables)
    {
        try
        {
            var output = step.Run(variables);
            return new StepOutcome(true, output, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new StepOutcome(false, null, exception.Message);
        }
    }

    private static List<ChatMessage> BuildRetryMessages(string prompt, string previousOutput, IReadOnlyList<string> errors)
    {
        return
        [
            ChatMessage.User(prompt),
            ChatMessage.Assistant(previousOutput),
            ChatMessage.User($"上一次输出未通过校验：{string.Join("；", errors)}。请修正后重新输出。")
        ];
    }
}
