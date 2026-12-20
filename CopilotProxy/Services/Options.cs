// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;

namespace CopilotProxy.Services;

public sealed class ProxyOptions
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 31415;
    public string? DefaultModel { get; set; }
    public string? AccessKey { get; set; }
    public string LogLevel { get; set; } = "Warning";
    public TlsOptions Tls { get; set; } = new();
    public ProxyServiceOptions Service { get; set; } = new();
    public CopilotOptions Copilot { get; set; } = new();
    public GitHubEnterpriseServerOptions GitHubEnterpriseServer { get; set; } = new();
    public AzureFoundryOptions AzureFoundry { get; set; } = new();
    public CustomProviderOptions Custom { get; set; } = new();
    public AutoRoutingOptions AutoRouting { get; set; } = new();
}

public sealed class AutoRoutingOptions
{
    public string? ConfigurationPath { get; set; }
    public string VirtualModel { get; set; } = "router";
    public AutoRoutingComplexityTargetsOptions ComplexityTargets { get; set; } = new();
    public AutoRoutingProviderOptions Providers { get; set; } = new();
    public AutoRoutingComplexityOptions Complexity { get; set; } = new();
    public AutoRoutingContentOptions Content { get; set; } = new();
    public AutoRoutingComplexityRouterModelOptions ComplexityRouterModel { get; set; } = new();
    public AutoRoutingComplexityThresholdOptions ComplexityThresholds { get; set; } = new();
    public AutoRoutingComplexityEscalationOptions ComplexityEscalation { get; set; } = new();
    public AutoRoutingStickinessOptions Stickiness { get; set; } = new();
    public AutoRoutingContextOptions Context { get; set; } = new();
    public AutoRoutingDownloadOptions ComplexityDownload { get; set; } = new();
    public string FallbackTier { get; set; } = "middle";
    public bool UpdateComplexityRouterModel { get; set; }

    public bool ComplexityRoutingEnabled => Complexity.Enabled == true;
    public bool ContentRoutingEnabled => Content.Enabled;
    public bool RoutingEnabled => ComplexityRoutingEnabled || ContentRoutingEnabled;
}

public sealed class AutoRoutingComplexityOptions
{
    public bool? Enabled { get; set; }
}

public sealed class AutoRoutingContentOptions
{
    public bool Enabled { get; set; }
    public AutoRoutingContentEmbeddingModelOptions EmbeddingModel { get; set; } = new();
    public AutoRoutingContentInputOptions Input { get; set; } = new();
    public double MinMatchMargin { get; set; } = 0.03;
    public string NoMatchBehavior { get; set; } = "fallback";
    public List<AutoRoutingContentRouteOptions> Routes { get; set; } = [];
    public AutoRoutingDownloadOptions Download { get; set; } = new();
    public bool UpdateModel { get; set; }
}

public sealed class AutoRoutingContentEmbeddingModelOptions
{
    public string? ModelPath { get; set; }
    public string? TokenizerPath { get; set; }
    public string? MetadataPath { get; set; }
    public int MaxSequenceLength { get; set; } = 256;
    public int IntraOpThreads { get; set; } = 1;
}

public sealed class AutoRoutingContentInputOptions
{
    public int RecentUserMessages { get; set; } = 2;
    public int MaxCharacters { get; set; } = 8000;
}

public sealed class AutoRoutingContentRouteOptions
{
    public string Name { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public double Threshold { get; set; } = 0.78;
    public bool Sticky { get; set; }
    public int? ContextWindowTokens { get; set; }
    public string[] Examples { get; set; } = [];
    public int MinKeywordMatches { get; set; } = 1;
    public int MaxEditDistance { get; set; } = 1;
    public AutoRoutingContentKeywordOptions[] Keywords { get; set; } = [];
    public string[] Paths { get; set; } = [];
    public string[] McpServers { get; set; } = [];
}

public sealed class AutoRoutingContentKeywordOptions
{
    public string Phrase { get; set; } = string.Empty;
    public int? MaxEditDistance { get; set; }
}

public sealed class AutoRoutingComplexityTargetsOptions
{
    public AutoRoutingTarget? Low { get; set; }
    public AutoRoutingTarget? Middle { get; set; }
    public AutoRoutingTarget? High { get; set; }
}

public sealed class AutoRoutingTarget
{
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public int? ContextWindowTokens { get; set; }
}

public sealed class AutoRoutingContextOptions
{
    public bool Enabled { get; set; } = true;
    public string OverflowBehavior { get; set; } = "promote";
    public int DefaultOutputReserveTokens { get; set; } = 4096;
    public int TokenSafetyMarginPercent { get; set; } = 5;
}

public sealed class AutoRoutingProviderOptions
{
    public AutoRoutingCustomProviderOptions Custom { get; set; } = new();
}

public sealed class AutoRoutingCustomProviderOptions
{
    public string? BaseUrl { get; set; }
    public string? ApiKey { get; set; }
    public string? ApiKeyEnvironment { get; set; }
    public string? BearerToken { get; set; }
    public string? BearerTokenEnvironment { get; set; }
    public IReadOnlyDictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();
}

public sealed class AutoRoutingComplexityRouterModelOptions
{
    public string? ModelPath { get; set; }
    public string? VocabPath { get; set; }
    public string? MetadataPath { get; set; }
    public int MaxSequenceLength { get; set; } = 512;
    public int IntraOpThreads { get; set; } = 1;
}

public sealed class AutoRoutingComplexityThresholdOptions
{
    public double LowToMiddle { get; set; } = 0.35;
    public double MiddleToHigh { get; set; } = 0.40;
}

public sealed class AutoRoutingComplexityEscalationOptions
{
    public bool Enabled { get; set; } = true;
    public int MaxLowTurns { get; set; } = 3;
    public int MaxMiddleTurns { get; set; } = 6;
    public string[] RetryKeywords { get; set; } =
    [
        "still failing",
        "same error",
        "didn't work",
        "does not work",
        "try again",
        "wrong"
    ];
}

public sealed class AutoRoutingStickinessOptions
{
    public bool Enabled { get; set; } = true;
    public bool ContentRouting { get; set; }
    public bool ContentRoutingMatchAllHistory { get; set; }
    public TimeSpan ConversationTtl { get; set; } = TimeSpan.FromHours(1);
    public int MaxCachedConversations { get; set; } = 1024;
}

public sealed class AutoRoutingDownloadOptions
{
    public bool Enabled { get; set; } = true;
    public string ReleaseChannel { get; set; } = "stable";
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(5);
    public string? GitHubRepository { get; set; }
    public string? CacheDirectory { get; set; }
}

public sealed class AutoRoutingConfigurationFile
{
    public AutoRoutingCommonOptions AutoRouting { get; set; } = new();
    public AutoRoutingComplexityRoutingOptions ComplexityRouting { get; set; } = new();
    public AutoRoutingContentOptions ContentRouting { get; set; } = new();
}

public sealed class AutoRoutingCommonOptions
{
    public string VirtualModel { get; set; } = AutoRoutingConfiguration.DefaultVirtualModel;
    public AutoRoutingProviderOptions Providers { get; set; } = new();
    public AutoRoutingContextOptions Context { get; set; } = new();
    public string FallbackTier { get; set; } = "middle";
    public AutoRoutingStickinessOptions Stickiness { get; set; } = new();
}

public sealed class AutoRoutingComplexityRoutingOptions
{
    public bool? Enabled { get; set; }
    public AutoRoutingComplexityRouterModelOptions RouterModel { get; set; } = new();
    public AutoRoutingComplexityTargetsOptions Targets { get; set; } = new();
    public AutoRoutingComplexityThresholdOptions Thresholds { get; set; } = new();
    public AutoRoutingComplexityEscalationOptions Escalation { get; set; } = new();
    public AutoRoutingDownloadOptions Download { get; set; } = new();
    public bool UpdateModel { get; set; }
}

public sealed class ProxyServiceOptions
{
    public bool Managed { get; set; }
    public int AuthenticationCheckMinutes { get; set; } = 5;
}

public sealed class TlsOptions
{
    public bool Enabled { get; set; }
    public bool TrustDeveloperCertificate { get; set; }
    public string? CertificatePath { get; set; }
    public string? CertificateKeyPath { get; set; }
    public string? CertificatePassword { get; set; }
    public string? CertificateThumbprint { get; set; }
    public string[] CertificateSubjectAlternativeNames { get; set; } = [];
    public string CertificateStore { get; set; } = "My";
    public string CertificateStoreLocation { get; set; } = "CurrentUser";
}

public sealed class CopilotOptions
{
    public string? CliPath { get; set; }
    public string[] CliArgs { get; set; } = Array.Empty<string>();
    public string? CliUrl { get; set; }
    public int? Port { get; set; }
    public bool UseStdio { get; set; }
    public bool AutoStart { get; set; } = true;
    public bool AutoRestart { get; set; } = true;
    public bool NativeHistory { get; set; } = true;
    public string? Cwd { get; set; }
    public string? HomeDirectory { get; set; }
    public string? LogLevel { get; set; }
    public string? GithubHost { get; set; }
    public string? GithubToken { get; set; }
    public bool? UseLoggedInUser { get; set; }
    public IReadOnlyDictionary<string, string> Environment { get; set; } = new Dictionary<string, string>();

    public static IReadOnlyDictionary<string, string> ParseEnvironment(IEnumerable<string> entries)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var idx = entry.IndexOf('=');
            if (idx <= 0)
            {
                continue;
            }

            var key = entry.Substring(0, idx).Trim();
            var value = entry.Substring(idx + 1).Trim();
            if (key.Length == 0)
            {
                continue;
            }

            dict[key] = value;
        }

        return dict;
    }
}

public sealed class GitHubEnterpriseServerOptions
{
    public string? Host { get; set; }
    public string? Token { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Host) &&
        !string.IsNullOrWhiteSpace(Token);

    public bool IsPartiallyConfigured =>
        !string.IsNullOrWhiteSpace(Host) ^
        !string.IsNullOrWhiteSpace(Token);
}

public static class LogLevelParser
{
    public static LogLevel Parse(string value)
    {
        if (Enum.TryParse<LogLevel>(value, true, out var parsed))
        {
            return parsed;
        }

        return LogLevel.Information;
    }
}

public sealed class CustomProviderOptions
{
    public string? Type { get; set; }              // "openai", "azure"
    public string? WireApi { get; set; }           // "chat-completions" | "responses"
    public string? BaseUrl { get; set; }
    public string? ApiKey { get; set; }
    public string? BearerToken { get; set; }
    public string? AzureApiVersion { get; set; }
    public IReadOnlyDictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Type);
}

public sealed class AzureFoundryOptions
{
    public string? Endpoint { get; set; }
    public string? ApiKey { get; set; }
    public string ApiVersion { get; set; } = "2024-10-21";
    public string[] Deployments { get; set; } = Array.Empty<string>();

    public bool IsEnabled =>
        !string.IsNullOrWhiteSpace(Endpoint) &&
        !string.IsNullOrWhiteSpace(ApiKey) &&
        Deployments.Length > 0;
}
