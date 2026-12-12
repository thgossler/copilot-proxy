// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Copilot;

namespace CopilotProxy.Services;

/// <summary>
/// Converts SDK-native tool requests into API-neutral proxy tool calls.
/// </summary>
internal static class CopilotToolMapper
{
    public static List<CopilotToolCall> Map(IList<AssistantMessageToolRequest>? requests)
    {
        var result = new List<CopilotToolCall>();
        if (requests == null || requests.Count == 0)
        {
            return result;
        }

        foreach (var request in requests)
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                continue;
            }

            result.Add(new CopilotToolCall
            {
                ToolCallId = string.IsNullOrWhiteSpace(request.ToolCallId)
                    ? $"call_{Guid.NewGuid():N}"
                    : request.ToolCallId,
                Name = request.Name,
                Type = request.Type?.ToString() ?? "function",
                ArgumentsJson = request.Arguments == null ? "{}" : SerializeArguments(request.Arguments)
            });
        }

        return result;
    }

    private static string SerializeArguments(object arguments)
    {
        if (arguments is string text)
        {
            return text;
        }

        try
        {
            return JsonSerializer.Serialize(arguments);
        }
        catch
        {
            return "{}";
        }
    }
}
