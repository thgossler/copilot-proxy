// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using Microsoft.Copilot.Rpc;

namespace CopilotProxy.Services;

/// <summary>
/// Adapts client-requested generation settings to what the selected Copilot model supports.
/// </summary>
public static class ModelRequestNormalizer
{
    private static readonly string[] EffortOrder = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    public static void Apply(CopilotChatRequest request, Model model)
    {
        request.ReasoningEffort = NormalizeReasoningEffort(request.ReasoningEffort, model);

        var maxOutput = model.Capabilities?.Limits?.MaxOutputTokens;
        if (request.SamplingHints.MaxTokens is > 0 && maxOutput is > 0 && request.SamplingHints.MaxTokens > maxOutput)
        {
            request.SamplingHints.MaxTokens = (int)maxOutput.Value;
        }
    }

    public static string? NormalizeReasoningEffort(string? requested, Model model)
    {
        if (string.IsNullOrWhiteSpace(requested) || model.Capabilities?.Supports?.ReasoningEffort != true)
        {
            return null;
        }

        var effort = requested.Trim().ToLowerInvariant();
        var supported = model.SupportedReasoningEfforts?
            .Select(e => e.ToString().ToLowerInvariant())
            .ToList();
        if (supported is not { Count: > 0 } || supported.Contains(effort))
        {
            return effort;
        }

        var requestedRank = Array.IndexOf(EffortOrder, effort);
        if (requestedRank < 0)
        {
            return model.DefaultReasoningEffort?.ToString();
        }

        return supported
            .Select(e => (Effort: e, Rank: Array.IndexOf(EffortOrder, e)))
            .Where(e => e.Rank >= 0)
            .OrderBy(e => Math.Abs(e.Rank - requestedRank))
            .ThenByDescending(e => e.Rank)
            .Select(e => e.Effort)
            .FirstOrDefault();
    }
}
