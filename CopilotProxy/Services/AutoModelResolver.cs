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

public sealed record AutoRoutingHistoryMessage(string Role, string Content);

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
            request.Messages.Select(message => new AutoRoutingHistoryMessage(message.Role, message.Content)).ToList(),
            conversationId,
            hasTools || request.Tools.Count > 0,
            metadata,
            AutoModelResolver.EstimatePromptTokens(request),
            request.SamplingHints.MaxTokens ?? 0);
    }
}

public sealed record AutoRoutingDecision(
    AutoRoutingConfiguredTarget Target,
    AutoRoutingTier Tier,
    double? StrongWinRate,
    string Reason,
    TimeSpan RouterLatency);

public sealed class AutoModelResolver : IAutoModelResolver
{
    private readonly AutoRoutingOptions _options;
    private readonly AutoRoutingPolicy _policy;
    private readonly IBertDifficultyRouter _router;
    private readonly ILogger<AutoModelResolver> _logger;
    private readonly ConcurrentDictionary<string, StickyEntry> _sticky = new(StringComparer.Ordinal);

    public AutoModelResolver(
        ProxyOptions options,
        IBertDifficultyRouter router,
        ILogger<AutoModelResolver> logger)
    {
        _options = options.AutoRouting;
        _policy = AutoRoutingConfiguration.BuildPolicy(_options);
        _router = router;
        _logger = logger;
    }

    public bool IsEnabled => _options.Enabled && _policy.IsEnabled;

    public bool UsesCopilot => _policy.UsesCopilot;

    public string VirtualModel => _policy.VirtualModel;

    public bool IsRouterModel(string? model) =>
        IsEnabled && string.Equals(model, _policy.VirtualModel, StringComparison.OrdinalIgnoreCase);

    public async Task<AutoRoutingDecision> ResolveAsync(
        AutoRoutingResolutionRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            throw new InvalidOperationException("Proxy auto-routing is not enabled with at least two distinct targets.");
        }

        var userMessages = request.Messages
            .Where(message => string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var latestUser = userMessages.LastOrDefault()?.Content ?? string.Empty;
        var conversationKeys = BuildConversationKeys(userMessages);
        var stickyKey = NormalizeConversationId(
            request.ConversationId ?? GetMetadataConversationId(request.Metadata));

        if (_options.Escalation.Sticky &&
            TryGetSticky(stickyKey, conversationKeys, out var stickyTier))
        {
            return Finalize(request, conversationKeys, stickyKey, SelectTarget(stickyTier, "sticky"));
        }

        if (_options.Escalation.Sticky &&
            request.Messages.Any(IsHighRouteMarker))
        {
            return Finalize(request, conversationKeys, stickyKey, SelectTarget(AutoRoutingTier.High, "history-marker"));
        }

        if (_options.Escalation.Enabled && ContainsRetryKeyword(latestUser))
        {
            return Finalize(request, conversationKeys, stickyKey, SelectTarget(AutoRoutingTier.High, "retry-keyword"));
        }

        if (_options.Escalation.Enabled &&
            _options.Escalation.MaxMiddleTurns >= 0 &&
            userMessages.Count > _options.Escalation.MaxMiddleTurns)
        {
            return Finalize(request, conversationKeys, stickyKey, SelectTarget(AutoRoutingTier.High, "turn-limit-high"));
        }

        if (_options.Escalation.Enabled &&
            _options.Escalation.MaxLowTurns >= 0 &&
            userMessages.Count > _options.Escalation.MaxLowTurns)
        {
            return Finalize(request, conversationKeys, stickyKey, SelectTarget(AutoRoutingTier.Middle, "turn-limit-middle"));
        }

        DifficultyPrediction prediction;
        try
        {
            prediction = await _router.PredictStrongWinRateAsync(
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

        var tier = SelectTier(prediction.StrongWinRate);
        return Finalize(request, conversationKeys, stickyKey, new AutoRoutingDecision(
            RequireTarget(tier),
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

    private AutoRoutingDecision SelectTarget(AutoRoutingTier requestedTier, string reason)
    {
        var tier = ResolveAvailableTier(requestedTier);
        return new AutoRoutingDecision(
            RequireTarget(tier),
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

        if (string.Equals(_options.Context.OverflowBehavior, "promote", StringComparison.OrdinalIgnoreCase))
        {
            var promoted = _policy.Targets
                .Where(target => (int)target.Tier > (int)decision.Tier && target.ContextWindowTokens.HasValue)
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
        else if (!string.Equals(_options.Context.OverflowBehavior, "error", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "Auto-routing context overflow behavior must be 'promote' or 'error'.",
                nameof(_options.Context));
        }

        throw new ApiException(
            400,
            "context_length_exceeded",
            $"Estimated request size {requiredTokens} tokens exceeds the configured context capacity for tier '{decision.Tier.ToString().ToLowerInvariant()}' and no larger target is available.",
            "invalid_request_error");
    }

    private AutoRoutingTier SelectTier(double strongWinRate)
    {
        if (_policy.FindTarget(AutoRoutingTier.High) != null &&
            strongWinRate >= _options.Thresholds.MiddleToHigh)
        {
            return AutoRoutingTier.High;
        }

        if (_policy.FindTarget(AutoRoutingTier.Middle) != null &&
            strongWinRate >= _options.Thresholds.LowToMiddle)
        {
            return AutoRoutingTier.Middle;
        }

        if (_policy.FindTarget(AutoRoutingTier.Low) != null)
        {
            return AutoRoutingTier.Low;
        }

        return ResolveAvailableTier(AutoRoutingTier.Middle);
    }

    private AutoRoutingTier ResolveAvailableTier(AutoRoutingTier preferred)
    {
        if (_policy.FindTarget(preferred) != null)
        {
            return preferred;
        }

        var candidates = preferred switch
        {
            AutoRoutingTier.High => new[] { AutoRoutingTier.Middle, AutoRoutingTier.Low },
            AutoRoutingTier.Middle => new[] { AutoRoutingTier.High, AutoRoutingTier.Low },
            _ => new[] { AutoRoutingTier.Middle, AutoRoutingTier.High }
        };
        return candidates.First(tier => _policy.FindTarget(tier) != null);
    }

    private AutoRoutingConfiguredTarget RequireTarget(AutoRoutingTier tier) =>
        _policy.FindTarget(tier)
        ?? throw new InvalidOperationException($"Auto-routing tier '{tier}' is not configured.");

    private AutoRoutingDecision Remember(
        AutoRoutingResolutionRequest request,
        IReadOnlyList<string> conversationKeys,
        string? explicitConversationId,
        AutoRoutingDecision decision)
    {
        if (!_options.Escalation.Sticky || decision.Tier == AutoRoutingTier.Low)
        {
            return decision;
        }

        var expires = DateTimeOffset.UtcNow.Add(_options.Escalation.ConversationTtl);
        if (explicitConversationId != null)
        {
            _sticky[$"id:{explicitConversationId}"] = new StickyEntry(decision.Tier, expires);
        }

        var fullKey = conversationKeys.LastOrDefault();
        if (!string.IsNullOrWhiteSpace(fullKey))
        {
            _sticky[$"history:{fullKey}"] = new StickyEntry(decision.Tier, expires);
        }
        TrimStickyCache();
        return decision;
    }

    private bool TryGetSticky(
        string? explicitConversationId,
        IReadOnlyList<string> conversationKeys,
        out AutoRoutingTier tier)
    {
        var now = DateTimeOffset.UtcNow;
        if (explicitConversationId != null && TryGetSticky($"id:{explicitConversationId}", now, out tier))
        {
            return true;
        }

        for (var index = conversationKeys.Count - 1; index >= 0; index--)
        {
            if (TryGetSticky($"history:{conversationKeys[index]}", now, out tier))
            {
                return true;
            }
        }

        tier = default;
        return false;
    }

    private bool TryGetSticky(string key, DateTimeOffset now, out AutoRoutingTier tier)
    {
        if (_sticky.TryGetValue(key, out var entry))
        {
            if (entry.Expires > now)
            {
                tier = entry.Tier;
                return true;
            }

            _sticky.TryRemove(key, out _);
        }

        tier = default;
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

        while (_sticky.Count > _options.Escalation.MaxCachedConversations)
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
        return _options.Escalation.RetryKeywords.Any(keyword =>
            !string.IsNullOrWhiteSpace(keyword) &&
            prompt.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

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

    private sealed record StickyEntry(AutoRoutingTier Tier, DateTimeOffset Expires);
}
