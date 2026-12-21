// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace CopilotProxy.Services;

/// <summary>
/// Defines the protocol-neutral backend used by every HTTP endpoint adapter.
/// </summary>
public interface ICopilotBackend
{
    string? DefaultModel { get; set; }
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync();
    Task<CopilotAuthenticationStatus> GetAuthenticationStatusAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<Model>> ListModelsAsync(CancellationToken cancellationToken);
    Task<CopilotChatResult> ChatAsync(
        CopilotChatRequest request,
        IProgress<string>? textStream,
        IProgress<CopilotToolCallDelta>? toolDeltaStream,
        IProgress<string>? reasoningStream,
        CancellationToken cancellationToken);
}

/// <summary>
/// Protocol-neutral request passed to the Copilot backend.
/// </summary>
public sealed class CopilotChatRequest
{
    public string? Model { get; set; }
    public AutoRoutingProvider? UpstreamProvider { get; set; }
    public List<ChatMessage> Messages { get; set; } = new();
    public List<string> SystemMessages { get; set; } = new();
    public List<Attachment> Attachments { get; set; } = new();
    public List<ToolDefinition> Tools { get; set; } = new();
    public ToolChoice? ToolChoice { get; set; }
    public ResponseFormatHint? ResponseFormat { get; set; }
    public SamplingHints SamplingHints { get; set; } = new();
    public string? Mode { get; set; }
    public string? WorkingDirectory { get; set; }
    public TimeSpan? Timeout { get; set; }
    public string? ReasoningEffort { get; set; }
    public bool? AllowParallelToolCalls { get; set; }
    public JsonElement? AnthropicSafeguards { get; set; }
    public Dictionary<string, string> RequestHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ChatMessage
{
    public string Role { get; set; } = "user";
    public string Content { get; set; } = string.Empty;
    public string? ToolCallId { get; set; }
    public bool IsError { get; set; }
    public List<CopilotToolCall> ToolCalls { get; set; } = new();
    /// <summary>Attachments that belong to this message; also aggregated in <see cref="CopilotChatRequest.Attachments"/>.</summary>
    public List<Attachment> Attachments { get; set; } = new();
}

/// <summary>
/// Protocol-neutral response produced by the Copilot backend and mapped by endpoint adapters.
/// </summary>
public sealed record CopilotAuthenticationStatus(
    bool IsAuthenticated,
    string? Host,
    string? Login,
    string? StatusMessage);

public sealed class CopilotChatResult
{
    public string Model { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string? ReasoningContent { get; set; }
    public string? ReasoningId { get; set; }
    public List<CopilotToolCall> ToolCalls { get; set; } = new();
    public CopilotUsageInfo? Usage { get; set; }
    public IReadOnlyList<CopilotSafeguardResult>? SafeguardResults { get; set; }
    /// <summary>One of "stop", "tool_calls", "length", or "content_filter".</summary>
    public string StopReason { get; set; } = "stop";
    public string? StopSequence { get; set; }
}

public sealed record CopilotSafeguardResult(
    string ToolCallId,
    bool Flagged,
    string? Explanation = null);

public sealed class CopilotToolCall
{
    public string ToolCallId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ArgumentsJson { get; set; } = "{}";
    public string Type { get; set; } = "function";
}

public sealed class CopilotToolCallDelta
{
    public string ToolCallId { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string ArgumentsDelta { get; set; } = string.Empty;
}

public sealed class CopilotUsageInfo
{
    public string? Model { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public int CacheReadTokens { get; set; }
    public int CacheWriteTokens { get; set; }
    public int ReasoningTokens { get; set; }

    public int TotalTokens => InputTokens + OutputTokens;
}

public sealed class ToolDefinition
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public JsonElement? Parameters { get; set; }
}

public sealed class ToolChoice
{
    public string Mode { get; set; } = "auto";
    public string? FunctionName { get; set; }
}

public sealed class ResponseFormatHint
{
    public string Type { get; set; } = "text";
    public JsonElement? Schema { get; set; }
    public string? SchemaName { get; set; }
}

public sealed class SamplingHints
{
    public double? Temperature { get; set; }
    public double? TopP { get; set; }
    public int? MaxTokens { get; set; }
    public List<string> Stop { get; set; } = new();
    public int? Seed { get; set; }
}
