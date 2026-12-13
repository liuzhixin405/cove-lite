using AgentDemo.Cli;
using AgentDemo.Core.Configuration;
using Microsoft.Extensions.Configuration;

// Entry point: load appsettings.json, then hand the command line to CliApp.
var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
    .Build();

var options = configuration.Get<AgentDemoOptions>() ?? new AgentDemoOptions();
configuration.GetSection("Agent").Bind(options.Agent);

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    // The first Ctrl+C asks the run to stop (it still rolls back and writes its end event); the second one kills the process.
    if (!cancellation.IsCancellationRequested)
    {
        eventArgs.Cancel = true;
        cancellation.Cancel();
    }
};

var app = new CliApp(Console.In, Console.Out, options, Path.Combine(AppContext.BaseDirectory, "prompts"));
return await app.RunAsync(args, cancellation.Token);
