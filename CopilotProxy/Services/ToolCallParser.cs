// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CopilotProxy.Services;

/// <summary>
/// Parses legacy XML/JSON tool-call text as a fallback for models that do not emit native SDK tool requests.
/// </summary>
public static partial class ToolCallParser
{
    public static bool TryExtract(string? content, out List<CopilotToolCall> toolCalls, out string remainingText)
    {
        toolCalls = new List<CopilotToolCall>();
        remainingText = content ?? string.Empty;
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        if (TryExtractXml(content, toolCalls, out remainingText))
        {
            return true;
        }
        if (TryExtractJson(content, toolCalls))
        {
            remainingText = string.Empty;
            return true;
        }

        toolCalls.Clear();
        remainingText = content;
        return false;
    }

    private static bool TryExtractXml(string content, List<CopilotToolCall> toolCalls, out string remainingText)
    {
        var removed = new List<(int Index, int Length)>();
        foreach (Match match in ToolCallBlockRegex().Matches(content))
        {
            var arguments = match.Groups["arguments"].Value.Trim();
            if (!TryNormalizeArguments(arguments, out var normalizedArguments))
            {
                continue;
            }

            try
            {
                var openingElement = XElement.Parse($"<tool_call{match.Groups["attributes"].Value}/>");
                var name = openingElement.Attribute("name")?.Value;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var id = openingElement.Attribute("id")?.Value;
                toolCalls.Add(new CopilotToolCall
                {
                    ToolCallId = string.IsNullOrWhiteSpace(id) ? $"call_{Guid.NewGuid():N}" : id,
                    Name = name,
                    Type = "function",
                    ArgumentsJson = normalizedArguments
                });
                removed.Add((match.Index, match.Length));
            }
            catch (System.Xml.XmlException)
            {
            }
        }

        if (removed.Count == 0)
        {
            remainingText = content;
            return false;
        }

        var output = new StringBuilder(content.Length);
        var cursor = 0;
        foreach (var (index, length) in removed)
        {
            output.Append(content, cursor, index - cursor);
            cursor = index + length;
        }
        output.Append(content, cursor, content.Length - cursor);
        remainingText = output.ToString().Trim();
        return true;
    }

    private static bool TryExtractJson(string content, List<CopilotToolCall> toolCalls)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in calls.EnumerateArray())
                {
                    if (TryParseToolCall(item, out var call))
                    {
                        toolCalls.Add(call);
                    }
                }
            }
            else if (root.TryGetProperty("function_call", out var functionCall) &&
                TryParseFunctionCall(functionCall, out var call))
            {
                toolCalls.Add(call);
            }

            return toolCalls.Count > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryParseToolCall(JsonElement item, out CopilotToolCall call)
    {
        call = new CopilotToolCall();
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("function", out var function) ||
            function.ValueKind != JsonValueKind.Object ||
            !function.TryGetProperty("name", out var nameElement) ||
            nameElement.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(nameElement.GetString()))
        {
            return false;
        }

        var arguments = "{}";
        if (function.TryGetProperty("arguments", out var argumentElement))
        {
            arguments = argumentElement.ValueKind == JsonValueKind.String
                ? argumentElement.GetString() ?? "{}"
                : argumentElement.GetRawText();
        }
        if (!TryNormalizeArguments(arguments, out var normalizedArguments))
        {
            return false;
        }

        var id = item.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
            ? idElement.GetString()
            : null;
        call = new CopilotToolCall
        {
            ToolCallId = string.IsNullOrWhiteSpace(id) ? $"call_{Guid.NewGuid():N}" : id,
            Name = nameElement.GetString()!,
            Type = "function",
            ArgumentsJson = normalizedArguments
        };
        return true;
    }

    private static bool TryParseFunctionCall(JsonElement item, out CopilotToolCall call)
    {
        call = new CopilotToolCall();
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("name", out var nameElement) ||
            nameElement.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(nameElement.GetString()))
        {
            return false;
        }

        var arguments = item.TryGetProperty("arguments", out var argumentElement)
            ? argumentElement.ValueKind == JsonValueKind.String
                ? argumentElement.GetString() ?? "{}"
                : argumentElement.GetRawText()
            : "{}";
        if (!TryNormalizeArguments(arguments, out var normalizedArguments))
        {
            return false;
        }

        call = new CopilotToolCall
        {
            ToolCallId = $"call_{Guid.NewGuid():N}",
            Name = nameElement.GetString()!,
            Type = "function",
            ArgumentsJson = normalizedArguments
        };
        return true;
    }

    private static bool TryNormalizeArguments(string arguments, out string normalized)
    {
        try
        {
            using var document = JsonDocument.Parse(arguments);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                normalized = string.Empty;
                return false;
            }

            normalized = document.RootElement.GetRawText();
            return true;
        }
        catch (JsonException)
        {
            normalized = string.Empty;
            return false;
        }
    }

    [GeneratedRegex(@"<tool_call\b(?<attributes>[^>]*)>(?<arguments>[\s\S]*?)</tool_call\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ToolCallBlockRegex();
}
