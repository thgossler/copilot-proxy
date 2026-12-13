// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

#pragma warning disable MCPSDK001 // History import is the only SDK path for native multi-turn replay.

namespace CopilotProxy.Services;

/// <summary>
/// Native conversation replay for one request: prior turns imported as session history plus the message that starts the turn.
/// </summary>
public sealed class ConversationPlan
{
    public List<HistoryImportConversationEvent> History { get; } = new();
    public HashSet<string> ImportedMessageIds { get; } = new(StringComparer.Ordinal);

    /// <summary>The trailing user message to send; null when the turn continues after tool results.</summary>
    public ChatMessage? FinalUserMessage { get; set; }
}

/// <summary>
/// Converts protocol-neutral messages into Copilot session history so the model sees real turns,
/// tool requests, and tool results instead of a flattened transcript.
/// </summary>
public static class ConversationHistoryBuilder
{
    /// <summary>Returns null when the conversation cannot be represented natively.</summary>
    public static ConversationPlan? TryBuild(IReadOnlyList<ChatMessage> messages)
    {
        var conversation = messages
            .Where(m => !HasRole(m, "system") && !HasRole(m, "developer"))
            .ToList();
        if (conversation.Count == 0)
        {
            return null;
        }

        var plan = new ConversationPlan();
        var historyCount = conversation.Count;
        var last = conversation[^1];
        if (HasRole(last, "user"))
        {
            plan.FinalUserMessage = last;
            historyCount--;
        }
        else if (!HasRole(last, "tool"))
        {
            // Assistant prefill has no native equivalent.
            return null;
        }

        var turnByToolCallId = new Dictionary<string, string>(StringComparer.Ordinal);
        var completedToolCallIds = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            for (var i = 0; i < historyCount; i++)
            {
                var message = conversation[i];
                if (HasRole(message, "assistant"))
                {
                    var content = new StringBuilder(message.Content);
                    var toolCalls = new List<CopilotToolCall>(message.ToolCalls);
                    // Responses input splits one assistant turn into a message item plus separate function_call items.
                    while (i + 1 < historyCount && HasRole(conversation[i + 1], "assistant"))
                    {
                        i++;
                        if (!string.IsNullOrEmpty(conversation[i].Content))
                        {
                            if (content.Length > 0) content.Append('\n');
                            content.Append(conversation[i].Content);
                        }
                        toolCalls.AddRange(conversation[i].ToolCalls);
                    }
                    AddAssistantTurn(plan, content.ToString(), toolCalls, turnByToolCallId);
                }
                else if (HasRole(message, "tool"))
                {
                    if (string.IsNullOrEmpty(message.ToolCallId) ||
                        !turnByToolCallId.TryGetValue(message.ToolCallId, out var turnId) ||
                        !completedToolCallIds.Add(message.ToolCallId))
                    {
                        return null;
                    }
                    AddToolResult(plan, message, turnId);
                }
                else if (HasRole(message, "user"))
                {
                    plan.History.Add(UserMessage(message.Content, message.Attachments));
                }
                else
                {
                    return null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return plan;
    }

    private static void AddAssistantTurn(
        ConversationPlan plan,
        string content,
        List<CopilotToolCall> toolCalls,
        Dictionary<string, string> turnByToolCallId)
    {
        var turnId = $"turn_{Guid.NewGuid():N}";
        var messageId = $"imported_{Guid.NewGuid():N}";
        plan.ImportedMessageIds.Add(messageId);
        plan.History.Add(new HistoryImportConversationEventAssistantMessage
        {
            Data = new HistoryImportAssistantMessage
            {
                MessageId = messageId,
                Content = content,
                TurnId = turnId,
                ToolRequests = toolCalls.Count == 0
                    ? null
                    : toolCalls.Select(call => new HistoryImportToolRequest
                    {
                        ToolCallId = call.ToolCallId,
                        Name = call.Name,
                        Arguments = ParseArguments(call.ArgumentsJson)
                    }).ToList()
            }
        });

        foreach (var call in toolCalls)
        {
            turnByToolCallId[call.ToolCallId] = turnId;
            plan.History.Add(new HistoryImportConversationEventToolExecutionStart
            {
                Data = new HistoryImportToolInvocation
                {
                    ToolCallId = call.ToolCallId,
                    ToolName = call.Name,
                    Arguments = ParseArguments(call.ArgumentsJson),
                    TurnId = turnId
                }
            });
        }
    }

    private static void AddToolResult(ConversationPlan plan, ChatMessage message, string turnId)
    {
        plan.History.Add(new HistoryImportConversationEventToolExecutionComplete
        {
            Data = new HistoryImportToolCompletion
            {
                ToolCallId = message.ToolCallId!,
                TurnId = turnId,
                Success = !message.IsError,
                Result = message.IsError ? null : new HistoryImportToolOutput { Content = message.Content },
                Error = message.IsError ? new HistoryImportToolError { Message = message.Content } : null
            }
        });

        if (message.Attachments.Count > 0)
        {
            // Tool results carry text only; images returned by a tool follow as a user message.
            plan.History.Add(UserMessage(
                $"Attachments returned by tool call {message.ToolCallId}.",
                message.Attachments));
        }
    }

    private static HistoryImportConversationEventUserMessage UserMessage(string content, List<Attachment> attachments)
    {
        return new HistoryImportConversationEventUserMessage
        {
            Data = new HistoryImportUserMessage
            {
                Content = content,
                Attachments = attachments.Count == 0 ? null : attachments.Select(ToImportAttachment).ToList()
            }
        };
    }

    private static HistoryImportAttachment ToImportAttachment(Attachment attachment)
    {
        switch (attachment)
        {
            case AttachmentBlob blob:
                return new HistoryImportAttachment
                {
                    Type = HistoryImportAttachmentType.Blob,
                    MimeType = blob.MimeType ?? "application/octet-stream",
                    DisplayName = blob.DisplayName ?? "attachment",
                    Data = blob.Data ?? string.Empty
                };
            case AttachmentFile file:
                return new HistoryImportAttachment
                {
                    Type = HistoryImportAttachmentType.Blob,
                    MimeType = GuessMimeType(file.Path),
                    DisplayName = file.DisplayName ?? Path.GetFileName(file.Path),
                    Data = Convert.ToBase64String(File.ReadAllBytes(file.Path))
                };
            default:
                throw new IOException($"Attachment type '{attachment.GetType().Name}' cannot be imported.");
        }
    }

    private static JsonElement ParseArguments(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(argumentsJson);
        }
    }

    private static string GuessMimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".pdf" => "application/pdf",
        _ => "application/octet-stream"
    };

    private static bool HasRole(ChatMessage message, string role) =>
        string.Equals(message.Role?.Trim(), role, StringComparison.OrdinalIgnoreCase);
}
