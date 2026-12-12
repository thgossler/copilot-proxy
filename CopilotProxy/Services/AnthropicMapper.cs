// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using CopilotProxy.Models;
using Microsoft.Copilot;

namespace CopilotProxy.Services;

public static class AnthropicMapper
{
    public static (CopilotChatRequest Request, bool CacheControlSeen) BuildChatRequest(
        AnthropicMessagesRequest req,
        string resolvedModel)
    {
        var systemMessages = ExtractSystemMessages(req.System, out var systemCacheControl);
        var attachments = new List<Attachment>();
        var messages = new List<ChatMessage>();
        var cacheControlSeen = systemCacheControl;

        foreach (var msg in req.Messages)
        {
            ConvertMessage(msg, attachments, messages, ref cacheControlSeen);
        }

        var toolChoice = req.ToolChoice == null ? null : MapToolChoice(req.ToolChoice);

        var sampling = new SamplingHints
        {
            Temperature = req.Temperature,
            TopP = req.TopP,
            MaxTokens = req.MaxTokens,
            Stop = req.StopSequences ?? new List<string>()
        };

        var tools = (req.Tools ?? new List<AnthropicTool>())
            .Select(t =>
            {
                if (t.CacheControl.HasValue) cacheControlSeen = true;
                return new ToolDefinition
                {
                    Name = t.Name,
                    Description = t.Description,
                    Parameters = t.InputSchema
                };
            })
            .ToList();

        return (new CopilotChatRequest
        {
            Model = resolvedModel,
            Messages = messages,
            SystemMessages = systemMessages,
            Attachments = attachments,
            Tools = tools,
            ToolChoice = toolChoice,
            SamplingHints = sampling,
            ReasoningEffort = req.Thinking?.Type == "enabled" ? "medium" : null
        }, cacheControlSeen);
    }

    private static List<string> ExtractSystemMessages(JsonElement? system, out bool cacheControlSeen)
    {
        cacheControlSeen = false;
        var list = new List<string>();
        if (system is not { } sys) return list;
        switch (sys.ValueKind)
        {
            case JsonValueKind.String:
                var s = sys.GetString();
                if (!string.IsNullOrEmpty(s)) list.Add(s);
                return list;
            case JsonValueKind.Array:
                foreach (var item in sys.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (item.TryGetProperty("cache_control", out _)) cacheControlSeen = true;
                    if (item.TryGetProperty("text", out var textProp))
                    {
                        var text = textProp.GetString();
                        if (!string.IsNullOrEmpty(text)) list.Add(text);
                    }
                }
                return list;
            default:
                return list;
        }
    }

    private static void ConvertMessage(
        AnthropicMessage msg,
        List<Attachment> attachments,
        List<ChatMessage> messages,
        ref bool cacheControlSeen)
    {
        if (msg.Content.ValueKind == JsonValueKind.String)
        {
            messages.Add(new ChatMessage
            {
                Role = msg.Role,
                Content = msg.Content.GetString() ?? string.Empty
            });
            return;
        }

        if (msg.Content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var textBuilder = new StringBuilder();
        var toolCalls = new List<CopilotToolCall>();
        var toolResults = new List<(string Id, string Content)>();

        foreach (var block in msg.Content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            if (block.TryGetProperty("cache_control", out _)) cacheControlSeen = true;

            var type = block.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "text":
                    if (block.TryGetProperty("text", out var text))
                    {
                        if (textBuilder.Length > 0) textBuilder.Append('\n');
                        textBuilder.Append(text.GetString());
                    }
                    break;
                case "image":
                    if (block.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object)
                    {
                        var attachment = ConvertImageBlock(source);
                        if (attachment != null) attachments.Add(attachment);
                    }
                    break;
                case "tool_use":
                    var id = block.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    var name = block.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                    var input = block.TryGetProperty("input", out var inputEl) ? inputEl.GetRawText() : "{}";
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                    {
                        toolCalls.Add(new CopilotToolCall
                        {
                            ToolCallId = id,
                            Name = name,
                            ArgumentsJson = input,
                            Type = "function"
                        });
                    }
                    break;
                case "tool_result":
                    var trId = block.TryGetProperty("tool_use_id", out var trIdEl) ? trIdEl.GetString() : null;
                    var trContent = ExtractToolResultContent(block);
                    if (!string.IsNullOrEmpty(trId))
                    {
                        toolResults.Add((trId, trContent));
                    }
                    break;
                case "thinking":
                    // Drop incoming thinking blocks — they're not replayed to the model.
                    break;
            }
        }

        if (toolResults.Count > 0)
        {
            foreach (var (id, content) in toolResults)
            {
                messages.Add(new ChatMessage
                {
                    Role = "tool",
                    ToolCallId = id,
                    Content = content
                });
            }
        }

        if (toolCalls.Count > 0 || textBuilder.Length > 0)
        {
            messages.Add(new ChatMessage
            {
                Role = msg.Role,
                Content = textBuilder.ToString(),
                ToolCalls = toolCalls
            });
        }
    }

    private static string ExtractToolResultContent(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var content)) return string.Empty;
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? string.Empty;
        if (content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out var type) &&
                    type.GetString() == "text" && item.TryGetProperty("text", out var t))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(t.GetString());
                }
            }
            return sb.ToString();
        }
        return content.GetRawText();
    }

    private static Attachment? ConvertImageBlock(JsonElement source)
    {
        var type = source.TryGetProperty("type", out var t) ? t.GetString() : null;
        if (type == "base64")
        {
            var mime = source.TryGetProperty("media_type", out var mt) ? mt.GetString() : "image/png";
            var data = source.TryGetProperty("data", out var d) ? d.GetString() : null;
            if (string.IsNullOrEmpty(data)) return null;
            return new AttachmentBlob
            {
                Data = data,
                MimeType = mime ?? "image/png",
                DisplayName = "image"
            };
        }
        if (type == "url")
        {
            var url = source.TryGetProperty("url", out var u) ? u.GetString() : null;
            if (string.IsNullOrEmpty(url)) return null;
            if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var path = LocalFilePath.FromUri(url, OperatingSystem.IsWindows());
                    return new AttachmentFile { Path = path, DisplayName = Path.GetFileName(path) };
                }
                catch (UriFormatException)
                {
                    throw new ApiException(400, "invalid_request_error", "Image file URL is malformed.", "invalid_request_error");
                }
            }
            throw new ApiException(
                400,
                "invalid_request_error",
                "Anthropic image source 'url' must be a file:// path. Remote http(s) image URLs are not supported by the Copilot SDK transport.",
                "invalid_request_error");
        }
        return null;
    }

    private static ToolChoice MapToolChoice(AnthropicToolChoice choice)
    {
        return choice.Type switch
        {
            "any" => new ToolChoice { Mode = "required" },
            "none" => new ToolChoice { Mode = "none" },
            "tool" => new ToolChoice { Mode = "function", FunctionName = choice.Name },
            _ => new ToolChoice { Mode = "auto" }
        };
    }

    public static AnthropicMessagesResponse BuildResponse(CopilotChatResult result, string requestedModel, bool emitThinking)
    {
        var content = new List<AnthropicContentBlock>();
        var responseText = result.Content;
        var toolCalls = result.ToolCalls;
        if (toolCalls.Count == 0 && ToolCallParser.TryExtract(responseText, out var parsedCalls, out var remainingText))
        {
            toolCalls = parsedCalls;
            responseText = remainingText;
        }

        if (emitThinking && !string.IsNullOrEmpty(result.ReasoningContent))
        {
            content.Add(new AnthropicContentBlock { Type = "thinking", Thinking = result.ReasoningContent });
        }

        if (!string.IsNullOrEmpty(responseText))
        {
            content.Add(new AnthropicContentBlock { Type = "text", Text = responseText });
        }

        foreach (var call in toolCalls)
        {
            JsonElement? input = null;
            try { input = JsonDocument.Parse(call.ArgumentsJson).RootElement; } catch { }
            content.Add(new AnthropicContentBlock
            {
                Type = "tool_use",
                Id = call.ToolCallId,
                Name = call.Name,
                Input = input
            });
        }

        var stopReason = toolCalls.Count > 0 ? "tool_use" : "end_turn";

        return new AnthropicMessagesResponse
        {
            Id = $"msg_{Guid.NewGuid():N}",
            Model = string.IsNullOrEmpty(result.Model) ? requestedModel : result.Model,
            Content = content,
            StopReason = stopReason,
            Usage = new AnthropicUsage
            {
                InputTokens = result.Usage?.InputTokens ?? 0,
                OutputTokens = result.Usage?.OutputTokens ?? 0,
                CacheReadInputTokens = result.Usage?.CacheReadTokens ?? 0,
                CacheCreationInputTokens = result.Usage?.CacheWriteTokens ?? 0
            }
        };
    }

    public static int EstimateTokens(AnthropicCountTokensRequest req)
    {
        var model = req.Model;
        var total = 0;
        if (req.System is { } sys)
        {
            total += CountSystem(sys, model);
        }
        var imageBlocks = 0;
        foreach (var msg in req.Messages)
        {
            total += 4; // per-message framing overhead (role + separators)
            total += CountContent(msg.Content, model, ref imageBlocks);
        }
        if (req.Tools != null)
        {
            foreach (var tool in req.Tools)
            {
                total += TokenCounter.Count(tool.Name, model);
                total += TokenCounter.Count(tool.Description, model);
                if (tool.InputSchema.HasValue)
                {
                    total += TokenCounter.Count(tool.InputSchema.Value.GetRawText(), model);
                }
            }
        }
        // Anthropic guidance: each image consumes roughly (width*height)/750 tokens. We
        // don't have dimensions here, so apply a conservative 1100-token estimate per image.
        total += imageBlocks * 1100;
        return Math.Max(1, total);
    }

    private static int CountSystem(JsonElement system, string? model)
    {
        if (system.ValueKind == JsonValueKind.String)
        {
            return TokenCounter.Count(system.GetString(), model);
        }
        if (system.ValueKind == JsonValueKind.Array)
        {
            var n = 0;
            foreach (var item in system.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out var text))
                {
                    n += TokenCounter.Count(text.GetString(), model);
                }
            }
            return n;
        }
        return 0;
    }

    private static int CountContent(JsonElement content, string? model, ref int imageBlocks)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return TokenCounter.Count(content.GetString(), model);
        }
        if (content.ValueKind != JsonValueKind.Array) return 0;
        var n = 0;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            var type = block.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "text" when block.TryGetProperty("text", out var text):
                    n += TokenCounter.Count(text.GetString(), model);
                    break;
                case "tool_use":
                    if (block.TryGetProperty("name", out var name)) n += TokenCounter.Count(name.GetString(), model);
                    if (block.TryGetProperty("input", out var input)) n += TokenCounter.Count(input.GetRawText(), model);
                    break;
                case "tool_result":
                    if (block.TryGetProperty("content", out var rc))
                    {
                        if (rc.ValueKind == JsonValueKind.String) n += TokenCounter.Count(rc.GetString(), model);
                        else n += TokenCounter.Count(rc.GetRawText(), model);
                    }
                    break;
                case "image":
                    imageBlocks++;
                    break;
            }
        }
        return n;
    }
}
