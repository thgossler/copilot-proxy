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

        var tools = new List<ToolDefinition>();
        foreach (var tool in req.Tools ?? new List<AnthropicTool>())
        {
            if (tool.CacheControl.HasValue) cacheControlSeen = true;
            // Server tools (web_search_*, code_execution_*, ...) run on Anthropic's side and cannot be served here.
            if (!string.IsNullOrEmpty(tool.Type) && !string.Equals(tool.Type, "custom", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            tools.Add(new ToolDefinition
            {
                Name = tool.Name,
                Description = tool.Description,
                Parameters = tool.InputSchema
            });
        }

        return (new CopilotChatRequest
        {
            Model = resolvedModel,
            Messages = messages,
            SystemMessages = systemMessages,
            Attachments = attachments,
            Tools = tools,
            ToolChoice = toolChoice,
            ResponseFormat = MapOutputFormat(req.OutputConfig),
            SamplingHints = sampling,
            ReasoningEffort = MapReasoningEffort(req.Thinking, req.OutputConfig),
            AllowParallelToolCalls = req.ToolChoice?.DisableParallelToolUse == true ? false : null,
            AnthropicSafeguards = req.Safeguards?.Clone()
        }, cacheControlSeen);
    }

    public static bool EmitsThinking(AnthropicThinkingConfig? thinking) =>
        thinking != null &&
        (thinking.Type == "enabled" || thinking.Type == "adaptive") &&
        !string.Equals(thinking.Display, "omitted", StringComparison.OrdinalIgnoreCase);

    internal static string? MapReasoningEffort(AnthropicThinkingConfig? thinking, JsonElement? outputConfig)
    {
        if (outputConfig is { ValueKind: JsonValueKind.Object } config &&
            config.TryGetProperty("effort", out var effort) &&
            effort.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(effort.GetString()))
        {
            return effort.GetString();
        }

        if (thinking?.Type != "enabled")
        {
            return null;
        }

        return thinking.BudgetTokens switch
        {
            null => "medium",
            < 4096 => "low",
            < 16384 => "medium",
            < 32768 => "high",
            _ => "xhigh"
        };
    }

    private static ResponseFormatHint? MapOutputFormat(JsonElement? outputConfig)
    {
        if (outputConfig is not { ValueKind: JsonValueKind.Object } config ||
            !config.TryGetProperty("format", out var format) ||
            format.ValueKind != JsonValueKind.Object ||
            !format.TryGetProperty("type", out var type) ||
            type.GetString() != "json_schema")
        {
            return null;
        }

        return new ResponseFormatHint
        {
            Type = "json_schema",
            Schema = format.TryGetProperty("schema", out var schema) ? schema.Clone() : null
        };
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
        var messageAttachments = new List<Attachment>();
        var toolCalls = new List<CopilotToolCall>();
        var toolResults = new List<ChatMessage>();

        foreach (var block in msg.Content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            if (block.TryGetProperty("cache_control", out _)) cacheControlSeen = true;

            var type = block.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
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
                    if (!string.IsNullOrEmpty(trId))
                    {
                        toolResults.Add(ConvertToolResult(block, trId, attachments));
                    }
                    break;
                default:
                    // thinking / redacted_thinking blocks cannot be replayed through the SDK and are dropped.
                    AppendContentBlock(block, type, textBuilder, attachments, messageAttachments);
                    break;
            }
        }

        messages.AddRange(toolResults);

        if (toolCalls.Count > 0 || textBuilder.Length > 0 || messageAttachments.Count > 0)
        {
            messages.Add(new ChatMessage
            {
                Role = msg.Role,
                Content = textBuilder.ToString(),
                ToolCalls = toolCalls,
                Attachments = messageAttachments
            });
        }
    }

    private static ChatMessage ConvertToolResult(JsonElement block, string toolUseId, List<Attachment> attachments)
    {
        var text = new StringBuilder();
        var toolAttachments = new List<Attachment>();
        if (block.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String)
            {
                text.Append(content.GetString());
            }
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in content.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var type = item.TryGetProperty("type", out var t) ? t.GetString() : null;
                    AppendContentBlock(item, type, text, attachments, toolAttachments);
                }
            }
            else if (content.ValueKind != JsonValueKind.Null)
            {
                text.Append(content.GetRawText());
            }
        }

        return new ChatMessage
        {
            Role = "tool",
            ToolCallId = toolUseId,
            Content = text.ToString(),
            IsError = block.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True,
            Attachments = toolAttachments
        };
    }

    private static void AppendContentBlock(
        JsonElement block,
        string? type,
        StringBuilder text,
        List<Attachment> attachments,
        List<Attachment> messageAttachments)
    {
        switch (type)
        {
            case "text":
                if (block.TryGetProperty("text", out var textElement))
                {
                    AppendLine(text, textElement.GetString());
                }
                break;
            case "image":
                if (block.TryGetProperty("source", out var source) && source.ValueKind == JsonValueKind.Object)
                {
                    var attachment = ConvertImageBlock(source);
                    if (attachment != null)
                    {
                        AppendLine(text, AttachmentMarker.Add(attachments, messageAttachments, attachment));
                    }
                }
                break;
            case "document":
                AppendDocument(block, text, attachments, messageAttachments);
                break;
            case "search_result":
                var sourceName = block.TryGetProperty("source", out var s) ? s.GetString() : null;
                var title = block.TryGetProperty("title", out var ti) ? ti.GetString() : null;
                AppendLine(text, $"<search_result source=\"{sourceName}\" title=\"{title}\">\n{ExtractText(block, "content")}\n</search_result>");
                break;
        }
    }

    private static void AppendDocument(
        JsonElement block,
        StringBuilder text,
        List<Attachment> attachments,
        List<Attachment> messageAttachments)
    {
        if (!block.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var title = block.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        var context = block.TryGetProperty("context", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var sourceType = source.TryGetProperty("type", out var st) ? st.GetString() : null;
        switch (sourceType)
        {
            case "text":
            case "content":
                var body = sourceType == "text"
                    ? source.TryGetProperty("data", out var data) ? data.GetString() : null
                    : ExtractText(source, "content");
                var header = string.IsNullOrWhiteSpace(title) ? "<document>" : $"<document title=\"{title}\">";
                AppendLine(text, string.IsNullOrWhiteSpace(context)
                    ? $"{header}\n{body}\n</document>"
                    : $"{header}\n<context>{context}</context>\n{body}\n</document>");
                break;
            case "base64":
                var mime = source.TryGetProperty("media_type", out var mt) ? mt.GetString() ?? "application/pdf" : "application/pdf";
                var base64 = source.TryGetProperty("data", out var b) ? b.GetString() : null;
                if (!string.IsNullOrEmpty(base64))
                {
                    var blob = new AttachmentBlob
                    {
                        Data = base64,
                        MimeType = mime,
                        DisplayName = string.IsNullOrWhiteSpace(title) ? "document.pdf" : title
                    };
                    AppendLine(text, AttachmentMarker.Add(attachments, messageAttachments, blob));
                }
                break;
            case "url":
                var url = source.TryGetProperty("url", out var u) ? u.GetString() : null;
                if (string.IsNullOrEmpty(url) || !url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ApiException(
                        400,
                        "invalid_request_error",
                        "Anthropic document source 'url' must be a file:// path. Remote URLs are not fetched by the Copilot SDK transport.",
                        "invalid_request_error");
                }
                AppendLine(text, AttachmentMarker.Add(attachments, messageAttachments, ToFileAttachment(url, "Document")));
                break;
            default:
                throw new ApiException(
                    400,
                    "invalid_request_error",
                    $"Anthropic document source type '{sourceType}' is not supported by the Copilot SDK transport.",
                    "invalid_request_error");
        }
    }

    private static string ExtractText(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var content)) return string.Empty;
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? string.Empty;
        if (content.ValueKind != JsonValueKind.Array) return string.Empty;

        var sb = new StringBuilder();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("text", out var t))
            {
                AppendLine(sb, t.GetString());
            }
        }
        return sb.ToString();
    }

    private static void AppendLine(StringBuilder sb, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (sb.Length > 0) sb.Append('\n');
        sb.Append(value);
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
                DisplayName = $"image{OpenAiContentMapper.GuessExtension(mime ?? "image/png")}"
            };
        }
        if (type == "url")
        {
            var url = source.TryGetProperty("url", out var u) ? u.GetString() : null;
            if (string.IsNullOrEmpty(url)) return null;
            if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                return ToFileAttachment(url, "Image");
            }
            throw new ApiException(
                400,
                "invalid_request_error",
                "Anthropic image source 'url' must be a file:// path. Remote http(s) image URLs are not supported by the Copilot SDK transport.",
                "invalid_request_error");
        }
        return null;
    }

    private static AttachmentFile ToFileAttachment(string url, string kind)
    {
        try
        {
            var path = LocalFilePath.FromUri(url, OperatingSystem.IsWindows());
            return new AttachmentFile { Path = path, DisplayName = Path.GetFileName(path) };
        }
        catch (UriFormatException)
        {
            throw new ApiException(400, "invalid_request_error", $"{kind} file URL is malformed.", "invalid_request_error");
        }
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

        var stopReason = MapStopReason(result.StopReason, result.StopSequence, toolCalls.Count > 0);

        return new AnthropicMessagesResponse
        {
            Id = $"msg_{Guid.NewGuid():N}",
            Model = string.IsNullOrEmpty(result.Model) ? requestedModel : result.Model,
            Content = content,
            StopReason = stopReason,
            StopSequence = stopReason == "stop_sequence" ? result.StopSequence : null,
            Usage = MapUsage(result.Usage),
            SafeguardResults = MapSafeguardResults(result.SafeguardResults)
        };
    }

    public static List<AnthropicSafeguardResult>? MapSafeguardResults(
        IReadOnlyList<CopilotSafeguardResult>? results)
    {
        if (results == null)
        {
            return null;
        }

        return
        [
            new AnthropicSafeguardResult
            {
                Status = new AnthropicSafeguardStatus
                {
                    ToolUses = results.ToDictionary(
                        result => result.ToolCallId,
                        result => new AnthropicSafeguardToolUseResult
                        {
                            Outcome = result.Flagged ? "flagged" : "not_flagged",
                            Explanation = result.Explanation
                        },
                        StringComparer.Ordinal)
                }
            }
        ];
    }

    public static string MapStopReason(string stopReason, string? stopSequence, bool hasToolCalls)
    {
        if (stopReason == "length") return "max_tokens";
        if (hasToolCalls) return "tool_use";
        if (stopReason == "content_filter") return "refusal";
        return stopSequence != null ? "stop_sequence" : "end_turn";
    }

    /// <summary>Anthropic reports input_tokens exclusive of cache reads and writes; Copilot reports them inclusive.</summary>
    public static AnthropicUsage MapUsage(CopilotUsageInfo? usage)
    {
        if (usage == null) return new AnthropicUsage();
        return new AnthropicUsage
        {
            InputTokens = Math.Max(0, usage.InputTokens - usage.CacheReadTokens - usage.CacheWriteTokens),
            OutputTokens = usage.OutputTokens,
            CacheReadInputTokens = usage.CacheReadTokens,
            CacheCreationInputTokens = usage.CacheWriteTokens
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
