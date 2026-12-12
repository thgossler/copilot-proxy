// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;

namespace CopilotProxy.Services;

public static class SystemMessageBuilder
{
    public static string Build(
        IReadOnlyList<string> systemMessages,
        IReadOnlyList<ToolDefinition> tools,
        ToolChoice? toolChoice,
        ResponseFormatHint? responseFormat,
        SamplingHints? sampling)
    {
        var sb = new StringBuilder();

        foreach (var msg in systemMessages)
        {
            if (string.IsNullOrWhiteSpace(msg)) continue;
            sb.AppendLine(msg.Trim());
            sb.AppendLine();
        }

        if (responseFormat != null && !string.IsNullOrWhiteSpace(responseFormat.Type))
        {
            if (responseFormat.Type.Equals("json_object", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine("Respond with valid JSON only. Do not include markdown fences or extra text.");
                sb.AppendLine();
            }
            else if (responseFormat.Type.Equals("json_schema", StringComparison.OrdinalIgnoreCase) && responseFormat.Schema.HasValue)
            {
                sb.AppendLine("Respond with valid JSON matching this schema:");
                sb.AppendLine(responseFormat.Schema.Value.GetRawText());
                sb.AppendLine();
            }
        }

        if (tools.Count > 0)
        {
            sb.AppendLine("You have client-provided tools registered with the model runtime. Invoke them through the native tool interface, never through shell commands, prose, XML, or JSON text.");
            sb.AppendLine("Do not claim a tool was called when it was not. If a tool call is required, emit the native tool request and return control to the client immediately.");
            sb.AppendLine();
            sb.AppendLine("Tools:");
            foreach (var tool in tools)
            {
                sb.Append("- ").Append(tool.Name);
                if (!string.IsNullOrWhiteSpace(tool.Description))
                {
                    sb.Append(" — ").Append(tool.Description);
                }
                sb.AppendLine();
                if (tool.Parameters.HasValue)
                {
                    sb.Append("  parameters: ").AppendLine(tool.Parameters.Value.GetRawText());
                }
            }
            sb.AppendLine();

            if (toolChoice != null)
            {
                switch (toolChoice.Mode)
                {
                    case "none":
                        sb.AppendLine("Do not call any tool for this response.");
                        break;
                    case "required":
                        sb.AppendLine("You MUST call at least one tool for this response.");
                        break;
                    case "function" when !string.IsNullOrWhiteSpace(toolChoice.FunctionName):
                        sb.AppendLine($"If you call a tool, call '{toolChoice.FunctionName}'.");
                        break;
                }
                sb.AppendLine();
            }
        }

        if (sampling?.MaxTokens is > 0)
        {
            sb.AppendLine($"Aim to use no more than {sampling.MaxTokens.Value} output tokens.");
        }

        if (sampling is { Stop.Count: > 0 })
        {
            sb.Append("Stop generating when you produce any of these sequences: ");
            sb.AppendLine(string.Join(", ", sampling.Stop.Select(s => $"\"{s}\"")));
        }

        return sb.ToString().TrimEnd();
    }
}
