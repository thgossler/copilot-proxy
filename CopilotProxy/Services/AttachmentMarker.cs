// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using Microsoft.Copilot;

namespace CopilotProxy.Services;

/// <summary>
/// Collects attachments for the single SDK prompt and returns an inline marker so the model
/// can tell where each attachment appeared in the original conversation.
/// </summary>
public static class AttachmentMarker
{
    public static string Add(List<Attachment> attachments, List<Attachment> messageAttachments, Attachment attachment)
    {
        attachments.Add(attachment);
        messageAttachments.Add(attachment);
        var number = attachments.Count;
        string? label;
        switch (attachment)
        {
            case AttachmentBlob blob:
                blob.DisplayName = $"attachment-{number}{Path.GetExtension(blob.DisplayName ?? string.Empty)}";
                label = blob.DisplayName;
                break;
            case AttachmentFile file:
                label = file.DisplayName ?? Path.GetFileName(file.Path);
                break;
            default:
                label = null;
                break;
        }
        return string.IsNullOrWhiteSpace(label)
            ? $"[attachment #{number}]"
            : $"[attachment #{number}: {label}]";
    }
}
