// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text;

namespace CopilotProxy.Services;

public static class PromptBuilder
{
    public static string BuildPrompt(IEnumerable<ChatMessage> messages)
    {
        var ordered = messages.ToList();
        if (ordered.Count == 0)
        {
            return string.Empty;
        }

        if (ordered.Count == 1 && ordered[0].Role.Equals("user", StringComparison.OrdinalIgnoreCase) &&
            ordered[0].ToolCalls.Count == 0 && string.IsNullOrEmpty(ordered[0].ToolCallId))
        {
            return ordered[0].Content.Trim();
        }

        var sb = new StringBuilder();
        for (var i = 0; i < ordered.Count; i++)
        {
            var message = ordered[i];
            var role = message.Role.Trim().ToLowerInvariant();
            if (role == "system")
            {
                continue;
            }

            if (role == "tool")
            {
                sb.Append("<tool_result");
                if (!string.IsNullOrWhiteSpace(message.ToolCallId))
                {
                    sb.Append(" id=\"").Append(message.ToolCallId).Append('"');
                }
                sb.AppendLine(">");
                sb.AppendLine(message.Content.Trim());
                sb.AppendLine("</tool_result>");
                continue;
            }

            if (role == "assistant" && message.ToolCalls.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(message.Content))
                {
                    sb.Append("assistant: ").AppendLine(message.Content.Trim());
                }
                foreach (var call in message.ToolCalls)
                {
                    sb.Append("<tool_call id=\"").Append(call.ToolCallId).Append("\" name=\"").Append(call.Name).Append("\">");
                    sb.AppendLine();
                    sb.AppendLine(call.ArgumentsJson);
                    sb.AppendLine("</tool_call>");
                }
                continue;
            }

            if (string.IsNullOrWhiteSpace(message.Content))
            {
                continue;
            }

            sb.Append(role).Append(": ").AppendLine(message.Content.Trim());
        }

        return sb.ToString().TrimEnd();
    }
}
