// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text;
using CopilotProxy.Models;
using Microsoft.Copilot;

namespace CopilotProxy.Services;

public static class OpenAiContentMapper
{
    /// <summary>Returns only the text parts, for messages such as system prompts that cannot carry attachments.</summary>
    public static string FlattenText(OpenAiChatMessageContent? content)
    {
        if (content?.Parts == null)
        {
            return content?.Text ?? string.Empty;
        }

        return string.Join('\n', content.Parts
            .Where(p => string.Equals(p.Type, "text", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(p.Text))
            .Select(p => p.Text));
    }

    /// <summary>
    /// Returns the message text with inline markers for images, which are added to both attachment lists.
    /// </summary>
    public static string Flatten(
        OpenAiChatMessageContent? content,
        List<Attachment> attachments,
        List<Attachment> messageAttachments)
    {
        if (content == null || content.IsEmpty)
        {
            return string.Empty;
        }

        if (content.Text != null && content.Parts == null)
        {
            return content.Text;
        }

        var sb = new StringBuilder();
        if (content.Parts != null)
        {
            foreach (var part in content.Parts)
            {
                string? text = null;
                if (string.Equals(part.Type, "text", StringComparison.OrdinalIgnoreCase))
                {
                    text = part.Text;
                }
                else if (string.Equals(part.Type, "image_url", StringComparison.OrdinalIgnoreCase) && part.ImageUrl != null)
                {
                    var attachment = ConvertImageUrl(part.ImageUrl.Url);
                    if (attachment != null)
                    {
                        text = AttachmentMarker.Add(attachments, messageAttachments, attachment);
                    }
                }

                if (!string.IsNullOrEmpty(text))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(text);
                }
            }
        }

        return sb.ToString();
    }

    public static Attachment? ConvertImageUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            // data:[<mime>][;base64],<data>
            var commaIdx = url.IndexOf(',');
            if (commaIdx <= 5)
            {
                return null;
            }

            var meta = url.Substring(5, commaIdx - 5);
            var data = url.Substring(commaIdx + 1);
            var isBase64 = meta.Contains(";base64", StringComparison.OrdinalIgnoreCase);
            var mime = meta.Split(';')[0];
            if (string.IsNullOrWhiteSpace(mime))
            {
                mime = "image/png";
            }

            string base64;
            if (isBase64)
            {
                base64 = data;
            }
            else
            {
                base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(data)));
            }

            return new AttachmentBlob
            {
                Data = base64,
                MimeType = mime,
                DisplayName = $"image{GuessExtension(mime)}"
            };
        }

        if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var path = LocalFilePath.FromUri(url, OperatingSystem.IsWindows());
                return new AttachmentFile { Path = path, DisplayName = Path.GetFileName(path) };
            }
            catch (UriFormatException)
            {
                throw new ApiException(400, "invalid_request_error", "Image file URL is malformed.", "invalid_request_error");
            }
        }

        if (Path.IsPathRooted(url) && File.Exists(url))
        {
            return new AttachmentFile { Path = url, DisplayName = Path.GetFileName(url) };
        }

        // Plain http(s) URLs are not supported by the SDK runtime — surface as text instead of dropping.
        throw new ApiException(
            400,
            "unsupported_capability",
            "Image URLs must be data: URIs or local file paths. Remote http(s) image URLs are not supported by the Copilot SDK transport.",
            "invalid_request_error");
    }

    internal static string GuessExtension(string mime) => mime.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" => ".jpg",
        "image/png" => ".png",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        _ => ""
    };
}
