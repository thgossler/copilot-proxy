// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text.Json;
using CopilotProxy.Models;
using CopilotProxy.Services;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace CopilotProxy.Endpoints;

public static class AnthropicEndpoints
{
    private const string CacheControlHeaderName = "x-copilot-proxy-cache";

    public static void Map(WebApplication app)
    {
        app.MapPost("/v1/messages", async (HttpContext context, IChatBackend backend, ModelCatalog catalog, IAzureFoundryProxy azureProxy, IAutoModelResolver autoResolver, CancellationToken ct) =>
        {
            var rawBody = await ReadBodyAsStringAsync(context.Request, ct);
            var request = ApiRequestParser.Deserialize<AnthropicMessagesRequest>(rawBody, JsonOpts);
            ValidateMessages(request);

            var isRouterModel = autoResolver.IsRouterModel(request.Model);
            Model? localModel = null;
            var resolvedModel = request.Model ?? "unknown";
            if (!isRouterModel)
            {
                localModel = await catalog.FindModelAsync(request.Model, ct);
                if (localModel == null && !string.IsNullOrWhiteSpace(request.Model) && azureProxy.CanRoute(request.Model))
                {
                    await azureProxy.ProxyAsync(context, "messages", request.Model, rawBody, ct);
                    return;
                }
                if (localModel == null)
                {
                    throw new ApiException(
                        404,
                        "not_found_error",
                        $"Model '{request.Model}' is not available via GitHub Copilot.",
                        "not_found_error");
                }
                resolvedModel = localModel.Id ?? localModel.Name ?? resolvedModel;
            }

            var (chatRequest, cacheControlSeen) = AnthropicMapper.BuildChatRequest(request, resolvedModel);
            var routingDecision = await AutoRoutingHttp.ResolveAsync(context, autoResolver, chatRequest, ct, request.Metadata);
            if (routingDecision?.Target.Provider == AutoRoutingProvider.Copilot)
            {
                localModel = await catalog.FindModelAsync(chatRequest.Model, ct);
                if (localModel == null)
                {
                    throw new ApiException(404, "not_found_error", $"Model '{chatRequest.Model}' is not available via GitHub Copilot.", "not_found_error");
                }
                chatRequest.Model = localModel.Id ?? localModel.Name ?? chatRequest.Model;
            }
            if (localModel != null)
            {
                ModelRequestNormalizer.Apply(chatRequest, localModel);
            }
            resolvedModel = chatRequest.Model ?? resolvedModel;
            chatRequest.RequestHeaders = RequestHeaderForwarder.Extract(context.Request.Headers);

            if (cacheControlSeen)
            {
                context.Response.Headers[CacheControlHeaderName] = "ignored";
            }

            if (request.Stream)
            {
                await StreamAsync(context, backend, chatRequest, request, ct);
                return;
            }

            var result = await backend.ChatAsync(chatRequest, null, null, null, ct);
            var response = AnthropicMapper.BuildResponse(result, resolvedModel, emitThinking: AnthropicMapper.EmitsThinking(request.Thinking));
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(response, ct);
        });

        app.MapPost("/v1/messages/count_tokens", async (HttpContext context, ModelCatalog catalog, CancellationToken ct) =>
        {
            var rawBody = await ReadBodyAsStringAsync(context.Request, ct);
            var request = ApiRequestParser.Deserialize<AnthropicCountTokensRequest>(rawBody, JsonOpts);
            if (request.Messages is not { Count: > 0 })
            {
                throw new ApiException(400, "invalid_request_error", "'messages' must contain at least one message.", "invalid_request_error");
            }
            // Validate model exists (best-effort) — if it doesn't, count_tokens still proceeds (Anthropic accepts unknown models).
            _ = await catalog.FindModelAsync(request.Model, ct);
            var tokens = AnthropicMapper.EstimateTokens(request);
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new { input_tokens = tokens }, ct);
        });
    }

    private static void ValidateMessages(AnthropicMessagesRequest request)
    {
        if (request.Messages is not { Count: > 0 })
        {
            throw new ApiException(400, "invalid_request_error", "'messages' must contain at least one message.", "invalid_request_error");
        }

        if (request.Messages.Any(message => message == null || string.IsNullOrWhiteSpace(message.Role)))
        {
            throw new ApiException(400, "invalid_request_error", "Each message must specify a role.", "invalid_request_error");
        }
    }

    private static async Task StreamAsync(
        HttpContext context,
        IChatBackend backend,
        CopilotChatRequest chatRequest,
        AnthropicMessagesRequest originalRequest,
        CancellationToken ct)
    {
        context.Response.Headers.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers["X-Accel-Buffering"] = "no";

        var messageId = $"msg_{Guid.NewGuid():N}";
        var modelLabel = chatRequest.Model ?? "unknown";
        var emitThinking = AnthropicMapper.EmitsThinking(originalRequest.Thinking);

        await using var sse = new AnthropicSseWriter(context.Response, ct);

        // message_start
        sse.Send("message_start", new
        {
            type = "message_start",
            message = new
            {
                id = messageId,
                type = "message",
                role = "assistant",
                model = modelLabel,
                content = Array.Empty<object>(),
                stop_reason = (string?)null,
                stop_sequence = (string?)null,
                usage = new { input_tokens = 0, output_tokens = 0 }
            }
        });

        var nextBlockIndex = 0;
        var textBlockIndex = -1;
        var reasoningBlockIndex = -1;
        var activeBlockIndex = -1;
        var closedBlockIndexes = new HashSet<int>();
        var toolBlocks = new Dictionary<string, (int Index, string Name)>(StringComparer.Ordinal);
        var emittedAnyToolDelta = new HashSet<string>(StringComparer.Ordinal);
        CopilotUsageInfo? usage = null;

        void CloseBlock(int index)
        {
            if (index < 0 || !closedBlockIndexes.Add(index))
            {
                return;
            }
            sse.Send("content_block_stop", new { type = "content_block_stop", index });
            if (activeBlockIndex == index)
            {
                activeBlockIndex = -1;
            }
        }

        void ActivateBlock(int index)
        {
            CloseBlock(activeBlockIndex);
            activeBlockIndex = index;
        }

        var textProgress = new SyncProgress<string>(chunk =>
        {
            if (string.IsNullOrEmpty(chunk)) return;
            if (textBlockIndex < 0 || closedBlockIndexes.Contains(textBlockIndex))
            {
                textBlockIndex = nextBlockIndex++;
                ActivateBlock(textBlockIndex);
                sse.Send("content_block_start", new
                {
                    type = "content_block_start",
                    index = textBlockIndex,
                    content_block = new { type = "text", text = string.Empty }
                });
            }
            sse.Send("content_block_delta", new
            {
                type = "content_block_delta",
                index = textBlockIndex,
                delta = new { type = "text_delta", text = chunk }
            });
        });

        IProgress<string>? reasoningProgress = null;
        if (emitThinking)
        {
            reasoningProgress = new SyncProgress<string>(chunk =>
            {
                if (string.IsNullOrEmpty(chunk)) return;
                if (reasoningBlockIndex < 0 || closedBlockIndexes.Contains(reasoningBlockIndex))
                {
                    reasoningBlockIndex = nextBlockIndex++;
                    ActivateBlock(reasoningBlockIndex);
                    sse.Send("content_block_start", new
                    {
                        type = "content_block_start",
                        index = reasoningBlockIndex,
                        content_block = new { type = "thinking", thinking = string.Empty }
                    });
                }
                sse.Send("content_block_delta", new
                {
                    type = "content_block_delta",
                    index = reasoningBlockIndex,
                    delta = new { type = "thinking_delta", thinking = chunk }
                });
            });
        }

        var toolProgress = new SyncProgress<CopilotToolCallDelta>(delta =>
        {
            if (!toolBlocks.TryGetValue(delta.ToolCallId, out var entry))
            {
                if (string.IsNullOrEmpty(delta.Name))
                {
                    return;
                }
                var idx = nextBlockIndex++;
                toolBlocks[delta.ToolCallId] = (idx, delta.Name);
                ActivateBlock(idx);
                sse.Send("content_block_start", new
                {
                    type = "content_block_start",
                    index = idx,
                    content_block = new
                    {
                        type = "tool_use",
                        id = delta.ToolCallId,
                        name = delta.Name,
                        input = new { }
                    }
                });
                entry = (idx, delta.Name);
            }
            if (!string.IsNullOrEmpty(delta.ArgumentsDelta))
            {
                emittedAnyToolDelta.Add(delta.ToolCallId);
                sse.Send("content_block_delta", new
                {
                    type = "content_block_delta",
                    index = entry.Index,
                    delta = new { type = "input_json_delta", partial_json = delta.ArgumentsDelta }
                });
            }
        });

        var result = await backend.ChatAsync(chatRequest, textProgress, toolProgress, reasoningProgress, ct);
        usage = result.Usage;

        // For tool_use blocks where we never emitted a partial_json (because SDK only gave us the final ToolRequest),
        // emit one input_json_delta with the full arguments before stop, so clients can parse.
        foreach (var call in result.ToolCalls)
        {
            if (!toolBlocks.TryGetValue(call.ToolCallId, out var entry))
            {
                var idx = nextBlockIndex++;
                toolBlocks[call.ToolCallId] = (idx, call.Name);
                ActivateBlock(idx);
                sse.Send("content_block_start", new
                {
                    type = "content_block_start",
                    index = idx,
                    content_block = new
                    {
                        type = "tool_use",
                        id = call.ToolCallId,
                        name = call.Name,
                        input = new { }
                    }
                });
                entry = (idx, call.Name);
            }
            if (!emittedAnyToolDelta.Contains(call.ToolCallId) && !string.IsNullOrWhiteSpace(call.ArgumentsJson))
            {
                sse.Send("content_block_delta", new
                {
                    type = "content_block_delta",
                    index = entry.Index,
                    delta = new { type = "input_json_delta", partial_json = call.ArgumentsJson }
                });
            }
            CloseBlock(entry.Index);
        }

        CloseBlock(activeBlockIndex);
        var stopReason = AnthropicMapper.MapStopReason(result.StopReason, result.StopSequence, result.ToolCalls.Count > 0);
        var anthropicUsage = AnthropicMapper.MapUsage(usage);
        var finalDelta = new Dictionary<string, object?>
        {
            ["stop_reason"] = stopReason,
            ["stop_sequence"] = stopReason == "stop_sequence" ? result.StopSequence : null
        };
        if (result.SafeguardResults != null)
        {
            finalDelta["safeguard_results"] = AnthropicMapper.MapSafeguardResults(result.SafeguardResults);
        }
        sse.Send("message_delta", new
        {
            type = "message_delta",
            delta = finalDelta,
            usage = new
            {
                input_tokens = anthropicUsage.InputTokens,
                output_tokens = anthropicUsage.OutputTokens,
                cache_read_input_tokens = anthropicUsage.CacheReadInputTokens,
                cache_creation_input_tokens = anthropicUsage.CacheCreationInputTokens
            }
        });
        sse.Send("message_stop", new { type = "message_stop" });
    }

    private static async Task<string> ReadBodyAsStringAsync(HttpRequest request, CancellationToken ct)
    {
        using var reader = new StreamReader(request.Body);
        return await reader.ReadToEndAsync(ct);
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
}
