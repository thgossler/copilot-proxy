// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization;

namespace CopilotProxy.Models;

public sealed class AnthropicMessagesRequest
{
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("messages")] public List<AnthropicMessage> Messages { get; set; } = new();
    [JsonPropertyName("system")] public JsonElement? System { get; set; }
    [JsonPropertyName("max_tokens")] public int? MaxTokens { get; set; }
    [JsonPropertyName("temperature")] public double? Temperature { get; set; }
    [JsonPropertyName("top_p")] public double? TopP { get; set; }
    [JsonPropertyName("top_k")] public int? TopK { get; set; }
    [JsonPropertyName("stop_sequences")] public List<string>? StopSequences { get; set; }
    [JsonPropertyName("stream")] public bool Stream { get; set; }
    [JsonPropertyName("tools")] public List<AnthropicTool>? Tools { get; set; }
    [JsonPropertyName("tool_choice")] public AnthropicToolChoice? ToolChoice { get; set; }
    [JsonPropertyName("metadata")] public JsonElement? Metadata { get; set; }
    [JsonPropertyName("thinking")] public AnthropicThinkingConfig? Thinking { get; set; }
    [JsonPropertyName("output_config")] public JsonElement? OutputConfig { get; set; }
    [JsonPropertyName("safeguards")] public JsonElement? Safeguards { get; set; }
}

public sealed class AnthropicMessage
{
    [JsonPropertyName("role")] public string Role { get; set; } = "user";
    [JsonPropertyName("content")] public JsonElement Content { get; set; }
}

public sealed class AnthropicTool
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("input_schema")] public JsonElement? InputSchema { get; set; }
    [JsonPropertyName("cache_control")] public JsonElement? CacheControl { get; set; }
}

public sealed class AnthropicToolChoice
{
    [JsonPropertyName("type")] public string Type { get; set; } = "auto"; // auto | any | tool | none
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("disable_parallel_tool_use")] public bool? DisableParallelToolUse { get; set; }
}

public sealed class AnthropicThinkingConfig
{
    [JsonPropertyName("type")] public string Type { get; set; } = "enabled";
    [JsonPropertyName("budget_tokens")] public int? BudgetTokens { get; set; }
    [JsonPropertyName("display")] public string? Display { get; set; }
}

public sealed class AnthropicMessagesResponse
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("type")] public string Type { get; set; } = "message";
    [JsonPropertyName("role")] public string Role { get; set; } = "assistant";
    [JsonPropertyName("model")] public string Model { get; set; } = string.Empty;
    [JsonPropertyName("content")] public List<AnthropicContentBlock> Content { get; set; } = new();
    [JsonPropertyName("stop_reason")] public string? StopReason { get; set; }
    [JsonPropertyName("stop_sequence")] public string? StopSequence { get; set; }
    [JsonPropertyName("usage")] public AnthropicUsage Usage { get; set; } = new();
    [JsonPropertyName("safeguard_results")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AnthropicSafeguardResult>? SafeguardResults { get; set; }
}

public sealed class AnthropicSafeguardResult
{
    [JsonPropertyName("type")] public string Type { get; set; } = "dangerous_tool_use";
    [JsonPropertyName("status")] public AnthropicSafeguardStatus Status { get; set; } = new();
}

public sealed class AnthropicSafeguardStatus
{
    [JsonPropertyName("type")] public string Type { get; set; } = "available";
    [JsonPropertyName("tool_uses")] public Dictionary<string, AnthropicSafeguardToolUseResult> ToolUses { get; set; } = new(StringComparer.Ordinal);
}

public sealed class AnthropicSafeguardToolUseResult
{
    [JsonPropertyName("type")] public string Type { get; set; } = "evaluated";
    [JsonPropertyName("outcome")] public string Outcome { get; set; } = "not_flagged";
    [JsonPropertyName("explanation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Explanation { get; set; }
}

public sealed class AnthropicContentBlock
{
    [JsonPropertyName("type")] public string Type { get; set; } = "text";

    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }

    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    [JsonPropertyName("input")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Input { get; set; }

    [JsonPropertyName("thinking")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Thinking { get; set; }
}

public sealed class AnthropicUsage
{
    [JsonPropertyName("input_tokens")] public int InputTokens { get; set; }
    [JsonPropertyName("output_tokens")] public int OutputTokens { get; set; }
    [JsonPropertyName("cache_creation_input_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int CacheCreationInputTokens { get; set; }
    [JsonPropertyName("cache_read_input_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int CacheReadInputTokens { get; set; }
}

public sealed class AnthropicCountTokensRequest
{
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("messages")] public List<AnthropicMessage> Messages { get; set; } = new();
    [JsonPropertyName("system")] public JsonElement? System { get; set; }
    [JsonPropertyName("tools")] public List<AnthropicTool>? Tools { get; set; }
}
