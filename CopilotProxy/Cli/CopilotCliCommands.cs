// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using CopilotProxy.Services;
using Microsoft.Extensions.Logging;

namespace CopilotProxy.Cli;

/// <summary>
/// Implements one-shot commands that use the Copilot backend without starting the HTTP server.
/// </summary>
internal static class CopilotCliCommands
{
    public static Task<int> LoginAsync(
        ProxyOptions options,
        IReadOnlyList<string> arguments,
        bool force,
        CancellationToken cancellationToken)
    {
        return CopilotLogin.RunAsync(options, arguments, force, cancellationToken);
    }

    public static async Task PrintModelsAsync(ProxyOptions options, CancellationToken cancellationToken)
    {
        using var loggerFactory = LoggerFactory.Create(logging => logging
            .AddSimpleConsole()
            .SetMinimumLevel(LogLevelParser.Parse(options.LogLevel)));
        var logger = loggerFactory.CreateLogger<CopilotSdkBackend>();
        var backend = new CopilotSdkBackend(options, logger);

        try
        {
            await backend.StartAsync(cancellationToken);
            var models = await backend.ListModelsAsync(cancellationToken);
            if (models.Count == 0)
            {
                Console.WriteLine("(no models)");
                return;
            }

            Console.WriteLine($"{ "ID",-40} { "Name",-30} { "Vision",-7} { "Reasoning",-9}");
            foreach (var model in models)
            {
                var id = model.Id ?? string.Empty;
                var name = model.Name ?? string.Empty;
                var vision = model.Capabilities?.Supports?.Vision == true ? "yes" : "no";
                var reasoning = model.Capabilities?.Supports?.ReasoningEffort == true ? "yes" : "no";
                Console.WriteLine($"{id,-40} {name,-30} {vision,-7} {reasoning,-9}");
            }
        }
        finally
        {
            await backend.StopAsync();
        }
    }
}
