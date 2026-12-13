// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text;

namespace CopilotProxy.Services;

/// <summary>
/// Decides which streamed assistant text can be released to the client before the turn completes.
/// Holds back text that may turn out to be inline tool-call markup and halts at client stop sequences.
/// </summary>
public sealed class StreamingTextGuard
{
    private const string ToolCallMarker = "<tool_call";

    private readonly bool _detectToolMarkup;
    private readonly IReadOnlyList<string> _stopSequences;
    private readonly StringBuilder _released = new();
    private string _pending = string.Empty;
    private bool _halted;

    public StreamingTextGuard(bool detectToolMarkup, IReadOnlyList<string>? stopSequences)
    {
        _detectToolMarkup = detectToolMarkup;
        _stopSequences = stopSequences?.Where(s => !string.IsNullOrEmpty(s)).ToList() ?? [];
    }

    public string Released => _released.ToString();

    /// <summary>Appends a delta and returns the portion that is safe to stream now (possibly empty).</summary>
    public string Append(string delta)
    {
        if (_halted || string.IsNullOrEmpty(delta))
        {
            return string.Empty;
        }

        _pending += delta;
        if (_detectToolMarkup && _released.Length == 0)
        {
            var trimmed = _pending.TrimStart();
            if (trimmed.Length == 0)
            {
                return string.Empty;
            }
            if (trimmed[0] == '{')
            {
                // A whole-response JSON tool call can only be recognized once the turn is complete.
                _halted = true;
                return string.Empty;
            }
        }

        int limit;
        var markerIndex = FindEarliestMarker(_pending);
        if (markerIndex >= 0)
        {
            _halted = true;
            limit = markerIndex;
        }
        else
        {
            limit = _pending.Length - LongestPartialMarkerSuffix(_pending);
        }

        var chunk = _pending[..limit];
        _pending = _pending[limit..];
        _released.Append(chunk);
        return chunk;
    }

    /// <summary>Returns the remaining text of the final content that has not been streamed yet.</summary>
    public string Complete(string finalContent)
    {
        var released = Released;
        if (finalContent.StartsWith(released, StringComparison.Ordinal))
        {
            return finalContent[released.Length..];
        }

        var trimmed = released.TrimStart();
        return finalContent.StartsWith(trimmed, StringComparison.Ordinal)
            ? finalContent[trimmed.Length..]
            : string.Empty;
    }

    /// <summary>Truncates content at the earliest stop sequence, if any.</summary>
    public static string TruncateAtStopSequence(string content, IReadOnlyList<string>? stopSequences, out string? matched)
    {
        matched = null;
        if (stopSequences is not { Count: > 0 } || string.IsNullOrEmpty(content))
        {
            return content;
        }

        var earliest = -1;
        foreach (var stop in stopSequences)
        {
            if (string.IsNullOrEmpty(stop)) continue;
            var index = content.IndexOf(stop, StringComparison.Ordinal);
            if (index >= 0 && (earliest < 0 || index < earliest))
            {
                earliest = index;
                matched = stop;
            }
        }

        return earliest < 0 ? content : content[..earliest];
    }

    private int FindEarliestMarker(string text)
    {
        var earliest = _detectToolMarkup
            ? text.IndexOf(ToolCallMarker, StringComparison.OrdinalIgnoreCase)
            : -1;
        foreach (var stop in _stopSequences)
        {
            var index = text.IndexOf(stop, StringComparison.Ordinal);
            if (index >= 0 && (earliest < 0 || index < earliest))
            {
                earliest = index;
            }
        }
        return earliest;
    }

    private int LongestPartialMarkerSuffix(string text)
    {
        var longest = _detectToolMarkup
            ? PartialSuffixLength(text, ToolCallMarker, StringComparison.OrdinalIgnoreCase)
            : 0;
        foreach (var stop in _stopSequences)
        {
            longest = Math.Max(longest, PartialSuffixLength(text, stop, StringComparison.Ordinal));
        }
        return longest;
    }

    private static int PartialSuffixLength(string text, string marker, StringComparison comparison)
    {
        for (var length = Math.Min(marker.Length - 1, text.Length); length > 0; length--)
        {
            if (string.Compare(text, text.Length - length, marker, 0, length, comparison) == 0)
            {
                return length;
            }
        }
        return 0;
    }
}
