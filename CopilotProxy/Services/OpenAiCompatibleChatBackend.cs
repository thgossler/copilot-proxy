// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Copilot;

namespace CopilotProxy.Services;

public interface IOpenAiCompatibleChatBackend
{
    Task<IReadOnlyList<OpenAiCompatibleProviderModel>> ListModelsAsync(CancellationToken cancellationToken);

    Task<CopilotChatResult> ChatAsync(
        CopilotChatRequest request,
        IProgress<string>? textStream,
        IProgress<CopilotToolCallDelta>? toolDeltaStream,
        IProgress<string>? reasoningStream,
        CancellationToken cancellationToken);
}

public sealed record OpenAiCompatibleProviderModel(
    string Id,
    string Name,
    bool Vision,
    bool Reasoning,
    long? ContextWindowTokens);

public sealed class OpenAiCompatibleChatBackend : IOpenAiCompatibleChatBackend
{
    private readonly HttpClient _httpClient;
    private readonly AutoRoutingCustomProviderOptions _options;
    private readonly ILogger<OpenAiCompatibleChatBackend> _logger;

    public OpenAiCompatibleChatBackend(
        HttpClient httpClient,
        ProxyOptions options,
        ILogger<OpenAiCompatibleChatBackend> logger)
    {
        _httpClient = httpClient;
        _options = ResolveOptions(options);
        _logger = logger;
    }

    public async Task<IReadOnlyList<OpenAiCompatibleProviderModel>> ListModelsAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return [];
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, BuildModelsEndpoint(_options.BaseUrl));
        AddHeaders(request);
        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var models = new List<OpenAiCompatibleProviderModel>();
            foreach (var item in data.EnumerateArray())
            {
                var id = GetString(item, "id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }
                models.Add(new OpenAiCompatibleProviderModel(
                    id,
                    id,
                    item.TryGetProperty("vision", out var vision) && vision.ValueKind == JsonValueKind.True,
                    item.TryGetProperty("reasoning", out var reasoning) && reasoning.ValueKind == JsonValueKind.Object,
                    item.TryGetProperty("context_length", out var context) && context.TryGetInt64(out var contextValue)
                        ? contextValue
                        : item.TryGetProperty("max_model_len", out var maximum) && maximum.TryGetInt64(out var maximumValue)
                            ? maximumValue
                            : null));
            }
            return models;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Custom OpenAI-compatible provider model discovery failed for {BaseUrl}.", _options.BaseUrl);
            return [];
        }
    }

    public async Task<CopilotChatResult> ChatAsync(
        CopilotChatRequest request,
        IProgress<string>? textStream,
        IProgress<CopilotToolCallDelta>? toolDeltaStream,
        IProgress<string>? reasoningStream,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            throw new ApiException(503, "provider_unavailable", "The custom OpenAI-compatible provider is not configured.");
        }

        var body = BuildRequest(request);
        var streaming = textStream != null || toolDeltaStream != null || reasoningStream != null;
        body["stream"] = streaming;
        using var upstreamRequest = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint(_options.BaseUrl))
        {
            Content = new StringContent(body.ToJsonString(JsonSerializerOptions.Default), Encoding.UTF8, "application/json")
        };
        AddHeaders(upstreamRequest);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(
                upstreamRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
        catch (HttpRequestException exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                exception,
                "Custom OpenAI-compatible provider is unavailable at {BaseUrl}.",
                _options.BaseUrl);
            throw new ApiException(
                503,
                "provider_unavailable",
                $"The custom OpenAI-compatible provider at '{_options.BaseUrl}' is unavailable.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(cancellationToken);
                var summary = error.Length > 1024 ? error[..1024] : error;
                throw new ApiException(
                    response.StatusCode == System.Net.HttpStatusCode.Unauthorized ? 502 : (int)response.StatusCode,
                    "upstream_error",
                    $"The custom OpenAI-compatible provider returned HTTP {(int)response.StatusCode}. {SanitizeError(summary)}");
            }

            return streaming
                ? await ReadStreamAsync(response, request, textStream, toolDeltaStream, reasoningStream, cancellationToken)
                : await ReadBufferedAsync(response, request.Model, cancellationToken);
        }
    }

    private JsonObject BuildRequest(CopilotChatRequest request)
    {
        var messages = new JsonArray();
        foreach (var systemMessage in request.SystemMessages)
        {
            messages.Add(new JsonObject
            {
                ["role"] = "system",
                ["content"] = systemMessage
            });
        }

        foreach (var message in request.Messages)
        {
            var mapped = new JsonObject { ["role"] = message.Role };
            if (message.Attachments.Count == 0)
            {
                mapped["content"] = message.Content;
            }
            else
            {
                var parts = new JsonArray
                {
                    new JsonObject { ["type"] = "text", ["text"] = message.Content }
                };
                foreach (var attachment in message.Attachments.OfType<AttachmentBlob>())
                {
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject
                        {
                            ["url"] = $"data:{attachment.MimeType};base64,{attachment.Data}"
                        }
                    });
                }
                mapped["content"] = parts;
            }

            if (!string.IsNullOrWhiteSpace(message.ToolCallId))
            {
                mapped["tool_call_id"] = message.ToolCallId;
            }
            if (message.ToolCalls.Count > 0)
            {
                mapped["tool_calls"] = new JsonArray(message.ToolCalls.Select(call => (JsonNode)new JsonObject
                {
                    ["id"] = call.ToolCallId,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = call.Name,
                        ["arguments"] = call.ArgumentsJson
                    }
                }).ToArray());
            }
            messages.Add(mapped);
        }

        var body = new JsonObject
        {
            ["model"] = request.Model ?? string.Empty,
            ["messages"] = messages
        };
        AddOptional(body, "temperature", request.SamplingHints.Temperature);
        AddOptional(body, "top_p", request.SamplingHints.TopP);
        AddOptional(body, "max_completion_tokens", request.SamplingHints.MaxTokens);
        AddOptional(body, "seed", request.SamplingHints.Seed);
        if (request.SamplingHints.Stop.Count > 0)
        {
            body["stop"] = new JsonArray(request.SamplingHints.Stop.Select(value => (JsonNode)value).ToArray());
        }
        if (!string.IsNullOrWhiteSpace(request.ReasoningEffort))
        {
            body["reasoning_effort"] = request.ReasoningEffort;
        }
        if (request.Tools.Count > 0)
        {
            body["tools"] = new JsonArray(request.Tools.Select(tool => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = tool.Parameters.HasValue
                        ? JsonNode.Parse(tool.Parameters.Value.GetRawText())
                        : new JsonObject { ["type"] = "object" }
                }
            }).ToArray());
            body["tool_choice"] = request.ToolChoice?.Mode switch
            {
                "none" => "none",
                "required" => "required",
                "function" => new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = request.ToolChoice.FunctionName }
                },
                _ => "auto"
            };
            if (request.AllowParallelToolCalls.HasValue)
            {
                body["parallel_tool_calls"] = request.AllowParallelToolCalls.Value;
            }
        }
        if (request.ResponseFormat != null)
        {
            body["response_format"] = request.ResponseFormat.Type switch
            {
                "json_schema" => new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject
                    {
                        ["name"] = request.ResponseFormat.SchemaName ?? "response",
                        ["schema"] = request.ResponseFormat.Schema.HasValue
                            ? JsonNode.Parse(request.ResponseFormat.Schema.Value.GetRawText())
                            : new JsonObject { ["type"] = "object" }
                    }
                },
                _ => new JsonObject { ["type"] = request.ResponseFormat.Type }
            };
        }
        return body;
    }

    private async Task<CopilotChatResult> ReadBufferedAsync(
        HttpResponseMessage response,
        string? requestedModel,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
        {
            throw new ApiException(502, "upstream_error", "The custom OpenAI-compatible provider returned no choices.");
        }

        var choice = choices[0];
        var message = choice.GetProperty("message");
        var result = new CopilotChatResult
        {
            Model = GetString(root, "model") ?? requestedModel ?? "unknown",
            Content = GetString(message, "content") ?? string.Empty,
            ReasoningContent = GetString(message, "reasoning_content"),
            StopReason = NormalizeStopReason(GetString(choice, "finish_reason")),
            Usage = ParseUsage(root)
        };
        if (message.TryGetProperty("tool_calls", out var toolCalls))
        {
            result.ToolCalls = ParseToolCalls(toolCalls);
        }
        return result;
    }

    private async Task<CopilotChatResult> ReadStreamAsync(
        HttpResponseMessage response,
        CopilotChatRequest request,
        IProgress<string>? textStream,
        IProgress<CopilotToolCallDelta>? toolDeltaStream,
        IProgress<string>? reasoningStream,
        CancellationToken cancellationToken)
    {
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var toolCalls = new SortedDictionary<int, MutableToolCall>();
        var finishReason = "stop";
        var model = request.Model ?? "unknown";
        CopilotUsageInfo? usage = null;

        await using var upstream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(upstream);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var data = line[5..].Trim();
            if (data == "[DONE]")
            {
                break;
            }

            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            model = GetString(root, "model") ?? model;
            if (root.TryGetProperty("usage", out var usageElement) && usageElement.ValueKind == JsonValueKind.Object)
            {
                usage = ParseUsage(usageElement, nested: false);
            }
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            {
                continue;
            }

            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String)
            {
                finishReason = NormalizeStopReason(finish.GetString());
            }
            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var text = GetString(delta, "content");
            if (!string.IsNullOrEmpty(text))
            {
                content.Append(text);
                textStream?.Report(text);
            }
            var thought = GetString(delta, "reasoning_content");
            if (!string.IsNullOrEmpty(thought))
            {
                reasoning.Append(thought);
                reasoningStream?.Report(thought);
            }
            if (delta.TryGetProperty("tool_calls", out var deltas))
            {
                foreach (var item in deltas.EnumerateArray())
                {
                    var index = item.TryGetProperty("index", out var indexElement) ? indexElement.GetInt32() : 0;
                    if (!toolCalls.TryGetValue(index, out var tool))
                    {
                        tool = new MutableToolCall();
                        toolCalls[index] = tool;
                    }
                    var id = GetString(item, "id");
                    if (!string.IsNullOrEmpty(id)) tool.Id = id;
                    if (item.TryGetProperty("function", out var function))
                    {
                        var name = GetString(function, "name");
                        var argumentDelta = GetString(function, "arguments") ?? string.Empty;
                        if (!string.IsNullOrEmpty(name)) tool.Name = name;
                        tool.Arguments.Append(argumentDelta);
                        toolDeltaStream?.Report(new CopilotToolCallDelta
                        {
                            ToolCallId = tool.Id,
                            Name = string.IsNullOrEmpty(name) ? null : name,
                            ArgumentsDelta = argumentDelta
                        });
                    }
                }
            }
        }

        var resultCalls = toolCalls.Values.Select(tool => new CopilotToolCall
        {
            ToolCallId = tool.Id,
            Name = tool.Name,
            ArgumentsJson = tool.Arguments.ToString(),
            Type = "function"
        }).ToList();
        return new CopilotChatResult
        {
            Model = model,
            Content = content.ToString(),
            ReasoningContent = reasoning.Length == 0 ? null : reasoning.ToString(),
            StopReason = resultCalls.Count > 0 && finishReason == "stop" ? "tool_calls" : finishReason,
            ToolCalls = resultCalls,
            Usage = usage
        };
    }

    private void AddHeaders(HttpRequestMessage request)
    {
        var bearer = ResolveCredential(_options.BearerToken, _options.BearerTokenEnvironment);
        var apiKey = ResolveCredential(_options.ApiKey, _options.ApiKeyEnvironment);
        if (!string.IsNullOrWhiteSpace(bearer))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        else if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.TryAddWithoutValidation("api-key", apiKey);
        }
        foreach (var (name, value) in _options.Headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private static string BuildEndpoint(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && string.IsNullOrEmpty(uri.AbsolutePath.Trim('/'))
            ? $"{trimmed}/v1/chat/completions"
            : $"{trimmed}/chat/completions";
    }

    private static string BuildModelsEndpoint(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^"/chat/completions".Length];
        }
        if (trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && string.IsNullOrEmpty(uri.AbsolutePath.Trim('/'))
            ? $"{trimmed}/v1/models"
            : $"{trimmed}/models";
    }

    private static AutoRoutingCustomProviderOptions ResolveOptions(ProxyOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.AutoRouting.Providers.Custom.BaseUrl))
        {
            return options.AutoRouting.Providers.Custom;
        }
        if (!string.IsNullOrWhiteSpace(options.Custom.BaseUrl))
        {
            return new AutoRoutingCustomProviderOptions
            {
                BaseUrl = options.Custom.BaseUrl,
                ApiKey = options.Custom.ApiKey,
                BearerToken = options.Custom.BearerToken,
                Headers = options.Custom.Headers
            };
        }
        return options.AutoRouting.Providers.Custom;
    }

    private static string? ResolveCredential(string? direct, string? environmentName)
    {
        if (!string.IsNullOrWhiteSpace(direct)) return direct;
        return string.IsNullOrWhiteSpace(environmentName)
            ? null
            : System.Environment.GetEnvironmentVariable(environmentName);
    }

    private static string? GetString(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static List<CopilotToolCall> ParseToolCalls(JsonElement toolCalls)
    {
        var result = new List<CopilotToolCall>();
        foreach (var call in toolCalls.EnumerateArray())
        {
            var function = call.TryGetProperty("function", out var value) ? value : default;
            result.Add(new CopilotToolCall
            {
                ToolCallId = GetString(call, "id") ?? Guid.NewGuid().ToString("N"),
                Name = function.ValueKind == JsonValueKind.Object ? GetString(function, "name") ?? string.Empty : string.Empty,
                ArgumentsJson = function.ValueKind == JsonValueKind.Object ? GetString(function, "arguments") ?? "{}" : "{}",
                Type = "function"
            });
        }
        return result;
    }

    private static CopilotUsageInfo? ParseUsage(JsonElement root, bool nested = true)
    {
        if (nested && (!root.TryGetProperty("usage", out var usageElement) || usageElement.ValueKind != JsonValueKind.Object))
        {
            return null;
        }
        var usage = nested ? root.GetProperty("usage") : root;
        return new CopilotUsageInfo
        {
            InputTokens = GetInt(usage, "prompt_tokens"),
            OutputTokens = GetInt(usage, "completion_tokens"),
            CacheReadTokens = usage.TryGetProperty("prompt_tokens_details", out var promptDetails)
                ? GetInt(promptDetails, "cached_tokens")
                : 0,
            ReasoningTokens = usage.TryGetProperty("completion_tokens_details", out var completionDetails)
                ? GetInt(completionDetails, "reasoning_tokens")
                : 0
        };
    }

    private static int GetInt(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.TryGetInt32(out var result) ? result : 0;
    }

    private static string NormalizeStopReason(string? reason) => reason switch
    {
        "length" => "length",
        "tool_calls" or "function_call" => "tool_calls",
        "content_filter" => "content_filter",
        _ => "stop"
    };

    private static void AddOptional<T>(JsonObject body, string name, T? value)
        where T : struct
    {
        if (value.HasValue)
        {
            body[name] = JsonValue.Create(value.Value);
        }
    }

    private static string SanitizeError(string message)
    {
        return message.Replace(Environment.NewLine, " ", StringComparison.Ordinal).Trim();
    }

    private sealed class MutableToolCall
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public StringBuilder Arguments { get; } = new();
    }
}
