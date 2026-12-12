// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.Logging;

namespace CopilotProxy.Services;

/// <summary>
/// Runs one isolated Copilot SDK session per request and normalizes streamed SDK events.
/// </summary>
public sealed class CopilotSdkBackend : ICopilotBackend, IAsyncDisposable
{
    private readonly CopilotClient _client;
    private readonly ProxyOptions _options;
    private readonly ILogger<CopilotSdkBackend> _logger;

    public CopilotSdkBackend(ProxyOptions options, ILogger<CopilotSdkBackend> logger)
    {
        _options = options;
        _logger = logger;
        _client = new CopilotClient(CopilotRuntimeConfiguration.BuildClientOptions(options, logger));
        DefaultModel = options.DefaultModel;
    }

    public string? DefaultModel { get; set; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting Copilot SDK client");
        await _client.StartAsync(cancellationToken);
    }

    public async Task StopAsync()
    {
        _logger.LogInformation("Stopping Copilot SDK client");
        await _client.StopAsync();
    }

    public async Task<CopilotAuthenticationStatus> GetAuthenticationStatusAsync(
        CancellationToken cancellationToken)
    {
        if (_options.Byok.IsConfigured)
        {
            return new CopilotAuthenticationStatus(true, null, null, "BYOK mode does not require Copilot authentication.");
        }

        if (_options.GitHubEnterpriseServer.IsConfigured)
        {
            try
            {
                var models = await _client.ListModelsAsync(cancellationToken);
                return models.Count > 0
                    ? new CopilotAuthenticationStatus(
                        true,
                        _options.GitHubEnterpriseServer.Host,
                        null,
                        "GitHub Enterprise Server provider is reachable.")
                    : new CopilotAuthenticationStatus(
                        false,
                        _options.GitHubEnterpriseServer.Host,
                        null,
                        "GitHub Enterprise Server provider returned no models.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "GitHub Enterprise Server provider health probe failed.");
                return new CopilotAuthenticationStatus(
                    false,
                    _options.GitHubEnterpriseServer.Host,
                    null,
                    "GitHub Enterprise Server provider is unavailable or rejected the configured token.");
            }
        }

        var status = await _client.GetAuthStatusAsync(cancellationToken);
        return new CopilotAuthenticationStatus(
            status.IsAuthenticated,
            status.Host,
            status.Login,
            status.StatusMessage);
    }

    public async Task<IReadOnlyList<Model>> ListModelsAsync(CancellationToken cancellationToken)
    {
        CopilotRuntimeConfiguration.EnforceAutoStartPolicy(_client, _options.Copilot.AutoStart);
        var models = await _client.ListModelsAsync(cancellationToken);
        return models is IReadOnlyList<Model> ro ? ro : models.ToList();
    }

    public async Task<CopilotChatResult> ChatAsync(
        CopilotChatRequest request,
        IProgress<string>? textStream,
        IProgress<CopilotToolCallDelta>? toolDeltaStream,
        IProgress<string>? reasoningStream,
        CancellationToken cancellationToken)
    {
        CopilotRuntimeConfiguration.EnforceAutoStartPolicy(_client, _options.Copilot.AutoStart);
        var model = request.Model ?? DefaultModel;
        if (string.IsNullOrWhiteSpace(model))
        {
            var models = await _client.ListModelsAsync(cancellationToken);
            model = models.FirstOrDefault()?.Id ?? models.FirstOrDefault()?.Name;
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new ApiException(404, "model_not_found", "No Copilot model available. Specify --model or set a default model.");
        }

        var systemContent = SystemMessageBuilder.Build(
            request.SystemMessages,
            request.Tools,
            request.ToolChoice,
            request.ResponseFormat,
            request.SamplingHints);

        var clientTools = CopilotRuntimeConfiguration.BuildClientToolDeclarations(request.Tools);
        var providerConfig = CopilotRuntimeConfiguration.BuildProviderConfig(_options.Byok);
#pragma warning disable MCPSDK001 // Named providers are the v2 BYOK routing API.
        var sessionConfig = new CreateSessionOptions
        {
            Model = model,
            WorkingDirectory = request.WorkingDirectory,
            Inference = new SessionInferenceOptions
            {
                Providers = providerConfig == null ? null : [providerConfig],
                DefaultProvider = providerConfig?.Name
            },
            Tools = new SessionToolOptions
            {
                Definitions = clientTools,
                AvailableTools = CopilotRuntimeConfiguration.BuildAvailableTools(request.Tools, request.ToolChoice)
            },
            Permissions = new SessionPermissionOptions
            {
                OnRequest = PermissionHandler.ApproveAll
            },
            Events = new SessionEventOptions
            {
                Streaming = textStream != null || toolDeltaStream != null || reasoningStream != null,
                IncludeSubAgentStreamingEvents = false
            },
            State = new SessionStateOptions
            {
                InfiniteSessions = new InfiniteSessionConfig { Enabled = false }
            }
        };
        if (providerConfig != null)
        {
            sessionConfig.GitHub = new SessionGitHubOptions
            {
                Capi = new Microsoft.Copilot.CapiSessionOptions { Enabled = false }
            };
        }
#pragma warning restore MCPSDK001

        if (!string.IsNullOrWhiteSpace(systemContent))
        {
            sessionConfig.SystemMessage = new SystemMessageConfig
            {
                Mode = SystemMessageMode.Append,
                Content = systemContent
            };
        }

        if (!string.IsNullOrWhiteSpace(request.ReasoningEffort))
        {
            sessionConfig.Inference.ReasoningEffort = request.ReasoningEffort;
        }

        var session = await _client.CreateSessionAsync(sessionConfig, cancellationToken);
        await using var sessionCleanup = new EphemeralSessionCleanup(_client, session, _logger);

        var prompt = PromptBuilder.BuildPrompt(request.Messages);
        var messageOptions = new MessageOptions
        {
            Prompt = prompt,
            Mode = request.Mode,
            Attachments = request.Attachments.Count == 0 ? null : request.Attachments,
            RequestHeaders = request.RequestHeaders.Count == 0 ? null : request.RequestHeaders
        };

        var textBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var deferTextStreaming = textStream != null &&
            (request.Tools.Count > 0 || !string.IsNullOrWhiteSpace(request.ReasoningEffort));
        string? reasoningId = null;
        var toolCalls = new ConcurrentQueue<CopilotToolCall>();
        var finalToolCallIds = new HashSet<string>(StringComparer.Ordinal);
        var reportedToolCallIds = new HashSet<string>(StringComparer.Ordinal);
        var toolArgumentBuffers = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        var emittedToolArgumentBuffers = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        var toolNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var streamedTextLength = 0;
        var streamedReasoningLength = 0;
        CopilotUsageInfo? usage = null;
        SessionErrorData? sessionError = null;
        string? sessionShutdownError = null;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void ReportToolCall(CopilotToolCall call)
        {
            var emittedArguments = emittedToolArgumentBuffers.TryGetValue(call.ToolCallId, out var emitted)
                ? emitted.ToString()
                : string.Empty;
            var remainingArguments = emittedArguments.Length == 0
                ? call.ArgumentsJson
                : call.ArgumentsJson.StartsWith(emittedArguments, StringComparison.Ordinal)
                    ? call.ArgumentsJson[emittedArguments.Length..]
                    : string.Empty;
            var needsStart = reportedToolCallIds.Add(call.ToolCallId);
            if (!needsStart && remainingArguments.Length == 0)
            {
                return;
            }

            toolDeltaStream?.Report(new CopilotToolCallDelta
            {
                ToolCallId = call.ToolCallId,
                Name = needsStart ? call.Name : null,
                ArgumentsDelta = remainingArguments
            });
            if (!emittedToolArgumentBuffers.TryGetValue(call.ToolCallId, out var target))
            {
                target = new StringBuilder();
                emittedToolArgumentBuffers[call.ToolCallId] = target;
            }
            target.Append(remainingArguments);
        }

        using var subscription = session.On<SessionEvent>(evt =>
        {
            switch (evt)
            {
                case AssistantMessageDeltaEvent delta when !string.IsNullOrEmpty(delta.Data.DeltaContent):
                    lock (textBuilder) { textBuilder.Append(delta.Data.DeltaContent); }
                    if (!deferTextStreaming)
                    {
                        textStream?.Report(delta.Data.DeltaContent!);
                        Interlocked.Add(ref streamedTextLength, delta.Data.DeltaContent!.Length);
                    }
                    break;
                case AssistantReasoningDeltaEvent rdelta when !string.IsNullOrEmpty(rdelta.Data.DeltaContent):
                    lock (reasoningBuilder) { reasoningBuilder.Append(rdelta.Data.DeltaContent); }
                    reasoningId ??= rdelta.Data.ReasoningId;
                    reasoningStream?.Report(rdelta.Data.DeltaContent!);
                    Interlocked.Add(ref streamedReasoningLength, rdelta.Data.DeltaContent!.Length);
                    break;
                case AssistantToolCallDeltaEvent toolDelta when !string.IsNullOrWhiteSpace(toolDelta.Data.ToolCallId):
                    var toolCallId = toolDelta.Data.ToolCallId;
                    if (!toolArgumentBuffers.TryGetValue(toolCallId, out var argumentBuffer))
                    {
                        argumentBuffer = new StringBuilder();
                        toolArgumentBuffers[toolCallId] = argumentBuffer;
                    }
                    argumentBuffer.Append(toolDelta.Data.InputDelta ?? string.Empty);
                    if (!string.IsNullOrWhiteSpace(toolDelta.Data.ToolName))
                    {
                        toolNames[toolCallId] = toolDelta.Data.ToolName;
                    }
                    if (!deferTextStreaming && toolNames.TryGetValue(toolCallId, out var toolName))
                    {
                        var emittedLength = emittedToolArgumentBuffers.TryGetValue(toolCallId, out var emitted)
                            ? emitted.Length
                            : 0;
                        var pendingArguments = argumentBuffer.ToString()[emittedLength..];
                        var needsStart = reportedToolCallIds.Add(toolCallId);
                        toolDeltaStream?.Report(new CopilotToolCallDelta
                        {
                            ToolCallId = toolCallId,
                            Name = needsStart ? toolName : null,
                            ArgumentsDelta = pendingArguments
                        });
                        if (!emittedToolArgumentBuffers.TryGetValue(toolCallId, out var target))
                        {
                            target = new StringBuilder();
                            emittedToolArgumentBuffers[toolCallId] = target;
                        }
                        target.Append(pendingArguments);
                    }
                    break;
                case AssistantMessageEvent message:
                    if (!string.IsNullOrEmpty(message.Data.Content))
                    {
                        lock (textBuilder)
                        {
                            if (textBuilder.Length == 0)
                            {
                                textBuilder.Append(message.Data.Content);
                            }
                        }
                    }
                    var messageToolCalls = CopilotToolMapper.Map(message.Data.ToolRequests);
                    foreach (var toolCall in messageToolCalls)
                    {
                        if (finalToolCallIds.Add(toolCall.ToolCallId))
                        {
                            toolCalls.Enqueue(toolCall);
                            if (!deferTextStreaming)
                            {
                                ReportToolCall(toolCall);
                            }
                        }
                    }
                    break;
                case ExternalToolRequestedEvent:
                    completion.TrySetResult();
                    break;
                case AssistantReasoningEvent reasoning:
                    reasoningId ??= reasoning.Data.ReasoningId;
                    if (!string.IsNullOrEmpty(reasoning.Data.Content))
                    {
                        lock (reasoningBuilder)
                        {
                            if (reasoningBuilder.Length == 0)
                            {
                                reasoningBuilder.Append(reasoning.Data.Content);
                            }
                        }
                    }
                    break;
                case AssistantUsageEvent usageEvt:
                    usage = new CopilotUsageInfo
                    {
                        Model = usageEvt.Data.Model,
                        InputTokens = (int?)usageEvt.Data.InputTokens ?? 0,
                        OutputTokens = (int?)usageEvt.Data.OutputTokens ?? 0,
                        CacheReadTokens = (int?)usageEvt.Data.CacheReadTokens ?? 0,
                        CacheWriteTokens = (int?)usageEvt.Data.CacheWriteTokens ?? 0,
                        ReasoningTokens = (int?)usageEvt.Data.ReasoningTokens ?? 0
                    };
                    break;
                case SessionErrorEvent err:
                    sessionError = err.Data;
                    completion.TrySetResult();
                    break;
                case SessionShutdownEvent shutdown:
                    sessionShutdownError = shutdown.Data.ErrorReason;
                    completion.TrySetResult();
                    break;
                case SessionIdleEvent:
                    completion.TrySetResult();
                    break;
            }
        });

        try
        {
            await session.SendAsync(messageOptions, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ApiException(502, "upstream_error", $"Copilot SDK send failed: {ex.Message}", "api_error");
        }

        using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        await completion.Task;

        if (sessionError != null)
        {
            var status = (int?)sessionError.StatusCode ?? 502;
            throw new ApiException(status, "upstream_error", sessionError.Message ?? "Copilot session error", "api_error");
        }
        if (!string.IsNullOrWhiteSpace(sessionShutdownError))
        {
            throw new ApiException(502, "upstream_error", sessionShutdownError, "api_error");
        }

        var content = textBuilder.ToString();
        if (request.Tools.Count > 0 && ToolCallParser.TryExtract(content, out var parsedToolCalls, out var remainingText))
        {
            content = remainingText;
            foreach (var parsedToolCall in parsedToolCalls)
            {
                if (finalToolCallIds.Add(parsedToolCall.ToolCallId))
                {
                    toolCalls.Enqueue(parsedToolCall);
                    if (!deferTextStreaming)
                    {
                        ReportToolCall(parsedToolCall);
                    }
                }
            }
        }

        foreach (var (toolCallId, arguments) in toolArgumentBuffers)
        {
            if (!finalToolCallIds.Contains(toolCallId) && toolNames.TryGetValue(toolCallId, out var toolName))
            {
                var streamedToolCall = new CopilotToolCall
                {
                    ToolCallId = toolCallId,
                    Name = toolName,
                    Type = "function",
                    ArgumentsJson = string.IsNullOrEmpty(arguments.ToString()) ? "{}" : arguments.ToString()
                };
                finalToolCallIds.Add(toolCallId);
                toolCalls.Enqueue(streamedToolCall);
                if (!deferTextStreaming)
                {
                    ReportToolCall(streamedToolCall);
                }
            }
        }

        var normalizedToolCalls = toolCalls.DistinctBy(t => t.ToolCallId).ToList();
        var reasoningContent = reasoningBuilder.ToString();
        if (reasoningStream != null && streamedReasoningLength == 0 && !string.IsNullOrEmpty(reasoningContent))
        {
            reasoningStream.Report(reasoningContent);
        }
        if (textStream != null && (deferTextStreaming || streamedTextLength == 0) && !string.IsNullOrEmpty(content))
        {
            textStream.Report(content);
        }
        if (deferTextStreaming)
        {
            foreach (var toolCall in normalizedToolCalls)
            {
                ReportToolCall(toolCall);
            }
        }

        return new CopilotChatResult
        {
            Model = model,
            Content = content,
            ReasoningContent = string.IsNullOrEmpty(reasoningContent) ? null : reasoningContent,
            ReasoningId = reasoningId,
            ToolCalls = normalizedToolCalls,
            Usage = usage,
            StopReason = normalizedToolCalls.Count > 0 ? "tool_calls" : "stop"
        };
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); } catch { /* ignore */ }
        _client.Dispose();
    }
}
