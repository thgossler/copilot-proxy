// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using CopilotProxy.Services.BackgroundService;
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
    private readonly OwnedCopilotRuntimeProcesses _ownedRuntimeProcesses = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private WindowsServiceProcessJob? _processJob;
    private bool _started;
    // Some models enforce a minimum output limit and reject lower overrides; those fall back to prompt guidance.
    private readonly ConcurrentDictionary<string, bool> _outputLimitRejectedModels = new(StringComparer.OrdinalIgnoreCase);

    public CopilotSdkBackend(ProxyOptions options, ILogger<CopilotSdkBackend> logger)
    {
        _options = options;
        _logger = logger;
        if (OperatingSystem.IsWindows() && options.Service.Managed)
        {
            _processJob = new WindowsServiceProcessJob();
        }
        _client = new CopilotClient(CopilotRuntimeConfiguration.BuildClientOptions(options, logger));
        DefaultModel = options.DefaultModel;
    }

    public string? DefaultModel { get; set; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            if (_started)
            {
                return;
            }

            _logger.LogInformation("Starting Copilot SDK client");
            _ownedRuntimeProcesses.CaptureBaseline();
            try
            {
                await _client.StartAsync(cancellationToken);
                _started = true;
            }
            finally
            {
                _ownedRuntimeProcesses.CaptureStartedProcesses();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            if (!_started)
            {
                return;
            }

            _logger.LogInformation("Stopping Copilot SDK client");
            try
            {
                await _client.StopAsync();
            }
            finally
            {
                _started = false;
                _ownedRuntimeProcesses.StopOwnedProcesses();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<CopilotAuthenticationStatus> GetAuthenticationStatusAsync(
        CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken);
        if (_options.Custom.IsConfigured)
        {
            return new CopilotAuthenticationStatus(true, null, null, "Custom provider mode does not require Copilot authentication.");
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
        await StartAsync(cancellationToken);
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
        try
        {
            return await ChatCoreAsync(request, textStream, toolDeltaStream, reasoningStream, applyOutputLimit: true, cancellationToken);
        }
        catch (OutputLimitRejectedException)
        {
            return await ChatCoreAsync(request, textStream, toolDeltaStream, reasoningStream, applyOutputLimit: false, cancellationToken);
        }
    }

    private async Task<CopilotChatResult> ChatCoreAsync(
        CopilotChatRequest request,
        IProgress<string>? textStream,
        IProgress<CopilotToolCallDelta>? toolDeltaStream,
        IProgress<string>? reasoningStream,
        bool applyOutputLimit,
        CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken);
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

        var outputLimit = applyOutputLimit && !_outputLimitRejectedModels.ContainsKey(model)
            ? request.SamplingHints.MaxTokens is > 0 ? request.SamplingHints.MaxTokens : null
            : null;
        var promptSampling = outputLimit == null
            ? request.SamplingHints
            : new SamplingHints
            {
                Temperature = request.SamplingHints.Temperature,
                TopP = request.SamplingHints.TopP,
                Stop = request.SamplingHints.Stop,
                Seed = request.SamplingHints.Seed
            };

        var systemContent = SystemMessageBuilder.Build(
            request.SystemMessages,
            request.Tools,
            request.ToolChoice,
            request.ResponseFormat,
            promptSampling);

        var safeguardsRequested = request.AnthropicSafeguards is { ValueKind: JsonValueKind.Array } safeguards &&
            safeguards.EnumerateArray().Any(item =>
                item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("type", out var type) &&
                string.Equals(type.GetString(), "dangerous_tool_use", StringComparison.Ordinal));
        var clientTools = CopilotRuntimeConfiguration.BuildClientToolDeclarations(
            request.Tools,
            skipPermission: !safeguardsRequested);
        var safeguardVerdicts = new ConcurrentDictionary<string, CopilotSafeguardResult>(StringComparer.Ordinal);
        var providerConfig = CopilotRuntimeConfiguration.BuildProviderConfig(_options.Custom);
#pragma warning disable MCPSDK001 // Named provider routing API.
        var sessionConfig = new CreateSessionOptions
        {
            Model = model,
            WorkingDirectory = request.WorkingDirectory,
            Inference = new SessionInferenceOptions
            {
                Providers = providerConfig == null ? null : [providerConfig],
                DefaultProvider = providerConfig?.Name,
                AllowMultipleToolCalls = request.AllowParallelToolCalls,
                Capabilities = outputLimit == null
                    ? null
                    : new ModelCapabilitiesOverride
                    {
                        Limits = new ModelCapabilitiesOverrideLimits { MaxOutputTokens = outputLimit }
                    }
            },
            Tools = new SessionToolOptions
            {
                Definitions = clientTools,
                AvailableTools = CopilotRuntimeConfiguration.BuildAvailableTools(request.Tools, request.ToolChoice),
                // Deferring client tools behind the runtime's tool search would hide them from the model.
                Search = new ToolSearchConfig { Enabled = false }
            },
            Permissions = new SessionPermissionOptions
            {
                Mode = safeguardsRequested ? PermissionMode.Assisted : null,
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

        // The client owns the system prompt; Copilot's agent prompt would describe tools and an environment the client does not have.
        sessionConfig.SystemMessage = new SystemMessageConfig
        {
            Mode = SystemMessageMode.Replace,
            Content = systemContent
        };

        if (!string.IsNullOrWhiteSpace(request.ReasoningEffort))
        {
            sessionConfig.Inference.ReasoningEffort = request.ReasoningEffort;
        }

        var session = await _client.CreateSessionAsync(sessionConfig, cancellationToken);
        await using var sessionCleanup = new EphemeralSessionCleanup(_client, session, _logger);

        if (safeguardsRequested)
        {
#pragma warning disable MCPSDK001 // Assisted approval is the SDK bridge for Anthropic auto-mode verdicts.
            await session.Rpc.Permissions.ConfigureAsync(
                approveAllToolPermissionRequests: null,
                approveAllReadPermissionRequests: null,
                rules: null,
                paths: null,
                urls: null,
                additionalContentExclusionPolicies: null,
                assistedApprovalInstructions: "Review each custom tool call as an auto-mode dangerous-tool-use safeguard. Approve only actions consistent with the user's request and supplied trusted boundaries. Require approval for destructive, credential-exposing, exfiltration, production, or unauthorized external side effects.",
                assistedApprovalContext: new PermissionsConfigureAssistedApprovalContext
                {
                    Source = "claude-code-auto-mode",
                    Value = JsonSerializer.SerializeToElement(new
                    {
                        format = "anthropic-dangerous-tool-use",
                        safeguardsJson = request.AnthropicSafeguards!.Value.GetRawText()
                    })
                },
                authenticatedAuthority: null,
                hostPolicyPermissionHandler: null,
                hostPolicyPreCheck: null,
                cancellationToken);
#pragma warning restore MCPSDK001
        }

        var requestHeaders = request.RequestHeaders.Count == 0 ? null : request.RequestHeaders;
        var plan = await ImportConversationAsync(session, request.Messages, cancellationToken);

        var textBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var textGuard = new StreamingTextGuard(request.Tools.Count > 0, request.SamplingHints.Stop);
        string? reasoningId = null;
        string? finishReason = null;
        var toolCalls = new ConcurrentQueue<CopilotToolCall>();
        var finalToolCallIds = new HashSet<string>(StringComparer.Ordinal);
        var reportedToolCallIds = new HashSet<string>(StringComparer.Ordinal);
        var toolArgumentBuffers = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        var emittedToolArgumentBuffers = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        var toolNames = new Dictionary<string, string>(StringComparer.Ordinal);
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
                    string releasable;
                    lock (textBuilder)
                    {
                        textBuilder.Append(delta.Data.DeltaContent);
                        releasable = textGuard.Append(delta.Data.DeltaContent!);
                    }
                    if (releasable.Length > 0)
                    {
                        textStream?.Report(releasable);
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
                    if (toolNames.TryGetValue(toolCallId, out var toolName))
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
                case AssistantMessageEvent message when plan?.ImportedMessageIds.Contains(message.Data.MessageId ?? string.Empty) != true:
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
                            ReportToolCall(toolCall);
                        }
                    }
                    break;
                case PermissionRequestedEvent permissionRequested when safeguardsRequested:
                    RecordSafeguardVerdict(permissionRequested.Data, safeguardVerdicts);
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
                    finishReason = usageEvt.Data.FinishReason;
                    _logger.LogDebug(
                        "Model call usage: model={Model} finish={FinishReason} maxOutput={MaxOutputTokens} maxPrompt={MaxPromptTokens} initiator={Initiator}",
                        usageEvt.Data.Model,
                        usageEvt.Data.FinishReason,
                        usageEvt.Data.MaxOutputTokens,
                        usageEvt.Data.MaxPromptTokens,
                        usageEvt.Data.Initiator);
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

        // One API request maps to exactly one model call; the runtime would otherwise auto-continue truncated output.
        const int maxModelTurns = 1;
        try
        {
            if (plan == null)
            {
                await session.SendAsync(new MessageOptions
                {
                    Prompt = PromptBuilder.BuildPrompt(request.Messages),
                    Mode = request.Mode,
                    Attachments = request.Attachments.Count == 0 ? null : request.Attachments,
                    RequestHeaders = requestHeaders,
                    MaxToolTurns = maxModelTurns
                }, cancellationToken);
            }
            else if (plan.FinalUserMessage is { } finalUser)
            {
                await session.SendAsync(new MessageOptions
                {
                    Prompt = finalUser.Content,
                    Mode = request.Mode,
                    Attachments = finalUser.Attachments.Count == 0 ? null : finalUser.Attachments,
                    RequestHeaders = requestHeaders,
                    MaxToolTurns = maxModelTurns
                }, cancellationToken);
            }
            else
            {
                // The conversation ends with tool results: continue the turn over the imported history.
#pragma warning disable MCPSDK001 // An empty batch is the SDK path for continuing over imported history.
                await session.Rpc.SendMessagesAsync(new SendMessagesRequest
                {
                    Messages = [],
                    RequestHeaders = requestHeaders,
                    MaxToolTurns = maxModelTurns
                }, cancellationToken);
#pragma warning restore MCPSDK001
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ApiException(502, "upstream_error", $"Copilot SDK send failed: {ex.Message}", "api_error");
        }

        using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        await completion.Task;

        if (sessionError?.Message?.Contains("maxToolTurns", StringComparison.OrdinalIgnoreCase) == true)
        {
            // The single permitted model call completed (typically truncated); its output is the response.
            sessionError = null;
        }

        if (sessionError != null)
        {
            if (outputLimit != null &&
                sessionError.Message?.Contains("advertised maximum", StringComparison.OrdinalIgnoreCase) == true &&
                textBuilder.Length == 0 && reasoningBuilder.Length == 0 && toolCalls.IsEmpty)
            {
                _outputLimitRejectedModels[model] = true;
                throw new OutputLimitRejectedException();
            }
            var status = (int?)sessionError.StatusCode ?? 502;
            throw new ApiException(status, "upstream_error", sessionError.Message ?? "Copilot session error", "api_error");
        }
        if (!string.IsNullOrWhiteSpace(sessionShutdownError))
        {
            throw new ApiException(502, "upstream_error", sessionShutdownError, "api_error");
        }

        var content = textBuilder.ToString();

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
                ReportToolCall(streamedToolCall);
            }
        }

        content = StreamingTextGuard.TruncateAtStopSequence(content, request.SamplingHints.Stop, out var stopSequence);

        var normalizedToolCalls = toolCalls.DistinctBy(t => t.ToolCallId).ToList();
        var reasoningContent = reasoningBuilder.ToString();
        if (reasoningStream != null && streamedReasoningLength == 0 && !string.IsNullOrEmpty(reasoningContent))
        {
            reasoningStream.Report(reasoningContent);
        }
        if (textStream != null)
        {
            string remainder;
            lock (textBuilder) { remainder = textGuard.Complete(content); }
            if (remainder.Length > 0)
            {
                textStream.Report(remainder);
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
            SafeguardResults = safeguardsRequested
                ? normalizedToolCalls.Select(call =>
                    safeguardVerdicts.TryGetValue(call.ToolCallId, out var verdict)
                        ? verdict
                        : new CopilotSafeguardResult(
                            call.ToolCallId,
                            true,
                            "Copilot assisted approval did not return a trusted verdict.")).ToArray()
                : null,
            StopReason = MapStopReason(finishReason, normalizedToolCalls.Count > 0),
            StopSequence = stopSequence
        };
    }

#pragma warning disable MCPSDK001 // Assisted approval is the SDK bridge for Anthropic auto-mode verdicts.
    private static void RecordSafeguardVerdict(
        PermissionRequestedData data,
        ConcurrentDictionary<string, CopilotSafeguardResult> verdicts)
    {
        var toolCallId = data.PromptRequest switch
        {
            PermissionPromptRequestCustomTool customTool => customTool.ToolCallId,
            _ => null
        };
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            return;
        }

        var completed = data.AssistedApprovalAssessment as AssistedApprovalAssessmentCompleted;
        var flagged = completed == null ||
            completed.Recommendation != AssistedApprovalCompletedRecommendation.Approve;
        verdicts[toolCallId] = new CopilotSafeguardResult(
            toolCallId,
            flagged,
            flagged
                ? completed?.Rationale ?? "Copilot assisted approval required human review or returned no usable verdict."
                : null);
    }
#pragma warning restore MCPSDK001

    /// <summary>
    /// Imports prior turns as native session history. Returns null when the request must fall back to a flattened transcript.
    /// </summary>
    private async Task<ConversationPlan?> ImportConversationAsync(
        CopilotSession session,
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellationToken)
    {
        if (!_options.Copilot.NativeHistory)
        {
            return null;
        }

        var plan = ConversationHistoryBuilder.TryBuild(messages);
        if (plan == null || plan.History.Count == 0)
        {
            return plan;
        }

        try
        {
#pragma warning disable MCPSDK001 // History import is the only SDK path for native multi-turn replay.
            await session.Rpc.History.ImportConversationAsync(plan.History, cancellationToken);
#pragma warning restore MCPSDK001
            return plan;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Native conversation import failed; falling back to a flattened transcript.");
            return null;
        }
    }

    internal static string MapStopReason(string? finishReason, bool hasToolCalls)
    {
        if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase)) return "length";
        if (hasToolCalls) return "tool_calls";
        if (string.Equals(finishReason, "content_filter", StringComparison.OrdinalIgnoreCase)) return "content_filter";
        return "stop";
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); } catch { /* ignore */ }
        _client.Dispose();
        _ownedRuntimeProcesses.Dispose();
        GC.KeepAlive(_processJob);
    }

    private sealed class OutputLimitRejectedException : Exception;
}
