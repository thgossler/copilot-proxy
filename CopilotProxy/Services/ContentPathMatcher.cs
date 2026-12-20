// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Text.Json;

namespace CopilotProxy.Services;

public sealed record ContentPathMatch(
    string RouteName,
    AutoRoutingTarget Target,
    int? ContextWindowTokens,
    string MatchedPath,
    bool Sticky,
    TimeSpan Latency);

public static class ContentPathMatcher
{
    public static ContentPathMatch? Match(
        IReadOnlyList<AutoRoutingHistoryMessage> messages,
        AutoRoutingContentOptions options)
    {
        if (options.Routes.All(route => route.Paths.Length == 0))
        {
            return null;
        }

        var stopwatch = Stopwatch.StartNew();
        var searchTexts = messages
            .SelectMany(GetSearchTexts)
            .Select(NormalizeSearchText)
            .Where(text => text.Length > 0)
            .ToArray();
        var candidates = new List<PathCandidate>();

        foreach (var route in options.Routes)
        {
            foreach (var configuredPath in route.Paths)
            {
                var normalizedPath = Normalize(configuredPath);
                if (normalizedPath.Length == 0 || !searchTexts.Any(text => ContainsPath(text, normalizedPath)))
                {
                    continue;
                }

                candidates.Add(new PathCandidate(route, normalizedPath));
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        var longestLength = candidates.Max(candidate => candidate.Path.Length);
        var longest = candidates.Where(candidate => candidate.Path.Length == longestLength).ToArray();
        var winner = longest
            .GroupBy(candidate => candidate.Route.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (winner.Length != 1)
        {
            return null;
        }

        stopwatch.Stop();
        var candidate = winner[0].First();
        return new ContentPathMatch(
            candidate.Route.Name.Trim(),
            AutoRoutingConfiguration.ParseTarget(candidate.Route.Target, $"content route '{candidate.Route.Name}'"),
            candidate.Route.ContextWindowTokens,
            candidate.Path,
            candidate.Route.Sticky,
            stopwatch.Elapsed);
    }

    public static string Normalize(string value)
    {
        var normalized = value.Trim().Replace('\\', '/');
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        var hasUncPrefix = normalized.StartsWith("//", StringComparison.Ordinal);
        var prefix = hasUncPrefix ? "//" : string.Empty;
        var remainder = hasUncPrefix ? normalized[2..] : normalized;
        var segments = remainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var result = prefix + string.Join('/', segments);
        if (!hasUncPrefix && normalized.StartsWith('/', StringComparison.Ordinal))
        {
            result = '/' + result;
        }
        var isDriveRoot = normalized.Length >= 3 &&
            char.IsAsciiLetter(normalized[0]) &&
            normalized[1] == ':' &&
            normalized[2] == '/' &&
            normalized[3..].Trim('/').Length == 0;
        if (isDriveRoot)
        {
            result = $"{normalized[0]}:/";
        }

        if (!isDriveRoot && result.Length > 1 && result.EndsWith('/', StringComparison.Ordinal))
        {
            result = result[..^1];
        }
        return result;
    }

    private static string NormalizeSearchText(string value) =>
        value.Trim().Replace('\\', '/');

    private static IEnumerable<string> GetSearchTexts(AutoRoutingHistoryMessage message)
    {
        yield return message.Content;
        foreach (var toolCall in message.ToolCalls ?? [])
        {
            yield return toolCall.Name;
            foreach (var text in GetJsonStrings(toolCall.ArgumentsJson))
            {
                yield return text;
            }
            yield return toolCall.ArgumentsJson;
        }
    }

    private static IEnumerable<string> GetJsonStrings(string value)
    {
        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(value);
        }
        catch (JsonException)
        {
            yield break;
        }

        using (document)
        {
            foreach (var text in GetJsonStrings(document.RootElement))
            {
                yield return text;
            }
        }
    }

    private static IEnumerable<string> GetJsonStrings(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            yield return element.GetString() ?? string.Empty;
            yield break;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var text in GetJsonStrings(item))
                {
                    yield return text;
                }
            }
            yield break;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        foreach (var property in element.EnumerateObject())
        {
            foreach (var text in GetJsonStrings(property.Value))
            {
                yield return text;
            }
        }
    }

    private static bool ContainsPath(string text, string path)
    {
        var comparison = IsWindowsPath(path)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var startIndex = 0;
        while ((startIndex = text.IndexOf(path, startIndex, comparison)) >= 0)
        {
            var beforeMatches = startIndex == 0 || IsBoundaryBefore(text[startIndex - 1]);
            var endIndex = startIndex + path.Length;
            var afterMatches = endIndex == text.Length || IsBoundaryAfter(text[endIndex]);
            if (beforeMatches && (afterMatches || text[endIndex] == '/'))
            {
                return true;
            }
            startIndex += path.Length;
        }
        return false;
    }

    private static bool IsWindowsPath(string path) =>
        path.StartsWith("//", StringComparison.Ordinal) ||
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '/';

    private static bool IsBoundaryBefore(char value) =>
        !char.IsLetterOrDigit(value) && value != '_' && value != '-' && value != '.' && value != ':' && value != '/';

    private static bool IsBoundaryAfter(char value) =>
        !char.IsLetterOrDigit(value) && value != '_' && value != '-' && value != '.';

    private sealed record PathCandidate(AutoRoutingContentRouteOptions Route, string Path);
}
