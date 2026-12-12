// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using CopilotProxy.Services;
using Microsoft.Copilot;

namespace CopilotProxy.Endpoints;

/// <summary>
/// Minimal OpenAI Responses API (/v1/responses) compatibility surface.
/// Supports text input/output, multi-modal input, function tool calls, and streaming
/// events (response.created, output_item.added, output_text.delta, function_call_arguments.delta,
/// output_item.done, response.completed). Stateful features like previous_response_id are not
/// supported — the proxy is stateless per request.
/// </summary>
public static class OpenAiResponsesEndpoint
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public static void Map(WebApplication app)
    {
        app.MapPost("/v1/responses", async (HttpContext context, ICopilotBackend backend, ModelCatalog catalog, IAzureFoundryProxy azureProxy, CancellationToken ct) =>
        {
            var rawBody = await ReadBodyAsync(context.Request, ct);
            using var doc = ApiRequestParser.ParseDocument(rawBody);
            var root = doc.RootElement;

            var requestedModel = GetOptionalString(root, "model");
            var localModel = await catalog.FindModelAsync(requestedModel, ct);
            if (localModel == null && !string.IsNullOrWhiteSpace(requestedModel) && azureProxy.CanRoute(requestedModel))
            {
                await azureProxy.ProxyAsync(context, "responses", requestedModel, rawBody, ct);
                return;
            }
            if (localModel == null)
            {
                throw new ApiException(404, "model_not_found", $"Model '{requestedModel}' is not available via GitHub Copilot.");
            }

            var previousResponseId = GetOptionalString(root, "previous_response_id");
            if (!string.IsNullOrEmpty(previousResponseId))
            {
                throw new ApiException(400, "unsupported_parameter",
                    "previous_response_id is not supported — this proxy is stateless. Resend the full conversation in 'input'.",
                    "invalid_request_error");
            }

            var resolvedModel = localModel.Id ?? localModel.Name ?? requestedModel ?? "unknown";
            CopilotChatRequest chatRequest;
            try
            {
                chatRequest = BuildRequest(root, resolvedModel);
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException)
            {
                throw new ApiException(400, "invalid_request_error", "One or more request fields have an invalid JSON type.", "invalid_request_error");
            }
            if (chatRequest.Messages.Count == 0)
            {
                throw new ApiException(400, "invalid_request_error", "'input' must contain at least one supported item.", "invalid_request_error");
            }
            chatRequest.RequestHeaders = RequestHeaderForwarder.Extract(context.Request.Headers);

            var stream = root.TryGetProperty("stream", out var s) && s.ValueKind == JsonValueKind.True;
            var responseId = $"resp_{Guid.NewGuid():N}";
            var createdAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            if (stream)
            {
                ApiErrorResponder.SetResponsesStreamState(context, responseId, createdAt, resolvedModel);
                await StreamAsync(context, backend, chatRequest, resolvedModel, responseId, createdAt, ct);
                return;
            }

            var result = await backend.ChatAsync(chatRequest, null, null, null, ct);
            var output = BuildOutputItems(result, out var outputText);
            var response = new
            {
                id = responseId,
                @object = "response",
                created_at = createdAt,
                status = "completed",
                model = result.Model,
                output,
                output_text = outputText,
                usage = new
                {
                    input_tokens = result.Usage?.InputTokens ?? 0,
                    output_tokens = result.Usage?.OutputTokens ?? 0,
                    total_tokens = result.Usage?.TotalTokens ?? 0,
                    output_tokens_details = new
                    {
                        reasoning_tokens = result.Usage?.ReasoningTokens ?? 0
                    }
                },
                metadata = (object?)null
            };
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(response, ct);
        });
    }

    private static async Task StreamAsync(
        HttpContext context,
        ICopilotBackend backend,
        CopilotChatRequest chatRequest,
        string model,
        string responseId,
        long createdAt,
        CancellationToken ct)
    {
        context.Response.Headers.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        var responseSkeleton = new Dictionary<string, object?>
        {
            ["id"] = responseId,
            ["object"] = "response",
            ["created_at"] = createdAt,
            ["status"] = "in_progress",
            ["model"] = model,
            ["output"] = Array.Empty<object>(),
            ["usage"] = (object?)null
        };

        await using var sse = new AnthropicSseWriter(context.Response, ct); // re-use event-typed SSE pump
        sse.Send("response.created", new { type = "response.created", response = responseSkeleton });
        sse.Send("response.in_progress", new { type = "response.in_progress", response = responseSkeleton });

        var nextOutputIndex = 0;
        var reasoningItemId = $"rs_{Guid.NewGuid():N}";
        var reasoningOutputIndex = -1;
        var reasoningSummaryIndex = 0;
        var reasoningBuffer = new StringBuilder();
        var reasoningItemAdded = false;
        var reasoningPartAdded = false;

        var messageItemId = $"msg_{Guid.NewGuid():N}";
        var messageOutputIndex = -1;
        var contentIndex = 0;
        var textBuffer = new StringBuilder();
        var messageItemAdded = false;
        var messageItemClosed = false;
        var contentPartAdded = false;

        var toolItems = new Dictionary<string, ToolItemState>(StringComparer.Ordinal);
        var reasoningClosed = false;

        void CloseMessageItemIfOpen()
        {
            if (!messageItemAdded || messageItemClosed)
            {
                return;
            }

            if (contentPartAdded)
            {
                sse.Send("response.output_text.done", new
                {
                    type = "response.output_text.done",
                    item_id = messageItemId,
                    output_index = messageOutputIndex,
                    content_index = contentIndex,
                    text = textBuffer.ToString()
                });
                sse.Send("response.content_part.done", new
                {
                    type = "response.content_part.done",
                    item_id = messageItemId,
                    output_index = messageOutputIndex,
                    content_index = contentIndex,
                    part = new { type = "output_text", text = textBuffer.ToString(), annotations = Array.Empty<object>() }
                });
            }
            sse.Send("response.output_item.done", new
            {
                type = "response.output_item.done",
                output_index = messageOutputIndex,
                item = new
                {
                    type = "message",
                    id = messageItemId,
                    status = "completed",
                    role = "assistant",
                    content = new object[]
                    {
                        new { type = "output_text", text = textBuffer.ToString(), annotations = Array.Empty<object>() }
                    }
                }
            });
            messageItemClosed = true;
        }

        var reasoningProgress = new SyncProgress<string>(chunk =>
        {
            if (string.IsNullOrEmpty(chunk)) return;
            if (!reasoningItemAdded)
            {
                reasoningItemAdded = true;
                reasoningOutputIndex = nextOutputIndex++;
                sse.Send("response.output_item.added", new
                {
                    type = "response.output_item.added",
                    output_index = reasoningOutputIndex,
                    item = new
                    {
                        type = "reasoning",
                        id = reasoningItemId,
                        status = "in_progress",
                        summary = Array.Empty<object>()
                    }
                });
            }
            if (!reasoningPartAdded)
            {
                reasoningPartAdded = true;
                sse.Send("response.reasoning_summary_part.added", new
                {
                    type = "response.reasoning_summary_part.added",
                    item_id = reasoningItemId,
                    output_index = reasoningOutputIndex,
                    summary_index = reasoningSummaryIndex,
                    part = new { type = "summary_text", text = string.Empty }
                });
            }
            reasoningBuffer.Append(chunk);
            sse.Send("response.reasoning_summary_text.delta", new
            {
                type = "response.reasoning_summary_text.delta",
                item_id = reasoningItemId,
                output_index = reasoningOutputIndex,
                summary_index = reasoningSummaryIndex,
                delta = chunk
            });
        });

        var textProgress = new SyncProgress<string>(chunk =>
        {
            if (string.IsNullOrEmpty(chunk)) return;
            // If reasoning was streaming, close it before the message item starts.
            CloseReasoningIfOpen(sse, reasoningItemAdded, reasoningPartAdded, reasoningItemId, reasoningOutputIndex, reasoningSummaryIndex, reasoningBuffer.ToString(), ref reasoningClosed);
            if (!messageItemAdded)
            {
                messageItemAdded = true;
                messageOutputIndex = nextOutputIndex++;
                sse.Send("response.output_item.added", new
                {
                    type = "response.output_item.added",
                    output_index = messageOutputIndex,
                    item = new
                    {
                        type = "message",
                        id = messageItemId,
                        status = "in_progress",
                        role = "assistant",
                        content = Array.Empty<object>()
                    }
                });
            }
            if (!contentPartAdded)
            {
                contentPartAdded = true;
                sse.Send("response.content_part.added", new
                {
                    type = "response.content_part.added",
                    item_id = messageItemId,
                    output_index = messageOutputIndex,
                    content_index = contentIndex,
                    part = new { type = "output_text", text = string.Empty, annotations = Array.Empty<object>() }
                });
            }
            textBuffer.Append(chunk);
            sse.Send("response.output_text.delta", new
            {
                type = "response.output_text.delta",
                item_id = messageItemId,
                output_index = messageOutputIndex,
                content_index = contentIndex,
                delta = chunk
            });
        });

        var toolProgress = new SyncProgress<CopilotToolCallDelta>(delta =>
        {
            if (!toolItems.TryGetValue(delta.ToolCallId, out var state))
            {
                if (string.IsNullOrEmpty(delta.Name)) return;
                CloseReasoningIfOpen(sse, reasoningItemAdded, reasoningPartAdded, reasoningItemId, reasoningOutputIndex, reasoningSummaryIndex, reasoningBuffer.ToString(), ref reasoningClosed);
                CloseMessageItemIfOpen();
                state = new ToolItemState
                {
                    ItemId = $"fc_{Guid.NewGuid():N}",
                    OutputIndex = nextOutputIndex++,
                    Name = delta.Name,
                    Arguments = new StringBuilder()
                };
                toolItems[delta.ToolCallId] = state;
                sse.Send("response.output_item.added", new
                {
                    type = "response.output_item.added",
                    output_index = state.OutputIndex,
                    item = new
                    {
                        type = "function_call",
                        id = state.ItemId,
                        status = "in_progress",
                        call_id = delta.ToolCallId,
                        name = state.Name,
                        arguments = string.Empty
                    }
                });
            }
            if (!string.IsNullOrEmpty(delta.ArgumentsDelta))
            {
                state.Arguments.Append(delta.ArgumentsDelta);
                sse.Send("response.function_call_arguments.delta", new
                {
                    type = "response.function_call_arguments.delta",
                    item_id = state.ItemId,
                    output_index = state.OutputIndex,
                    delta = delta.ArgumentsDelta
                });
            }
        });

        var result = await backend.ChatAsync(chatRequest, textProgress, toolProgress, reasoningProgress, ct);

        // If reasoning ran but no text/tool followed (or wasn't streamed), close it now.
        CloseReasoningIfOpen(sse, reasoningItemAdded, reasoningPartAdded, reasoningItemId, reasoningOutputIndex, reasoningSummaryIndex, reasoningBuffer.ToString(), ref reasoningClosed);

        CloseMessageItemIfOpen();

        // Tool calls — for any final ToolRequest the SDK gave us at the end (no streamed deltas), emit a one-shot args delta.
        foreach (var call in result.ToolCalls)
        {
            if (!toolItems.TryGetValue(call.ToolCallId, out var state))
            {
                state = new ToolItemState
                {
                    ItemId = $"fc_{Guid.NewGuid():N}",
                    OutputIndex = nextOutputIndex++,
                    Name = call.Name,
                    Arguments = new StringBuilder()
                };
                toolItems[call.ToolCallId] = state;
                sse.Send("response.output_item.added", new
                {
                    type = "response.output_item.added",
                    output_index = state.OutputIndex,
                    item = new
                    {
                        type = "function_call",
                        id = state.ItemId,
                        status = "in_progress",
                        call_id = call.ToolCallId,
                        name = state.Name,
                        arguments = string.Empty
                    }
                });
            }
            if (state.Arguments.Length == 0 && !string.IsNullOrWhiteSpace(call.ArgumentsJson))
            {
                state.Arguments.Append(call.ArgumentsJson);
                sse.Send("response.function_call_arguments.delta", new
                {
                    type = "response.function_call_arguments.delta",
                    item_id = state.ItemId,
                    output_index = state.OutputIndex,
                    delta = call.ArgumentsJson
                });
            }
            sse.Send("response.function_call_arguments.done", new
            {
                type = "response.function_call_arguments.done",
                item_id = state.ItemId,
                output_index = state.OutputIndex,
                arguments = state.Arguments.ToString()
            });
            sse.Send("response.output_item.done", new
            {
                type = "response.output_item.done",
                output_index = state.OutputIndex,
                item = new
                {
                    type = "function_call",
                    id = state.ItemId,
                    status = "completed",
                    call_id = call.ToolCallId,
                    name = state.Name,
                    arguments = state.Arguments.ToString()
                }
            });
        }

        var final = BuildOutputItems(
            result,
            out var outputText,
            textBuffer.ToString(),
            toolItems,
            reasoningItemAdded ? (reasoningItemId, reasoningBuffer.ToString()) : null,
            messageItemAdded ? messageItemId : null);
        sse.Send("response.completed", new
        {
            type = "response.completed",
            response = new
            {
                id = responseId,
                @object = "response",
                created_at = createdAt,
                status = "completed",
                model = result.Model,
                output = final,
                output_text = outputText,
                usage = new
                {
                    input_tokens = result.Usage?.InputTokens ?? 0,
                    output_tokens = result.Usage?.OutputTokens ?? 0,
                    total_tokens = result.Usage?.TotalTokens ?? 0,
                    output_tokens_details = new
                    {
                        reasoning_tokens = result.Usage?.ReasoningTokens ?? 0
                    }
                }
            }
        });
    }

    private static void CloseReasoningIfOpen(
        AnthropicSseWriter sse,
        bool reasoningItemAdded,
        bool reasoningPartAdded,
        string reasoningItemId,
        int reasoningOutputIndex,
        int reasoningSummaryIndex,
        string reasoningText,
        ref bool reasoningClosed)
    {
        if (!reasoningItemAdded || reasoningClosed) return;
        reasoningClosed = true;
        if (reasoningPartAdded)
        {
            sse.Send("response.reasoning_summary_text.done", new
            {
                type = "response.reasoning_summary_text.done",
                item_id = reasoningItemId,
                output_index = reasoningOutputIndex,
                summary_index = reasoningSummaryIndex,
                text = reasoningText
            });
            sse.Send("response.reasoning_summary_part.done", new
            {
                type = "response.reasoning_summary_part.done",
                item_id = reasoningItemId,
                output_index = reasoningOutputIndex,
                summary_index = reasoningSummaryIndex,
                part = new { type = "summary_text", text = reasoningText }
            });
        }
        sse.Send("response.output_item.done", new
        {
            type = "response.output_item.done",
            output_index = reasoningOutputIndex,
            item = new
            {
                type = "reasoning",
                id = reasoningItemId,
                status = "completed",
                summary = new object[] { new { type = "summary_text", text = reasoningText } }
            }
        });
    }

    private static List<object> BuildOutputItems(CopilotChatResult result, out string outputText)
    {
        (string Id, string Text)? reasoning = null;
        if (!string.IsNullOrEmpty(result.ReasoningContent))
        {
            reasoning = (result.ReasoningId ?? $"rs_{Guid.NewGuid():N}", result.ReasoningContent!);
        }
        return BuildOutputItems(result, out outputText, result.Content, null, reasoning);
    }

    private static List<object> BuildOutputItems(
        CopilotChatResult result,
        out string outputText,
        string text,
        Dictionary<string, ToolItemState>? streamedTools,
        (string Id, string Text)? reasoning,
        string? messageItemId = null)
    {
        var normalizedToolCalls = result.ToolCalls;
        if (normalizedToolCalls.Count == 0 && ToolCallParser.TryExtract(text, out var parsedCalls, out var remainingText))
        {
            normalizedToolCalls = parsedCalls;
            text = remainingText;
        }

        var items = new List<object>();
        if (reasoning is { } r && !string.IsNullOrEmpty(r.Text))
        {
            items.Add(new
            {
                type = "reasoning",
                id = r.Id,
                status = "completed",
                summary = new object[] { new { type = "summary_text", text = r.Text } }
            });
        }
        if (!string.IsNullOrEmpty(text))
        {
            items.Add(new
            {
                type = "message",
                id = messageItemId ?? $"msg_{Guid.NewGuid():N}",
                status = "completed",
                role = "assistant",
                content = new object[]
                {
                    new { type = "output_text", text, annotations = Array.Empty<object>() }
                }
            });
        }
        foreach (var call in normalizedToolCalls)
        {
            string args = call.ArgumentsJson;
            string itemId = $"fc_{Guid.NewGuid():N}";
            if (streamedTools != null && streamedTools.TryGetValue(call.ToolCallId, out var st))
            {
                args = st.Arguments.Length > 0 ? st.Arguments.ToString() : args;
                itemId = st.ItemId;
            }
            items.Add(new
            {
                type = "function_call",
                id = itemId,
                status = "completed",
                call_id = call.ToolCallId,
                name = call.Name,
                arguments = args
            });
        }
        outputText = text ?? string.Empty;
        return items;
    }

    private static CopilotChatRequest BuildRequest(JsonElement root, string resolvedModel)
    {
        var systemMessages = new List<string>();
        var messages = new List<ChatMessage>();
        var attachments = new List<Attachment>();

        if (root.TryGetProperty("instructions", out var instr) && instr.ValueKind == JsonValueKind.String)
        {
            var s = instr.GetString();
            if (!string.IsNullOrWhiteSpace(s)) systemMessages.Add(s);
        }

        if (root.TryGetProperty("input", out var input))
        {
            ParseInput(input, systemMessages, messages, attachments);
        }

        var sampling = new SamplingHints
        {
            Temperature = root.TryGetProperty("temperature", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetDouble() : null,
            TopP = root.TryGetProperty("top_p", out var tp) && tp.ValueKind == JsonValueKind.Number ? tp.GetDouble() : null,
            MaxTokens = GetOptionalInt32(root, "max_output_tokens")
        };

        var tools = new List<ToolDefinition>();
        if (root.TryGetProperty("tools", out var toolsEl) && toolsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var tool in toolsEl.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.Object) continue;
                var type = tool.TryGetProperty("type", out var ty) ? ty.GetString() : null;
                if (!string.Equals(type, "function", StringComparison.OrdinalIgnoreCase)) continue;
                var name = tool.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                tools.Add(new ToolDefinition
                {
                    Name = name,
                    Description = tool.TryGetProperty("description", out var d) ? d.GetString() : null,
                    Parameters = tool.TryGetProperty("parameters", out var p) ? p : (JsonElement?)null
                });
            }
        }

        ToolChoice? toolChoice = null;
        if (root.TryGetProperty("tool_choice", out var tc))
        {
            toolChoice = ParseToolChoice(tc);
        }

        string? reasoningEffort = null;
        if (root.TryGetProperty("reasoning", out var reasoning) && reasoning.ValueKind == JsonValueKind.Object &&
            reasoning.TryGetProperty("effort", out var effort) && effort.ValueKind == JsonValueKind.String)
        {
            reasoningEffort = effort.GetString();
        }

        return new CopilotChatRequest
        {
            Model = resolvedModel,
            Messages = messages,
            SystemMessages = systemMessages,
            Attachments = attachments,
            Tools = tools,
            ToolChoice = toolChoice,
            SamplingHints = sampling,
            ReasoningEffort = reasoningEffort
        };
    }

    private static void ParseInput(
        JsonElement input,
        List<string> systemMessages,
        List<ChatMessage> messages,
        List<Attachment> attachments)
    {
        if (input.ValueKind == JsonValueKind.String)
        {
            messages.Add(new ChatMessage { Role = "user", Content = input.GetString() ?? string.Empty });
            return;
        }
        if (input.ValueKind != JsonValueKind.Array) return;

        foreach (var item in input.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = item.TryGetProperty("type", out var ty) ? ty.GetString() : "message";

            if (string.IsNullOrEmpty(type) || string.Equals(type, "message", StringComparison.OrdinalIgnoreCase))
            {
                var role = item.TryGetProperty("role", out var r) ? r.GetString() : "user";
                if (string.Equals(role, "system", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(role, "developer", StringComparison.OrdinalIgnoreCase))
                {
                    var (sysText, _) = FlattenInputContent(item);
                    if (!string.IsNullOrWhiteSpace(sysText)) systemMessages.Add(sysText);
                    continue;
                }
                var (text, msgAttachments) = FlattenInputContent(item);
                attachments.AddRange(msgAttachments);
                messages.Add(new ChatMessage
                {
                    Role = role ?? "user",
                    Content = text
                });
            }
            else if (string.Equals(type, "function_call", StringComparison.OrdinalIgnoreCase))
            {
                var callId = item.TryGetProperty("call_id", out var cid) ? cid.GetString() : item.TryGetProperty("id", out var id) ? id.GetString() : Guid.NewGuid().ToString("N");
                var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                var args = item.TryGetProperty("arguments", out var a)
                    ? (a.ValueKind == JsonValueKind.String ? a.GetString() ?? "{}" : a.GetRawText())
                    : "{}";
                if (!string.IsNullOrWhiteSpace(name))
                {
                    messages.Add(new ChatMessage
                    {
                        Role = "assistant",
                        ToolCalls = new List<CopilotToolCall>
                        {
                            new() { ToolCallId = callId ?? string.Empty, Name = name, ArgumentsJson = args, Type = "function" }
                        }
                    });
                }
            }
            else if (string.Equals(type, "function_call_output", StringComparison.OrdinalIgnoreCase))
            {
                var callId = item.TryGetProperty("call_id", out var cid) ? cid.GetString() : null;
                var output = item.TryGetProperty("output", out var o)
                    ? (o.ValueKind == JsonValueKind.String ? o.GetString() ?? string.Empty : o.GetRawText())
                    : string.Empty;
                messages.Add(new ChatMessage
                {
                    Role = "tool",
                    ToolCallId = callId,
                    Content = output
                });
            }
        }
    }

    private static (string Text, List<Attachment> Attachments) FlattenInputContent(JsonElement item)
    {
        var sb = new StringBuilder();
        var attachments = new List<Attachment>();
        if (!item.TryGetProperty("content", out var content)) return (string.Empty, attachments);

        if (content.ValueKind == JsonValueKind.String)
        {
            return (content.GetString() ?? string.Empty, attachments);
        }
        if (content.ValueKind != JsonValueKind.Array) return (string.Empty, attachments);

        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object) continue;
            var type = part.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "input_text":
                case "output_text":
                case "text":
                    if (part.TryGetProperty("text", out var text))
                    {
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append(text.GetString());
                    }
                    break;
                case "input_image":
                    string? url = null;
                    if (part.TryGetProperty("image_url", out var iu))
                    {
                        url = iu.ValueKind == JsonValueKind.String ? iu.GetString() : iu.TryGetProperty("url", out var u) ? u.GetString() : null;
                    }
                    if (!string.IsNullOrEmpty(url))
                    {
                        var attachment = OpenAiContentMapper.ConvertImageUrl(url);
                        if (attachment != null) attachments.Add(attachment);
                    }
                    break;
            }
        }
        return (sb.ToString(), attachments);
    }

    private static ToolChoice? ParseToolChoice(JsonElement tc)
    {
        if (tc.ValueKind == JsonValueKind.String)
        {
            var v = tc.GetString();
            return v switch
            {
                "none" => new ToolChoice { Mode = "none" },
                "required" => new ToolChoice { Mode = "required" },
                _ => new ToolChoice { Mode = "auto" }
            };
        }
        if (tc.ValueKind == JsonValueKind.Object &&
            tc.TryGetProperty("type", out var type) &&
            string.Equals(type.GetString(), "function", StringComparison.OrdinalIgnoreCase) &&
            tc.TryGetProperty("name", out var name))
        {
            return new ToolChoice { Mode = "function", FunctionName = name.GetString() };
        }
        return null;
    }

    private static int? GetOptionalInt32(JsonElement value, string propertyName)
    {
        if (!value.TryGetProperty(propertyName, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out var result) || result <= 0)
        {
            throw new ApiException(400, "invalid_request_error", $"'{propertyName}' must be a positive integer.", "invalid_request_error");
        }
        return result;
    }

    private static string? GetOptionalString(JsonElement value, string propertyName)
    {
        if (!value.TryGetProperty(propertyName, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (property.ValueKind != JsonValueKind.String)
        {
            throw new ApiException(400, "invalid_request_error", $"'{propertyName}' must be a string.", "invalid_request_error");
        }
        return property.GetString();
    }

    private static async Task<string> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        using var reader = new StreamReader(request.Body);
        return await reader.ReadToEndAsync(ct);
    }

    private sealed class ToolItemState
    {
        public string ItemId { get; init; } = string.Empty;
        public int OutputIndex { get; init; }
        public string Name { get; init; } = string.Empty;
        public StringBuilder Arguments { get; init; } = new();
    }
}
