// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Diagnostics;

namespace CopilotProxy.Services;

public sealed record ContentMcpMatch(
    string RouteName,
    AutoRoutingTarget Target,
    int? ContextWindowTokens,
    string ServerName,
    bool Sticky,
    TimeSpan Latency);

public static class ContentMcpMatcher
{
    public static ContentMcpMatch? Match(
        IReadOnlyList<AutoRoutingHistoryMessage> messages,
        AutoRoutingContentOptions options)
    {
        if (options.Routes.All(route => route.McpServers.Length == 0))
        {
            return null;
        }

        var stopwatch = Stopwatch.StartNew();
        var serverNames = messages
            .SelectMany(message => message.ToolCalls ?? [])
            .Select(call => ParseServerName(call.Name))
            .Where(server => server != null)
            .Select(server => server!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = options.Routes
            .SelectMany(route => route.McpServers
                .Select(server => server.Trim())
                .Where(serverNames.Contains)
                .Select(server => new McpCandidate(route, server)))
            .ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }

        var winner = candidates
            .GroupBy(candidate => candidate.Route.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (winner.Length != 1)
        {
            return null;
        }

        stopwatch.Stop();
        var candidate = winner[0]
            .OrderBy(match => match.ServerName, StringComparer.OrdinalIgnoreCase)
            .First();
        return new ContentMcpMatch(
            candidate.Route.Name.Trim(),
            AutoRoutingConfiguration.ParseTarget(candidate.Route.Target, $"content route '{candidate.Route.Name}'"),
            candidate.Route.ContextWindowTokens,
            candidate.ServerName,
            candidate.Route.Sticky,
            stopwatch.Elapsed);
    }

    public static string? ParseServerName(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return null;
        }

        var name = toolName.Trim();
        if (name.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            name = name[5..];
        }

        var separator = name.IndexOf("__", StringComparison.Ordinal);
        if (separator <= 0 || separator == name.Length - 2)
        {
            return null;
        }

        return name[..separator];
    }

    private sealed record McpCandidate(AutoRoutingContentRouteOptions Route, string ServerName);
}
