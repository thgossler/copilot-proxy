// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CopilotProxy.Services;

public sealed record ContentKeywordMatch(
    string RouteName,
    AutoRoutingTarget Target,
    int? ContextWindowTokens,
    double Confidence,
    IReadOnlyList<string> MatchedKeywords,
    int EditDistance,
    bool Sticky,
    TimeSpan Latency);

public static class ContentKeywordMatcher
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "for", "from", "in", "into", "is", "it",
        "my", "of", "on", "or", "our", "that", "the", "this", "to", "was", "were", "with", "your"
    };

    public static ContentKeywordMatch? Match(string text, AutoRoutingContentOptions options)
    {
        if (options.Routes.All(route => route.Keywords.Length == 0))
        {
            return null;
        }

        var stopwatch = Stopwatch.StartNew();
        var promptTokens = Normalize(text);
        if (promptTokens.Length == 0)
        {
            return null;
        }

        var candidates = new List<KeywordCandidate>();
        foreach (var route in options.Routes)
        {
            if (route.Keywords.Length == 0)
            {
                continue;
            }

            var matches = new List<KeywordResult>();
            foreach (var keyword in route.Keywords)
            {
                var keywordTokens = Normalize(keyword.Phrase);
                if (keywordTokens.Length == 0 || keywordTokens.Length > promptTokens.Length)
                {
                    continue;
                }

                var maxEditDistance = keyword.MaxEditDistance ?? route.MaxEditDistance;
                var bestDistance = FindBestDistance(promptTokens, keywordTokens);
                if (bestDistance <= maxEditDistance)
                {
                    var keywordLength = keywordTokens.Sum(token => token.Length);
                    var quality = bestDistance == 0
                        ? 1.0
                        : Math.Max(0.0, 1.0 - (double)bestDistance / Math.Max(keywordLength, 1));
                    matches.Add(new KeywordResult(keyword.Phrase.Trim(), quality, bestDistance));
                }
            }

            if (matches.Count < route.MinKeywordMatches)
            {
                continue;
            }

            var orderedMatches = matches
                .OrderByDescending(match => match.Quality)
                .ThenBy(match => match.Phrase, StringComparer.Ordinal)
                .ToArray();
            var averageQuality = orderedMatches.Average(match => match.Quality);
            var coverage = Math.Min(1.0, (double)orderedMatches.Length / route.Keywords.Length);
            var confidence = averageQuality * 0.8 + coverage * 0.2;
            candidates.Add(new KeywordCandidate(route, orderedMatches, confidence));
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        var ranked = candidates
            .OrderByDescending(candidate => candidate.Confidence)
            .ThenByDescending(candidate => candidate.Matches.Count)
            .ToArray();
        if (ranked.Length > 1 &&
            ranked[0].Confidence - ranked[1].Confidence < options.MinMatchMargin)
        {
            return null;
        }

        var winner = ranked[0];
        stopwatch.Stop();
        return new ContentKeywordMatch(
            winner.Route.Name.Trim(),
            AutoRoutingConfiguration.ParseTarget(winner.Route.Target, $"content route '{winner.Route.Name}'"),
            winner.Route.ContextWindowTokens,
            winner.Confidence,
            winner.Matches.Select(match => match.Phrase).ToArray(),
            winner.Matches.Max(match => match.EditDistance),
            winner.Route.Sticky,
            stopwatch.Elapsed);
    }

    private static int FindBestDistance(IReadOnlyList<string> promptTokens, IReadOnlyList<string> keywordTokens)
    {
        var best = int.MaxValue;
        for (var start = 0; start <= promptTokens.Count - keywordTokens.Count; start++)
        {
            var distance = 0;
            for (var index = 0; index < keywordTokens.Count; index++)
            {
                distance += LevenshteinDistance(promptTokens[start + index], keywordTokens[index]);
                if (distance >= best)
                {
                    break;
                }
            }
            best = Math.Min(best, distance);
        }
        return best;
    }

    private static int LevenshteinDistance(string left, string right)
    {
        if (left == right)
        {
            return 0;
        }
        if (left.Length == 0)
        {
            return right.Length;
        }
        if (right.Length == 0)
        {
            return left.Length;
        }

        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        var current = new int[right.Length + 1];
        for (var leftIndex = 1; leftIndex <= left.Length; leftIndex++)
        {
            current[0] = leftIndex;
            for (var rightIndex = 1; rightIndex <= right.Length; rightIndex++)
            {
                var substitution = left[leftIndex - 1] == right[rightIndex - 1] ? 0 : 1;
                current[rightIndex] = Math.Min(
                    Math.Min(current[rightIndex - 1] + 1, previous[rightIndex] + 1),
                    previous[rightIndex - 1] + substitution);
            }
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }

    private static string[] Normalize(string text)
    {
        var normalized = text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var builder = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (char.IsLetterOrDigit(character) || category == UnicodeCategory.NonSpacingMark)
            {
                builder.Append(character);
            }
            else
            {
                builder.Append(' ');
            }
        }

        return builder
            .ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => !StopWords.Contains(token))
            .Select(Stem)
            .Where(token => token.Length > 0)
            .ToArray();
    }

    private static string Stem(string token)
    {
        if (token.Length > 5 && token.EndsWith("ies", StringComparison.Ordinal))
        {
            return token[..^3] + "y";
        }
        if (token.Length > 5 && token.EndsWith("ing", StringComparison.Ordinal))
        {
            var stem = token[..^3];
            return stem.Length > 2 && stem[^1] == stem[^2] ? stem[..^1] : stem;
        }
        if (token.Length > 4 && token.EndsWith("ed", StringComparison.Ordinal))
        {
            return token[..^2];
        }
        if (token.Length > 4 && token.EndsWith("es", StringComparison.Ordinal))
        {
            return token[..^1];
        }
        if (token.Length > 3 && token.EndsWith('s') && !token.EndsWith("ss", StringComparison.Ordinal))
        {
            return token[..^1];
        }
        return token;
    }

    private sealed record KeywordCandidate(
        AutoRoutingContentRouteOptions Route,
        IReadOnlyList<KeywordResult> Matches,
        double Confidence);

    private sealed record KeywordResult(string Phrase, double Quality, int EditDistance);
}
