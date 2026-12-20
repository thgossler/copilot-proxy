// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace CopilotProxy.Services;

public interface IAutoModelResolver
{
    bool IsEnabled { get; }
    bool UsesCopilot { get; }
    string VirtualModel { get; }
    bool IsRouterModel(string? model);
    Task<AutoRoutingDecision> ResolveAsync(
        AutoRoutingResolutionRequest request,
        CancellationToken cancellationToken);
}

public sealed record AutoRoutingHistoryToolCall(string Name, string ArgumentsJson);

public sealed record AutoRoutingHistoryMessage(
    string Role,
    string Content,
    IReadOnlyList<AutoRoutingHistoryToolCall>? ToolCalls = null);

public sealed record AutoRoutingResolutionRequest(
    IReadOnlyList<AutoRoutingHistoryMessage> Messages,
    string? ConversationId,
    bool HasTools,
    IReadOnlyDictionary<string, string>? Metadata = null,
    int EstimatedPromptTokens = 0,
    int RequestedOutputTokens = 0)
{
    public static AutoRoutingResolutionRequest FromChatRequest(
        CopilotChatRequest request,
        string? conversationId = null,
        bool hasTools = false,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new AutoRoutingResolutionRequest(
            request.Messages.Select(message => new AutoRoutingHistoryMessage(
                message.Role,
                message.Content,
                message.ToolCalls.Select(call => new AutoRoutingHistoryToolCall(call.Name, call.ArgumentsJson)).ToArray())).ToList(),
            conversationId,
            hasTools || request.Tools.Count > 0,
            metadata,
            AutoModelResolver.EstimatePromptTokens(request),
            request.SamplingHints.MaxTokens ?? 0);
    }
}

public sealed record AutoRoutingDecision(
    AutoRoutingConfiguredTarget Target,
    AutoRoutingComplexityTier? Tier,
    double? StrongWinRate,
    string Reason,
    TimeSpan RouterLatency,
    bool Sticky = true,
    double? ContentSimilarity = null,
    string? ContentRoute = null,
    double? KeywordScore = null,
    IReadOnlyList<string>? MatchedKeywords = null,
    int? KeywordEditDistance = null);

public sealed class AutoModelResolver : IAutoModelResolver
{
    private readonly AutoRoutingOptions _options;
    private readonly AutoRoutingPolicy _policy;
    private readonly IComplexityRouter _complexityRouter;
    private readonly IContentVectorRouter? _contentRouter;
    private readonly ILogger<AutoModelResolver> _logger;
    private readonly ConcurrentDictionary<string, StickyEntry> _sticky = new(StringComparer.Ordinal);

    public AutoModelResolver(
        ProxyOptions options,
        IComplexityRouter complexityRouter,
        ILogger<AutoModelResolver> logger,
        IContentVectorRouter? contentRouter = null)
    {
        _options = options.AutoRouting;
        _policy = AutoRoutingConfiguration.BuildPolicy(_options);
        _complexityRouter = complexityRouter;
        _contentRouter = contentRouter;
        _logger = logger;
    }

    public bool IsEnabled =>
        (_options.ComplexityRoutingEnabled && _policy.HasDistinctComplexityTargets) ||
        (_options.ContentRoutingEnabled && _policy.HasFallbackTarget && _options.Content.Routes.Count > 0);

    public bool UsesCopilot => AutoRoutingConfiguration.UsesCopilotProvider(_options);

    public string VirtualModel => _policy.VirtualModel;

    public bool IsRouterModel(string? model) =>
        IsEnabled && string.Equals(model, _policy.VirtualModel, StringComparison.OrdinalIgnoreCase);

    public async Task<AutoRoutingDecision> ResolveAsync(
        AutoRoutingResolutionRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            throw new InvalidOperationException("Proxy auto-routing has no enabled routing component with a usable target.");
        }

        var userMessages = request.Messages
            .Where(message => string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var latestUser = userMessages.LastOrDefault()?.Content ?? string.Empty;
        var conversationKeys = BuildConversationKeys(userMessages);
        var stickyKey = NormalizeConversationId(
            request.ConversationId ?? GetMetadataConversationId(request.Metadata));

        if (_options.ContentRoutingEnabled)
        {
            var pathMatch = ContentPathMatcher.Match(request.Messages, _options.Content);
            if (pathMatch != null)
            {
                var provider = ParseProvider(pathMatch.Target.Provider);
                return Finalize(request, conversationKeys, stickyKey, new AutoRoutingDecision(
                    new AutoRoutingConfiguredTarget(null, provider, pathMatch.Target.Model, pathMatch.ContextWindowTokens),
                    null,
                    null,
                    $"path:{pathMatch.RouteName}",
                    pathMatch.Latency,
                    IsStickyContentRoute(pathMatch.Sticky),
                    ContentRoute: pathMatch.RouteName));
            }

            var mcpMatch = ContentMcpMatcher.Match(request.Messages, _options.Content);
            if (mcpMatch != null)
            {
                var provider = ParseProvider(mcpMatch.Target.Provider);
                return Finalize(request, conversationKeys, stickyKey, new AutoRoutingDecision(
                    new AutoRoutingConfiguredTarget(null, provider, mcpMatch.Target.Model, mcpMatch.ContextWindowTokens),
                    null,
                    null,
                    $"mcp:{mcpMatch.RouteName}",
                    mcpMatch.Latency,
                    IsStickyContentRoute(mcpMatch.Sticky),
                    ContentRoute: mcpMatch.RouteName));
            }
        }

        if (_options.Stickiness.Enabled &&
            TryGetSticky(stickyKey, conversationKeys, out var stickyContentEntry) &&
            stickyContentEntry.Tier == null)
        {
            return Finalize(request, conversationKeys, stickyKey, new AutoRoutingDecision(
                stickyContentEntry.Target,
                null,
                null,
                "sticky-content",
                TimeSpan.Zero,
                ContentRoute: stickyContentEntry.ContentRoute));
        }

        var matchAllContentHistory = _options.Stickiness.Enabled &&
            _options.Stickiness.ContentRouting &&
            _options.Stickiness.ContentRoutingMatchAllHistory;
        var contentMessages = matchAllContentHistory ? request.Messages : userMessages;
        var contentInputMessageCount = matchAllContentHistory
            ? contentMessages.Count
            : _options.Content.Input.RecentUserMessages;
        var contentKeywordInput = BuildSemanticInput(contentMessages, contentInputMessageCount);
        var contentVectorInputs = matchAllContentHistory
            ? BuildSemanticChunks(contentKeywordInput, _options.Content.Input.MaxCharacters)
            : [contentKeywordInput];

        if (_options.ContentRoutingEnabled)
        {
            var keywordMatch = ContentKeywordMatcher.Match(contentKeywordInput, _options.Content);
            if (keywordMatch != null)
            {
                var provider = ParseProvider(keywordMatch.Target.Provider);
                return Finalize(request, conversationKeys, stickyKey, new AutoRoutingDecision(
                    new AutoRoutingConfiguredTarget(null, provider, keywordMatch.Target.Model, keywordMatch.ContextWindowTokens),
                    null,
                    null,
                    $"keyword:{keywordMatch.RouteName}",
                    keywordMatch.Latency,
                    IsStickyContentRoute(keywordMatch.Sticky),
                    ContentRoute: keywordMatch.RouteName,
                    KeywordScore: keywordMatch.Confidence,
                    MatchedKeywords: keywordMatch.MatchedKeywords,
                    KeywordEditDistance: keywordMatch.EditDistance));
            }
        }

        var hasSemanticRoutes = _options.Content.Routes.Count == 0 ||
            _options.Content.Routes.Any(route => route.Examples.Length > 0);
        if (_options.ContentRoutingEnabled && hasSemanticRoutes)
        {
            ContentRouteMatch? match = null;
            if (_contentRouter == null)
            {
                if (ShouldFailClosedForContentRouting())
                {
                    throw CreateContentRoutingUnavailableException();
                }
            }
            else
            {
                try
                {
                    foreach (var input in contentVectorInputs)
                    {
                        match = await _contentRouter.MatchAsync(input, cancellationToken);
                        if (match != null)
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Content-vector routing failed; continuing with component-aware fallback behavior.");
                    if (ShouldFailClosedForContentRouting())
                    {
                        throw CreateContentRoutingUnavailableException();
                    }
                }
            }

            if (match != null)
            {
                var provider = ParseProvider(match.Target.Provider);
                return Finalize(request, conversationKeys, stickyKey, new AutoRoutingDecision(
                    new AutoRoutingConfiguredTarget(null, provider, match.Target.Model, match.ContextWindowTokens),
                    null,
                    null,
                    $"content-vector:{match.RouteName}",
                    match.Latency,
                    IsStickyContentRoute(match.Sticky),
                    match.Similarity,
                    match.RouteName));
            }
        }

        if (!_options.ComplexityRoutingEnabled)
        {
            return Finalize(request, conversationKeys, stickyKey, SelectTarget(_policy.FallbackTier, "fallback"));
        }

        if (_options.Stickiness.Enabled &&
            TryGetSticky(stickyKey, conversationKeys, out var stickyEntry))
        {
            return Finalize(request, conversationKeys, stickyKey, new AutoRoutingDecision(
                stickyEntry.Target,
                stickyEntry.Tier,
                null,
                "sticky",
                TimeSpan.Zero));
        }

        if (_options.Stickiness.Enabled &&
            request.Messages.Any(IsHighRouteMarker))
        {
            return Finalize(request, conversationKeys, stickyKey, SelectTarget(AutoRoutingComplexityTier.High, "history-marker"));
        }

        if (_options.ComplexityEscalation.Enabled && ContainsRetryKeyword(latestUser))
        {
            return Finalize(request, conversationKeys, stickyKey, SelectTarget(AutoRoutingComplexityTier.High, "retry-keyword"));
        }

        if (_options.ComplexityEscalation.Enabled &&
            _options.ComplexityEscalation.MaxMiddleTurns >= 0 &&
            userMessages.Count > _options.ComplexityEscalation.MaxMiddleTurns)
        {
            return Finalize(request, conversationKeys, stickyKey, SelectTarget(AutoRoutingComplexityTier.High, "turn-limit-high"));
        }

        if (_options.ComplexityEscalation.Enabled &&
            _options.ComplexityEscalation.MaxLowTurns >= 0 &&
            userMessages.Count > _options.ComplexityEscalation.MaxLowTurns)
        {
            return Finalize(request, conversationKeys, stickyKey, SelectTarget(AutoRoutingComplexityTier.Middle, "turn-limit-middle"));
        }

        ComplexityPrediction prediction;
        try
        {
            prediction = await _complexityRouter.PredictComplexityAsync(
                latestUser,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Auto-routing inference failed; using configured fallback tier {FallbackTier}.", _policy.FallbackTier);
            return Finalize(request, conversationKeys, stickyKey, SelectTarget(_policy.FallbackTier, "fallback"));
        }

        var tier = SelectComplexityTier(prediction.StrongWinRate);
        return Finalize(request, conversationKeys, stickyKey, new AutoRoutingDecision(
            RequireComplexityTarget(tier),
            tier,
            prediction.StrongWinRate,
            "score",
            prediction.Latency));
    }

    public static int EstimatePromptTokens(CopilotChatRequest request)
    {
        var total = 0;
        foreach (var message in request.SystemMessages)
        {
            total += TokenCounter.Count(message, request.Model) + 4;
        }
        foreach (var message in request.Messages)
        {
            total += TokenCounter.Count(message.Content, request.Model) + 4;
            foreach (var call in message.ToolCalls)
            {
                total += TokenCounter.Count(call.Name, request.Model) +
                    TokenCounter.Count(call.ArgumentsJson, request.Model) + 8;
            }
        }
        foreach (var tool in request.Tools)
        {
            total += TokenCounter.Count(tool.Name, request.Model) +
                TokenCounter.Count(tool.Description, request.Model) +
                (tool.Parameters.HasValue ? TokenCounter.Count(tool.Parameters.Value.GetRawText(), request.Model) : 0) + 8;
        }
        if (request.ResponseFormat?.Schema is { } schema)
        {
            total += TokenCounter.Count(schema.GetRawText(), request.Model);
        }
        total += request.Attachments.Count * 1100;
        return Math.Max(1, total);
    }

    private AutoRoutingDecision SelectTarget(AutoRoutingComplexityTier requestedTier, string reason)
    {
        var tier = ResolveAvailableComplexityTier(requestedTier);
        return new AutoRoutingDecision(
            RequireComplexityTarget(tier),
            tier,
            null,
            reason,
            TimeSpan.Zero);
    }

    private AutoRoutingDecision Finalize(
        AutoRoutingResolutionRequest request,
        IReadOnlyList<string> conversationKeys,
        string? stickyKey,
        AutoRoutingDecision decision)
    {
        var constrained = ConstrainToContext(request, decision);
        var remembered = Remember(request, conversationKeys, stickyKey, constrained);
        _logger.LogInformation(
            "Routed {VirtualModel} to {Provider}/{Model} at tier {Tier} for score {Score:F4} in {LatencyMs:F2} ms ({Reason}).",
            _policy.VirtualModel,
            remembered.Target.Provider,
            remembered.Target.Model,
            remembered.Tier,
            remembered.StrongWinRate,
            remembered.RouterLatency.TotalMilliseconds,
            remembered.Reason);
        return remembered;
    }

    private AutoRoutingDecision ConstrainToContext(
        AutoRoutingResolutionRequest request,
        AutoRoutingDecision decision)
    {
        if (!_options.Context.Enabled || request.EstimatedPromptTokens <= 0)
        {
            return decision;
        }

        var selectedContext = decision.Target.ContextWindowTokens;
        if (!selectedContext.HasValue)
        {
            return decision;
        }

        var outputReserve = Math.Max(
            request.RequestedOutputTokens,
            _options.Context.DefaultOutputReserveTokens);
        var requiredPromptTokens = (long)request.EstimatedPromptTokens *
            (100 + _options.Context.TokenSafetyMarginPercent) / 100;
        var requiredTokens = requiredPromptTokens + outputReserve;
        if (requiredTokens <= selectedContext.Value)
        {
            return decision;
        }

        if (string.Equals(_options.Context.OverflowBehavior, "promote", StringComparison.OrdinalIgnoreCase) &&
            decision.Tier.HasValue)
        {
            var promoted = _policy.ComplexityTargets
                .Where(target => target.Tier.HasValue && (int)target.Tier.Value > (int)decision.Tier.Value && target.ContextWindowTokens.HasValue)
                .OrderBy(target => target.Tier)
                .FirstOrDefault(target => target.ContextWindowTokens >= requiredTokens);
            if (promoted != null)
            {
                _logger.LogInformation(
                    "Context requirement {RequiredTokens} exceeds tier {OriginalTier} capacity {ContextWindowTokens}; promoting to {PromotedTier}.",
                    requiredTokens,
                    decision.Tier,
                    selectedContext.Value,
                    promoted.Tier);
                return decision with
                {
                    Target = promoted,
                    Tier = promoted.Tier,
                    Reason = $"{decision.Reason}-context-promotion"
                };
            }
        }
        else if (!string.Equals(_options.Context.OverflowBehavior, "promote", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(_options.Context.OverflowBehavior, "error", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "Auto-routing context overflow behavior must be 'promote' or 'error'.",
                nameof(_options.Context));
        }

        throw new ApiException(
            400,
            "context_length_exceeded",
            $"Estimated request size {requiredTokens} tokens exceeds the configured context capacity for '{decision.Tier?.ToString().ToLowerInvariant() ?? decision.Target.Model}' and no larger target is available.",
            "invalid_request_error");
    }

    private AutoRoutingComplexityTier SelectComplexityTier(double strongWinRate)
    {
        if (_policy.FindComplexityTarget(AutoRoutingComplexityTier.High) != null &&
            strongWinRate >= _options.ComplexityThresholds.MiddleToHigh)
        {
            return AutoRoutingComplexityTier.High;
        }

        if (_policy.FindComplexityTarget(AutoRoutingComplexityTier.Middle) != null &&
            strongWinRate >= _options.ComplexityThresholds.LowToMiddle)
        {
            return AutoRoutingComplexityTier.Middle;
        }

        if (_policy.FindComplexityTarget(AutoRoutingComplexityTier.Low) != null)
        {
            return AutoRoutingComplexityTier.Low;
        }

        return ResolveAvailableComplexityTier(AutoRoutingComplexityTier.Middle);
    }

    private bool IsStickyContentRoute(bool routeSticky) =>
        _options.Stickiness.Enabled &&
        (routeSticky || _options.Stickiness.ContentRouting);

    private bool ShouldFailClosedForContentRouting() =>
        _options.Stickiness.Enabled &&
        _options.Stickiness.ContentRouting;

    private static ApiException CreateContentRoutingUnavailableException() =>
        new(
            503,
            "content_routing_unavailable",
            "Sticky content routing could not determine a safe target because the semantic router is unavailable.",
            "server_error");

    private AutoRoutingComplexityTier ResolveAvailableComplexityTier(AutoRoutingComplexityTier preferred)
    {
        if (_policy.FindComplexityTarget(preferred) != null)
        {
            return preferred;
        }

        var candidates = preferred switch
        {
            AutoRoutingComplexityTier.High => new[] { AutoRoutingComplexityTier.Middle, AutoRoutingComplexityTier.Low },
            AutoRoutingComplexityTier.Middle => new[] { AutoRoutingComplexityTier.High, AutoRoutingComplexityTier.Low },
            _ => new[] { AutoRoutingComplexityTier.Middle, AutoRoutingComplexityTier.High }
        };
        return candidates.First(tier => _policy.FindComplexityTarget(tier) != null);
    }

    private AutoRoutingConfiguredTarget RequireComplexityTarget(AutoRoutingComplexityTier tier) =>
        _policy.FindComplexityTarget(tier)
        ?? throw new InvalidOperationException($"Auto-routing tier '{tier}' is not configured.");

    private AutoRoutingDecision Remember(
        AutoRoutingResolutionRequest request,
        IReadOnlyList<string> conversationKeys,
        string? explicitConversationId,
        AutoRoutingDecision decision)
    {
        if (!_options.Stickiness.Enabled || !decision.Sticky || decision.Tier == AutoRoutingComplexityTier.Low)
        {
            return decision;
        }

        var expires = DateTimeOffset.UtcNow.Add(_options.Stickiness.ConversationTtl);
        var entry = new StickyEntry(decision.Target, decision.Tier, decision.ContentRoute, expires);
        if (explicitConversationId != null)
        {
            _sticky[$"id:{explicitConversationId}"] = entry;
        }

        var fullKey = conversationKeys.LastOrDefault();
        if (!string.IsNullOrWhiteSpace(fullKey))
        {
            _sticky[$"history:{fullKey}"] = entry;
        }
        TrimStickyCache();
        return decision;
    }

    private bool TryGetSticky(
        string? explicitConversationId,
        IReadOnlyList<string> conversationKeys,
        out StickyEntry entry)
    {
        var now = DateTimeOffset.UtcNow;
        if (explicitConversationId != null && TryGetSticky($"id:{explicitConversationId}", now, out entry))
        {
            return true;
        }

        for (var index = conversationKeys.Count - 1; index >= 0; index--)
        {
            if (TryGetSticky($"history:{conversationKeys[index]}", now, out entry))
            {
                return true;
            }
        }

        entry = default!;
        return false;
    }

    private bool TryGetSticky(string key, DateTimeOffset now, out StickyEntry entry)
    {
        if (_sticky.TryGetValue(key, out var stored))
        {
            if (stored.Expires > now)
            {
                entry = stored;
                return true;
            }

            _sticky.TryRemove(key, out _);
        }

        entry = default!;
        return false;
    }

    private void TrimStickyCache()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, entry) in _sticky)
        {
            if (entry.Expires <= now)
            {
                _sticky.TryRemove(key, out _);
            }
        }

        while (_sticky.Count > _options.Stickiness.MaxCachedConversations)
        {
            var oldest = _sticky.OrderBy(pair => pair.Value.Expires).FirstOrDefault();
            if (string.IsNullOrEmpty(oldest.Key) || !_sticky.TryRemove(oldest.Key, out _))
            {
                break;
            }
        }
    }

    private bool ContainsRetryKeyword(string prompt)
    {
        return _options.ComplexityEscalation.RetryKeywords.Any(keyword =>
            !string.IsNullOrWhiteSpace(keyword) &&
            prompt.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildSemanticInput(IReadOnlyList<AutoRoutingHistoryMessage> messages, int userTurnCount)
    {
        var count = Math.Max(1, userTurnCount);
        return string.Join("\n", messages.TakeLast(count).Select(message => message.Content));
    }

    private static IReadOnlyList<string> BuildSemanticChunks(string text, int maxCharacters)
    {
        if (text.Length <= maxCharacters)
        {
            return [text];
        }

        var chunks = new List<string>((text.Length + maxCharacters - 1) / maxCharacters);
        for (var offset = 0; offset < text.Length; offset += maxCharacters)
        {
            chunks.Add(text.Substring(offset, Math.Min(maxCharacters, text.Length - offset)));
        }
        return chunks;
    }

    private static AutoRoutingProvider ParseProvider(string provider) =>
        provider.Trim().ToLowerInvariant() switch
        {
            "copilot" => AutoRoutingProvider.Copilot,
            "custom" => AutoRoutingProvider.Custom,
            _ => throw new ArgumentException($"Auto-routing provider '{provider}' is invalid.", nameof(provider))
        };

    private static bool IsHighRouteMarker(AutoRoutingHistoryMessage message)
    {
        return string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase) &&
            message.Content.Contains("[[copilot-proxy-route:high]]", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> BuildConversationKeys(IReadOnlyList<AutoRoutingHistoryMessage> userMessages)
    {
        var keys = new List<string>(userMessages.Count);
        var builder = new StringBuilder();
        foreach (var message in userMessages)
        {
            builder.Append(message.Content).Append('\u001f');
            keys.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))));
        }
        return keys;
    }

    private static string? GetMetadataConversationId(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata == null)
        {
            return null;
        }

        foreach (var key in new[] { "conversation_id", "conversationId", "x-copilot-proxy-conversation-id" })
        {
            if (metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }
        return null;
    }

    private static string? NormalizeConversationId(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return null;
        }

        var trimmed = conversationId.Trim();
        return trimmed.Length <= 256 ? trimmed : trimmed[..256];
    }

    private sealed record StickyEntry(
        AutoRoutingConfiguredTarget Target,
        AutoRoutingComplexityTier? Tier,
        string? ContentRoute,
        DateTimeOffset Expires);
}
