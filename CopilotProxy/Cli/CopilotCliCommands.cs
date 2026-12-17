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
            .AddConsole(options => options.FormatterName = ProxyConsoleFormatter.FormatterName)
            .AddConsoleFormatter<ProxyConsoleFormatter, Microsoft.Extensions.Logging.Console.ConsoleFormatterOptions>()
            .SetMinimumLevel(LogLevelParser.Parse(options.LogLevel)));
        var rows = new Dictionary<string, CliModelRow>(StringComparer.OrdinalIgnoreCase);
        var backend = new CopilotSdkBackend(options, loggerFactory.CreateLogger<CopilotSdkBackend>());
        var copilotStarted = false;

        try
        {
            if (!options.AutoRouting.RoutingEnabled || AutoRoutingConfiguration.UsesCopilotProvider(options.AutoRouting))
            {
                copilotStarted = true;
                await backend.StartAsync(cancellationToken);
                foreach (var model in await backend.ListModelsAsync(cancellationToken))
                {
                    AddRow(rows, new CliModelRow(
                        "copilot",
                        model.Id ?? model.Name ?? string.Empty,
                        model.Name ?? model.Id ?? string.Empty,
                        model.Capabilities?.Supports?.Vision == true,
                        model.Capabilities?.Supports?.ReasoningEffort == true,
                        model.Capabilities?.Limits?.MaxContextWindowTokens));
                }
            }

            using var customHttpClient = new HttpClient();
            var customBackend = new OpenAiCompatibleChatBackend(
                customHttpClient,
                options,
                loggerFactory.CreateLogger<OpenAiCompatibleChatBackend>());
            foreach (var model in await customBackend.ListModelsAsync(cancellationToken))
            {
                AddRow(rows, new CliModelRow(
                    "custom",
                    model.Id,
                    model.Name,
                    model.Vision,
                    model.Reasoning,
                    model.ContextWindowTokens));
            }

            foreach (var target in AutoRoutingConfiguration.GetConfiguredTargets(options.AutoRouting))
            {
                var provider = target.Provider == AutoRoutingProvider.Custom ? "custom" : "copilot";
                AddRow(rows, new CliModelRow(
                    provider,
                    target.Model,
                    target.Model,
                    null,
                    null,
                    target.ContextWindowTokens));
            }

            if (options.AzureFoundry.IsEnabled)
            {
                foreach (var deployment in options.AzureFoundry.Deployments)
                {
                    AddRow(rows, new CliModelRow("azure-foundry", deployment, deployment, null, null, null));
                }
            }

            if (AutoRoutingConfiguration.HasUsableConfiguration(options.AutoRouting))
            {
                AddRow(rows, new CliModelRow("auto-routing", options.AutoRouting.VirtualModel, options.AutoRouting.VirtualModel, false, false, null));
            }

            if (rows.Count == 0)
            {
                Console.WriteLine("(no models)");
                return;
            }

            var orderedRows = rows.Values
                .OrderBy(row => row.Provider, StringComparer.Ordinal)
                .ThenBy(row => row.Id, StringComparer.Ordinal)
                .ToArray();
            WriteModelTable(orderedRows);
        }
        finally
        {
            if (copilotStarted)
            {
                await backend.StopAsync();
            }
        }
    }

    private static void WriteModelTable(IReadOnlyList<CliModelRow> rows)
    {
        var tableRows = rows.Select(row => new[]
        {
            row.Provider,
            row.Id,
            row.Name,
            FormatCapability(row.Vision),
            FormatCapability(row.Reasoning),
            row.ContextWindowTokens?.ToString() ?? string.Empty
        }).ToList();
        var header = new[] { "Provider", "ID", "Name", "Vision", "Reasoning", "Context" };
        var widths = header.Select((value, column) =>
            Math.Max(value.Length, tableRows.Max(row => row[column].Length))).ToArray();

        WriteTableRow(header, widths);
        foreach (var row in tableRows)
        {
            WriteTableRow(row, widths);
        }
    }

    private static void WriteTableRow(IReadOnlyList<string> values, IReadOnlyList<int> widths)
    {
        for (var index = 0; index < values.Count; index++)
        {
            if (index > 0)
            {
                Console.Write("  ");
            }
            var rightAligned = index == values.Count - 1;
            Console.Write(rightAligned
                ? values[index].PadLeft(widths[index])
                : values[index].PadRight(widths[index]));
        }
        Console.WriteLine();
    }

    private static void AddRow(Dictionary<string, CliModelRow> rows, CliModelRow row)
    {
        if (!string.IsNullOrWhiteSpace(row.Id))
        {
            rows.TryAdd($"{row.Provider}\0{row.Id}", row);
        }
    }

    private static string FormatCapability(bool? value) => value.HasValue ? value.Value ? "yes" : "no" : "?";

    private sealed record CliModelRow(
        string Provider,
        string Id,
        string Name,
        bool? Vision,
        bool? Reasoning,
        long? ContextWindowTokens);
}
