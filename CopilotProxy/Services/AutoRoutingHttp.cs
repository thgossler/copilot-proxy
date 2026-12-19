// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

namespace CopilotProxy.Services;

public static class AutoRoutingHttp
{
    public const string ConversationIdHeader = "X-Copilot-Proxy-Conversation-Id";

    public static async Task<AutoRoutingDecision?> ResolveAsync(
        HttpContext context,
        IAutoModelResolver resolver,
        CopilotChatRequest request,
        CancellationToken cancellationToken,
        System.Text.Json.JsonElement? metadata = null)
    {
        if (!resolver.IsRouterModel(request.Model))
        {
            return null;
        }

        var conversationId = context.Request.Headers[ConversationIdHeader].FirstOrDefault();
        var decision = await resolver.ResolveAsync(
            AutoRoutingResolutionRequest.FromChatRequest(
                request,
                conversationId,
                request.Tools.Count > 0,
                ReadMetadata(metadata)),
            cancellationToken);
        request.Model = decision.Target.Model;
        request.UpstreamProvider = decision.Target.Provider;
        ApplyHeaders(context, decision);
        return decision;
    }

    private static IReadOnlyDictionary<string, string>? ReadMetadata(System.Text.Json.JsonElement? metadata)
    {
        if (metadata is not { ValueKind: System.Text.Json.JsonValueKind.Object } value)
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
        {
            if (property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                result[property.Name] = property.Value.GetString() ?? string.Empty;
            }
        }
        return result;
    }

    public static void ApplyHeaders(HttpContext context, AutoRoutingDecision decision)
    {
        var response = context.Response;
        response.Headers["X-Proxy-Routed-Provider"] = decision.Target.Provider.ToString().ToLowerInvariant();
        response.Headers["X-Proxy-Routed-Tier"] = decision.Tier?.ToString().ToLowerInvariant() ?? "content";
        response.Headers["X-Proxy-Routed-Model"] = decision.Target.Model;
        response.Headers["X-Proxy-Route-Reason"] = decision.Reason;
        response.Headers["X-Proxy-Complexity-Score"] =
            decision.StrongWinRate?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        response.Headers["X-Proxy-Content-Route"] = decision.ContentRoute ?? string.Empty;
        response.Headers["X-Proxy-Content-Similarity"] = decision.ContentSimilarity?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        response.Headers["X-Proxy-Keyword-Score"] = decision.KeywordScore?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        response.Headers["X-Proxy-Keyword-Matches"] = decision.MatchedKeywords == null
            ? string.Empty
            : string.Join(", ", decision.MatchedKeywords);
        response.Headers["X-Proxy-Keyword-Edit-Distance"] = decision.KeywordEditDistance?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        response.Headers["X-Proxy-Router-Latency-Ms"] = decision.RouterLatency.TotalMilliseconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        if (decision.ContentSimilarity.HasValue)
        {
            response.Headers["X-Proxy-Content-Latency-Ms"] = decision.RouterLatency.TotalMilliseconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
