// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

namespace CopilotProxy.Services;

/// <summary>
/// Extracts request headers that should be forwarded to the Copilot SDK as
/// MessageOptions.RequestHeaders (used for Custom Provider passthrough). Any incoming
/// header with the prefix <c>x-copilot-forward-</c> is forwarded with the
/// prefix stripped, so a client header <c>x-copilot-forward-x-custom: foo</c>
/// becomes <c>x-custom: foo</c> on the outbound request.
/// </summary>
public static class RequestHeaderForwarder
{
    public const string ForwardPrefix = "x-copilot-forward-";

    public static Dictionary<string, string> Extract(IHeaderDictionary headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in headers)
        {
            if (key.StartsWith(ForwardPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var trimmed = key.Substring(ForwardPrefix.Length);
                if (trimmed.Length == 0) continue;
                result[trimmed] = value.ToString();
            }
        }
        return result;
    }
}
