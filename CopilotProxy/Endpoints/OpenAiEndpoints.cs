// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using CopilotProxy.Models;
using CopilotProxy.Services;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using System.Text.Json;

namespace CopilotProxy.Endpoints;

public static class OpenAiEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/v1/models", async (HttpContext context, ModelCatalog catalog, IAzureFoundryProxy azureProxy, IAutoModelResolver autoResolver, CancellationToken ct) =>
        {
            var models = autoResolver.IsEnabled && !autoResolver.UsesCopilot
                ? Array.Empty<Model>()
                : await catalog.GetModelsAsync(ct);
            var anthropicShape = ApiErrorResponder.DetectStyle(context.Request) == ApiStyle.Anthropic;

            var local = models.Select(m =>
            {
                // Catalog limits describe the long-context tier; sessions run on the default tier's prompt budget.
                var defaultTierPrompt = (long?)m.Billing?.TokenPrices?.MaxPromptTokens;
                var maxOutput = (long?)m.Capabilities?.Limits?.MaxOutputTokens;
                return new
                {
                    id = m.Id ?? m.Name ?? "unknown",
                    name = m.Name ?? m.Id ?? "unknown",
                    vision = m.Capabilities?.Supports?.Vision == true,
                    contextWindow = defaultTierPrompt + maxOutput ?? defaultTierPrompt ?? (long?)m.Capabilities?.Limits?.MaxContextWindowTokens,
                    maxPrompt = defaultTierPrompt ?? (long?)m.Capabilities?.Limits?.MaxPromptTokens,
                    maxOutput
                };
            }).ToList();

            var combined = local
                .Concat(autoResolver.IsEnabled
                    ? [new { id = autoResolver.VirtualModel, name = autoResolver.VirtualModel, vision = false, contextWindow = (long?)null, maxPrompt = (long?)null, maxOutput = (long?)null }]
                    : [])
                .Concat(azureProxy.IsEnabled
                    ? azureProxy.Deployments.Select(d => new { id = d, name = d, vision = false, contextWindow = (long?)null, maxPrompt = (long?)null, maxOutput = (long?)null })
                    : [])
                .Where(x => !string.IsNullOrEmpty(x.id))
                .GroupBy(x => x.id)
                .Select(g => g.First())
                .ToList();

            if (anthropicShape)
            {
                var data = combined.Select(x => new
                {
                    type = "model",
                    id = x.id,
                    display_name = x.name,
                    created_at = DateTimeOffset.UtcNow.ToString("o")
                }).ToList();
                return Results.Json(new
                {
                    data,
                    has_more = false,
                    first_id = data.FirstOrDefault()?.id,
                    last_id = data.LastOrDefault()?.id
                });
            }

            var openAiData = combined.Select(x => new
            {
                id = x.id,
                @object = "model",
                created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                owned_by = "github-copilot",
                // Non-standard limits let clients size context compaction and output budgets.
                context_window = x.contextWindow,
                max_prompt_tokens = x.maxPrompt,
                max_output_tokens = x.maxOutput
            });
            return Results.Json(new { @object = "list", data = openAiData });
        });

        app.MapPost("/v1/chat/completions", async (HttpContext context, IChatBackend backend, ModelCatalog catalog, IAzureFoundryProxy azureProxy, IAutoModelResolver autoResolver, CancellationToken ct) =>
        {
            var rawBody = await ReadBodyAsStringAsync(context.Request, ct);
            var request = DeserializeChatRequest(rawBody);
            ValidateChatRequest(request);

            Model? localModel;
            var chatRequest = BuildChatRequest(request, request.Model ?? string.Empty);
            var routingDecision = await AutoRoutingHttp.ResolveAsync(context, autoResolver, chatRequest, ct, request.Metadata);
            if (routingDecision?.Target.Provider == AutoRoutingProvider.Copilot)
            {
                localModel = await catalog.FindModelAsync(chatRequest.Model, ct);
            }
            else if (routingDecision?.Target.Provider == AutoRoutingProvider.Custom)
            {
                localModel = null;
            }
            else
            {
                localModel = await catalog.FindModelAsync(request.Model, ct);
                if (localModel == null && !string.IsNullOrWhiteSpace(request.Model) && azureProxy.CanRoute(request.Model))
                {
                    await azureProxy.ProxyAsync(context, "chat/completions", request.Model, rawBody, ct);
                    return;
                }
                if (localModel != null)
                {
                    chatRequest.Model = localModel.Id ?? localModel.Name ?? request.Model;
                }
            }

            if (routingDecision == null && localModel == null ||
                routingDecision?.Target.Provider == AutoRoutingProvider.Copilot && localModel == null)
            {
                throw new ApiException(
                    404,
                    "model_not_found",
                    $"Model '{chatRequest.Model ?? request.Model}' is not available in local Copilot models and is not configured for Azure Foundry fallback.");
            }

            if (localModel != null)
            {
                ModelRequestNormalizer.Apply(chatRequest, localModel);
            }
            chatRequest.RequestHeaders = RequestHeaderForwarder.Extract(context.Request.Headers);

            if (request.Stream)
            {
                await StreamChatAsync(context, backend, chatRequest, ct);
                return;
            }

            await BufferedChatAsync(context, backend, chatRequest, ct);
        });

        app.MapPost("/v1/completions", async (HttpContext context, IChatBackend backend, ModelCatalog catalog, IAzureFoundryProxy azureProxy, IAutoModelResolver autoResolver, CancellationToken ct) =>
        {
            var rawBody = await ReadBodyAsStringAsync(context.Request, ct);
            var request = ApiRequestParser.Deserialize<OpenAiCompletionRequest>(rawBody, JsonOpts);
            if (request.Prompt == null)
            {
                throw new ApiException(400, "invalid_request_error", "'prompt' is required.", "invalid_request_error");
            }

            var chatRequest = new CopilotChatRequest
            {
                Model = request.Model,
                Messages = new List<ChatMessage>
                {
                    new() { Role = "user", Content = request.Prompt }
                },
                SamplingHints = new SamplingHints
                {
                    Temperature = request.Temperature,
                    MaxTokens = request.MaxTokens
                }
            };
            var routingDecision = await AutoRoutingHttp.ResolveAsync(context, autoResolver, chatRequest, ct);
            Model? localModel;
            if (routingDecision?.Target.Provider == AutoRoutingProvider.Copilot)
            {
                localModel = await catalog.FindModelAsync(chatRequest.Model, ct);
            }
            else if (routingDecision?.Target.Provider == AutoRoutingProvider.Custom)
            {
                localModel = null;
            }
            else
            {
                localModel = await catalog.FindModelAsync(request.Model, ct);
                if (localModel == null && !string.IsNullOrWhiteSpace(request.Model) && azureProxy.CanRoute(request.Model))
                {
                    await azureProxy.ProxyAsync(context, "completions", request.Model, rawBody, ct);
                    return;
                }
                if (localModel != null)
                {
                    chatRequest.Model = localModel.Id ?? localModel.Name ?? request.Model;
                }
            }

            if (routingDecision == null && localModel == null ||
                routingDecision?.Target.Provider == AutoRoutingProvider.Copilot && localModel == null)
            {
                throw new ApiException(404, "model_not_found", $"Model '{chatRequest.Model ?? request.Model}' is not available via GitHub Copilot.");
            }
            if (localModel != null)
            {
                ModelRequestNormalizer.Apply(chatRequest, localModel);
            }
            chatRequest.RequestHeaders = RequestHeaderForwarder.Extract(context.Request.Headers);

            if (request.Stream)
            {
                context.Response.Headers.ContentType = "text/event-stream";
                context.Response.Headers.CacheControl = "no-cache";

                var id = $"cmpl_{Guid.NewGuid():N}";
                var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                await using var writer = new SseWriter(context.Response, ct, x => x);
                var progress = new SyncProgress<string>(chunk =>
                {
                    var payload = new
                    {
                        id,
                        @object = "text_completion",
                        created,
                        model = chatRequest.Model ?? "unknown",
                        choices = new[] { new { index = 0, text = chunk, finish_reason = (string?)null } }
                    };
                    writer.Report(SseWriter.ToSseJson(payload));
                });

                var result = await backend.ChatAsync(chatRequest, progress, null, null, ct);
                writer.Report(SseWriter.ToSseJson(new
                {
                    id,
                    @object = "text_completion",
                    created,
                    model = result.Model,
                    choices = new[] { new { index = 0, text = string.Empty, finish_reason = ToFinishReason(result.StopReason) } },
                    usage = ToOpenAiUsage(result.Usage)
                }));
                writer.Report("data: [DONE]\n\n");
                return;
            }

            var nonStreamResult = await backend.ChatAsync(chatRequest, null, null, null, ct);
            var response = new OpenAiCompletionResponse
            {
                Id = $"cmpl_{Guid.NewGuid():N}",
                Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Model = nonStreamResult.Model,
                Choices = new List<OpenAiCompletionChoice>
                {
                    new() { Index = 0, Text = nonStreamResult.Content, FinishReason = ToFinishReason(nonStreamResult.StopReason) }
                },
                Usage = ToOpenAiUsage(nonStreamResult.Usage)
            };

            await context.Response.WriteAsJsonAsync(response, ct);
        });

        app.MapPost("/v1/embeddings", async (HttpContext context, ModelCatalog catalog, IAzureFoundryProxy azureProxy, CancellationToken ct) =>
        {
            var rawBody = await ReadBodyAsStringAsync(context.Request, ct);
            var request = ApiRequestParser.Deserialize<OpenAiEmbeddingsRequest>(rawBody, JsonOpts);
            if (!string.IsNullOrWhiteSpace(request.Model) && azureProxy.CanRoute(request.Model))
            {
                await azureProxy.ProxyAsync(context, "embeddings", request.Model, rawBody, ct);
                return;
            }
            await EnsureModelExistsOrThrow(catalog, request.Model, ct);
            throw new ApiException(
                501,
                "unsupported_capability",
                "Embeddings are not exposed by the current Microsoft Copilot SDK transport. Configure --azure-foundry-deployments to route an embeddings deployment.",
                "invalid_request_error");
        });

        app.MapPost("/v1/images/generations", async (HttpContext context, ModelCatalog catalog, IAzureFoundryProxy azureProxy, CancellationToken ct) =>
        {
            var rawBody = await ReadBodyAsStringAsync(context.Request, ct);
            var request = ApiRequestParser.Deserialize<OpenAiImageGenerationRequest>(rawBody, JsonOpts);
            if (!string.IsNullOrWhiteSpace(request.Model) && azureProxy.CanRoute(request.Model))
            {
                await azureProxy.ProxyAsync(context, "images/generations", request.Model, rawBody, ct);
                return;
            }
            await EnsureModelExistsOrThrow(catalog, request.Model, ct);
            throw new ApiException(
                501,
                "unsupported_capability",
                "Image generation is not exposed by the current Microsoft Copilot SDK transport. Configure --azure-foundry-deployments to route an image deployment.",
                "invalid_request_error");
        });
    }

    private static CopilotChatRequest BuildChatRequest(OpenAiChatCompletionRequest request, string resolvedModel)
    {
        var systemMessages = new List<string>();
        var messages = new List<ChatMessage>();
        var attachments = new List<Attachment>();

        foreach (var msg in request.Messages)
        {
            if (string.Equals(msg.Role, "system", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(msg.Role, "developer", StringComparison.OrdinalIgnoreCase))
            {
                var text = OpenAiContentMapper.FlattenText(msg.Content);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    systemMessages.Add(text);
                }
                continue;
            }

            var messageAttachments = new List<Attachment>();
            var content = OpenAiContentMapper.Flatten(msg.Content, attachments, messageAttachments);

            messages.Add(new ChatMessage
            {
                Role = msg.Role,
                Content = content,
                ToolCallId = msg.ToolCallId,
                Attachments = messageAttachments,
                ToolCalls = msg.ToolCalls?.Select(tc => new CopilotToolCall
                {
                    ToolCallId = tc.Id,
                    Name = tc.Function.Name!,
                    ArgumentsJson = tc.Function.Arguments,
                    Type = tc.Type
                }).ToList() ?? new List<CopilotToolCall>()
            });
        }

        var stop = ParseStop(request.Stop);

        return new CopilotChatRequest
        {
            Model = resolvedModel,
            Messages = messages,
            SystemMessages = systemMessages,
            Attachments = attachments,
            Tools = (request.Tools ?? new List<OpenAiTool>()).Select(t => new ToolDefinition
            {
                Name = t.Function.Name,
                Description = t.Function.Description,
                Parameters = t.Function.Parameters
            }).ToList(),
            ToolChoice = ParseToolChoice(request.ToolChoice),
            ResponseFormat = request.ResponseFormat == null ? null : new ResponseFormatHint
            {
                Type = request.ResponseFormat.Type ?? "text",
                Schema = request.ResponseFormat.JsonSchema?.Schema,
                SchemaName = request.ResponseFormat.JsonSchema?.Name
            },
            SamplingHints = new SamplingHints
            {
                Temperature = request.Temperature,
                TopP = request.TopP,
                MaxTokens = request.MaxCompletionTokens ?? request.MaxTokens,
                Stop = stop,
                Seed = request.Seed
            },
            ReasoningEffort = request.ReasoningEffort,
            AllowParallelToolCalls = request.ParallelToolCalls == false ? false : null
        };
    }

    private static async Task BufferedChatAsync(HttpContext context, IChatBackend backend, CopilotChatRequest chatRequest, CancellationToken ct)
    {
        var result = await backend.ChatAsync(chatRequest, null, null, null, ct);
        var toolCalls = ToOpenAiToolCalls(result.ToolCalls);
        var content = string.IsNullOrEmpty(result.Content) ? null : result.Content;
        if (toolCalls.Count == 0 && TryExtractToolCalls(result.Content, out var parsed))
        {
            toolCalls = parsed;
            content = null;
        }

        var hasToolCalls = toolCalls.Count > 0;
        var response = new OpenAiChatCompletionResponse
        {
            Id = $"chatcmpl_{Guid.NewGuid():N}",
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Model = result.Model,
            Choices = new List<OpenAiChatChoice>
            {
                new()
                {
                    Index = 0,
                    Message = new OpenAiAssistantMessage
                    {
                        Role = "assistant",
                        Content = hasToolCalls ? content : result.Content,
                        ReasoningContent = result.ReasoningContent,
                        ToolCalls = hasToolCalls ? toolCalls : null
                    },
                    FinishReason = hasToolCalls && result.StopReason != "length" ? "tool_calls" : ToFinishReason(result.StopReason)
                }
            },
            Usage = ToOpenAiUsage(result.Usage)
        };

        await context.Response.WriteAsJsonAsync(response, ct);
    }

    private static async Task StreamChatAsync(HttpContext context, IChatBackend backend, CopilotChatRequest chatRequest, CancellationToken ct)
    {
        context.Response.Headers.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";

        var id = $"chatcmpl_{Guid.NewGuid():N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var wroteRole = false;
        var toolIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        var nextToolIndex = 0;
        var pendingToolArgs = new Dictionary<string, System.Text.StringBuilder>(StringComparer.Ordinal);
        var pendingToolNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var emittedToolStarts = new HashSet<string>(StringComparer.Ordinal);

        await using var writer = new SseWriter(
            context.Response,
            ct,
            x => x,
            keepAliveInterval: TimeSpan.FromSeconds(15),
            keepAlivePayload: ": ping\n\n");

        var textProgress = new SyncProgress<string>(chunk =>
        {
            var delta = new OpenAiChatDelta
            {
                Role = wroteRole ? null : "assistant",
                Content = chunk
            };
            wroteRole = true;
            writer.Report(SseWriter.ToSseJson(new OpenAiChatStreamChunk
            {
                Id = id,
                Created = created,
                Model = chatRequest.Model ?? "unknown",
                Choices = new List<OpenAiChatStreamChoice>
                {
                    new() { Index = 0, Delta = delta }
                }
            }));
        });

        var reportToolDelta = new Action<CopilotToolCallDelta>(delta =>
        {
            if (!toolIndexById.TryGetValue(delta.ToolCallId, out var toolIndex))
            {
                toolIndex = nextToolIndex++;
                toolIndexById[delta.ToolCallId] = toolIndex;
                pendingToolArgs[delta.ToolCallId] = new System.Text.StringBuilder();
            }

            if (!string.IsNullOrWhiteSpace(delta.Name))
            {
                pendingToolNames[delta.ToolCallId] = delta.Name;
            }
            if (!string.IsNullOrEmpty(delta.ArgumentsDelta))
            {
                pendingToolArgs[delta.ToolCallId].Append(delta.ArgumentsDelta);
            }

            var role = wroteRole ? null : "assistant";
            wroteRole = true;
            var isFirstChunk = emittedToolStarts.Add(delta.ToolCallId);
            writer.Report(SseWriter.ToSseJson(new OpenAiChatStreamChunk
            {
                Id = id,
                Created = created,
                Model = chatRequest.Model ?? "unknown",
                Choices = new List<OpenAiChatStreamChoice>
                {
                    new()
                    {
                        Index = 0,
                        Delta = new OpenAiChatDelta
                        {
                            Role = role,
                            ToolCalls = new List<OpenAiToolCallDelta>
                            {
                                new()
                                {
                                    Index = toolIndex,
                                    Id = isFirstChunk ? delta.ToolCallId : null,
                                    Type = isFirstChunk ? "function" : null,
                                    Function = new OpenAiToolCallFunction
                                    {
                                        Name = isFirstChunk ? pendingToolNames.GetValueOrDefault(delta.ToolCallId) : null,
                                        Arguments = delta.ArgumentsDelta
                                    }
                                }
                            }
                        }
                    }
                }
            }));
        });
        var toolProgress = new SyncProgress<CopilotToolCallDelta>(reportToolDelta);
        var reasoningProgress = new SyncProgress<string>(chunk =>
        {
            var role = wroteRole ? null : "assistant";
            wroteRole = true;
            writer.Report(SseWriter.ToSseJson(new OpenAiChatStreamChunk
            {
                Id = id,
                Created = created,
                Model = chatRequest.Model ?? "unknown",
                Choices = new List<OpenAiChatStreamChoice>
                {
                    new() { Index = 0, Delta = new OpenAiChatDelta { Role = role, ReasoningContent = chunk } }
                }
            }));
        });

        var streamResult = await backend.ChatAsync(chatRequest, textProgress, toolProgress, reasoningProgress, ct);
        foreach (var call in streamResult.ToolCalls)
        {
            var emitted = pendingToolArgs.TryGetValue(call.ToolCallId, out var builder)
                ? builder.ToString()
                : string.Empty;
            var remaining = emitted.Length == 0
                ? call.ArgumentsJson
                : call.ArgumentsJson.StartsWith(emitted, StringComparison.Ordinal)
                    ? call.ArgumentsJson[emitted.Length..]
                    : string.Empty;
            if (!string.IsNullOrEmpty(remaining))
            {
                reportToolDelta(new CopilotToolCallDelta
                {
                    ToolCallId = call.ToolCallId,
                    Name = call.Name,
                    ArgumentsDelta = remaining
                });
            }
        }

        var hasToolCalls = streamResult.ToolCalls.Count > 0;
        var finishReason = hasToolCalls && streamResult.StopReason != "length" ? "tool_calls" : ToFinishReason(streamResult.StopReason);

        var finalChunk = new OpenAiChatStreamChunk
        {
            Id = id,
            Created = created,
            Model = chatRequest.Model ?? "unknown",
            Choices = new List<OpenAiChatStreamChoice>
            {
                new()
                {
                    Index = 0,
                    Delta = new OpenAiChatDelta(),
                    FinishReason = finishReason
                }
            },
            Usage = ToOpenAiUsage(streamResult.Usage)
        };
        writer.Report(SseWriter.ToSseJson(finalChunk));
        writer.Report("data: [DONE]\n\n");
    }

    public static OpenAiUsage? ToOpenAiUsage(CopilotUsageInfo? usage)
    {
        if (usage == null) return null;
        return new OpenAiUsage
        {
            PromptTokens = usage.InputTokens,
            CompletionTokens = usage.OutputTokens,
            TotalTokens = usage.TotalTokens,
            PromptTokensDetails = new OpenAiPromptTokensDetails { CachedTokens = usage.CacheReadTokens },
            CompletionTokensDetails = new OpenAiCompletionTokensDetails { ReasoningTokens = usage.ReasoningTokens }
        };
    }

    private static string ToFinishReason(string stopReason) => stopReason switch
    {
        "length" => "length",
        "content_filter" => "content_filter",
        "tool_calls" => "tool_calls",
        _ => "stop"
    };

    private static List<OpenAiToolCall> ToOpenAiToolCalls(List<CopilotToolCall> toolCalls)
    {
        return toolCalls.Select(t => new OpenAiToolCall
        {
            Id = t.ToolCallId,
            Type = "function",
            Function = new OpenAiToolCallFunction
            {
                Name = t.Name,
                Arguments = t.ArgumentsJson
            }
        }).ToList();
    }

    private static bool TryExtractToolCalls(string content, out List<OpenAiToolCall> toolCalls)
    {
        if (!ToolCallParser.TryExtract(content, out var parsedCalls, out _))
        {
            toolCalls = new List<OpenAiToolCall>();
            return false;
        }

        toolCalls = ToOpenAiToolCalls(parsedCalls);
        return toolCalls.Count > 0;
    }

    private static async Task EnsureModelExistsOrThrow(ModelCatalog catalog, string? requestedModel, CancellationToken ct)
    {
        var model = await catalog.FindModelAsync(requestedModel, ct);
        if (model == null)
        {
            throw new ApiException(404, "model_not_found", $"Model '{requestedModel}' is not available via GitHub Copilot.");
        }
    }

    private static OpenAiChatCompletionRequest DeserializeChatRequest(string rawBody)
    {
        return ApiRequestParser.Deserialize<OpenAiChatCompletionRequest>(rawBody, JsonOpts);
    }

    private static void ValidateChatRequest(OpenAiChatCompletionRequest request)
    {
        if (request.Messages is not { Count: > 0 })
        {
            throw new ApiException(400, "invalid_request_error", "'messages' must contain at least one message.", "invalid_request_error");
        }

        if (request.Messages.Any(message => message == null || string.IsNullOrWhiteSpace(message.Role)))
        {
            throw new ApiException(400, "invalid_request_error", "Each message must specify a role.", "invalid_request_error");
        }

        if (request.Tools?.Any(tool => tool == null || tool.Function == null || string.IsNullOrWhiteSpace(tool.Function.Name)) == true)
        {
            throw new ApiException(400, "invalid_request_error", "Each tool must contain a function with a name.", "invalid_request_error");
        }

        if (request.Messages.Any(message => message.ToolCalls?.Any(call =>
                call == null || call.Function == null || string.IsNullOrWhiteSpace(call.Function.Name)) == true))
        {
            throw new ApiException(400, "invalid_request_error", "Each tool call must contain a function with a name.", "invalid_request_error");
        }
    }

    private static ToolChoice? ParseToolChoice(JsonElement? choice)
    {
        if (choice is not { } c) return null;
        if (c.ValueKind == JsonValueKind.String)
        {
            var value = c.GetString();
            if (string.Equals(value, "none", StringComparison.OrdinalIgnoreCase)) return new ToolChoice { Mode = "none" };
            if (string.Equals(value, "required", StringComparison.OrdinalIgnoreCase)) return new ToolChoice { Mode = "required" };
            return new ToolChoice { Mode = "auto" };
        }
        if (c.ValueKind == JsonValueKind.Object &&
            c.TryGetProperty("type", out var type) &&
            string.Equals(type.GetString(), "function", StringComparison.OrdinalIgnoreCase) &&
            c.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object &&
            fn.TryGetProperty("name", out var name))
        {
            return new ToolChoice { Mode = "function", FunctionName = name.GetString() };
        }
        return null;
    }

    private static List<string> ParseStop(JsonElement? stop)
    {
        var list = new List<string>();
        if (stop is not { } s) return list;
        if (s.ValueKind == JsonValueKind.String)
        {
            var v = s.GetString();
            if (!string.IsNullOrEmpty(v)) list.Add(v);
        }
        else if (s.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in s.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var v = item.GetString();
                    if (!string.IsNullOrEmpty(v)) list.Add(v);
                }
            }
        }
        return list;
    }

    private static async Task<string> ReadBodyAsStringAsync(HttpRequest request, CancellationToken ct)
    {
        using var reader = new StreamReader(request.Body);
        return await reader.ReadToEndAsync(ct);
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
}
