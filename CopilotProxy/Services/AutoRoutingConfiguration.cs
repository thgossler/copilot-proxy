// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace CopilotProxy.Services;

public enum AutoRoutingProvider
{
    Copilot,
    Custom
}

public enum AutoRoutingComplexityTier
{
    Low,
    Middle,
    High
}

public sealed record AutoRoutingConfiguredTarget(
    AutoRoutingComplexityTier? Tier,
    AutoRoutingProvider Provider,
    string Model,
    int? ContextWindowTokens);

public sealed record AutoRoutingPolicy(
    string VirtualModel,
    IReadOnlyList<AutoRoutingConfiguredTarget> ComplexityTargets,
    AutoRoutingComplexityTier FallbackTier)
{
    public bool HasDistinctComplexityTargets => ComplexityTargets.Select(target => $"{target.Provider}:{target.Model}")
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Count() > 1;

    public bool IsComplexityEnabled => HasDistinctComplexityTargets;

    public bool HasFallbackTarget => ComplexityTargets.Any(target => target.Tier == FallbackTier);

    public bool UsesComplexityCopilot => ComplexityTargets.Any(target => target.Provider == AutoRoutingProvider.Copilot);

    public bool UsesComplexityCustom => ComplexityTargets.Any(target => target.Provider == AutoRoutingProvider.Custom);

    public AutoRoutingConfiguredTarget? FindComplexityTarget(AutoRoutingComplexityTier tier) =>
        ComplexityTargets.FirstOrDefault(target => target.Tier == tier);
}

public static class AutoRoutingConfiguration
{
    public const string CopilotAutoModel = "auto";
    public const string DefaultVirtualModel = "router";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public static AutoRoutingOptions Load(
        string? configurationPath,
        string? baseDirectory = null)
    {
        var options = new AutoRoutingOptions();
        if (!string.IsNullOrWhiteSpace(configurationPath))
        {
            var fullPath = PlatformPath.GetFullPath(configurationPath);
            EnsureJsoncExtension(fullPath, nameof(configurationPath));
            if (!File.Exists(fullPath))
            {
                throw new ArgumentException($"Auto-routing configuration file '{fullPath}' was not found.", nameof(configurationPath));
            }

            using var stream = File.OpenRead(fullPath);
            var configuration = JsonSerializer.Deserialize<AutoRoutingConfigurationFile>(stream, JsonOptions)
                ?? throw new ArgumentException($"Auto-routing configuration file '{fullPath}' is empty.", nameof(configurationPath));
            options = new AutoRoutingOptions
            {
                VirtualModel = configuration.AutoRouting.VirtualModel,
                Providers = configuration.AutoRouting.Providers,
                Context = configuration.AutoRouting.Context,
                FallbackTier = configuration.AutoRouting.FallbackTier,
                Stickiness = configuration.AutoRouting.Stickiness,
                Complexity = new AutoRoutingComplexityOptions
                {
                    Enabled = configuration.ComplexityRouting.Enabled
                },
                ComplexityRouterModel = configuration.ComplexityRouting.RouterModel,
                ComplexityTargets = configuration.ComplexityRouting.Targets,
                ComplexityThresholds = configuration.ComplexityRouting.Thresholds,
                ComplexityEscalation = configuration.ComplexityRouting.Escalation,
                ComplexityDownload = configuration.ComplexityRouting.Download,
                UpdateComplexityRouterModel = configuration.ComplexityRouting.UpdateModel,
                Content = configuration.ContentRouting
            };
            options.ConfigurationPath = fullPath;
            ResolveRelativePaths(options, Path.GetDirectoryName(fullPath) ?? AppContext.BaseDirectory);
        }

        var root = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        ResolveRelativePaths(options, root);
        return options;
    }

    public static AutoRoutingPolicy BuildPolicy(AutoRoutingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var virtualModel = string.IsNullOrWhiteSpace(options.VirtualModel)
            ? DefaultVirtualModel
            : options.VirtualModel.Trim();
        if (string.Equals(virtualModel, CopilotAutoModel, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "The proxy auto-routing virtual model cannot be named 'auto' because that model name is reserved for the Copilot SDK.",
                nameof(options));
        }

        var targets = new List<AutoRoutingConfiguredTarget>(3);
        AddTarget(targets, AutoRoutingComplexityTier.Low, options.ComplexityTargets.Low);
        AddTarget(targets, AutoRoutingComplexityTier.Middle, options.ComplexityTargets.Middle);
        AddTarget(targets, AutoRoutingComplexityTier.High, options.ComplexityTargets.High);

        var fallbackTier = ParseTier(options.FallbackTier, nameof(options.FallbackTier));
        var fallback = targets.FirstOrDefault(target => target.Tier == fallbackTier);
        if (fallback == null)
        {
            fallbackTier = targets.FirstOrDefault(target => target.Tier == AutoRoutingComplexityTier.Middle)?.Tier
                ?? targets.FirstOrDefault(target => target.Tier == AutoRoutingComplexityTier.High)?.Tier
                ?? targets.FirstOrDefault()?.Tier
                ?? AutoRoutingComplexityTier.Middle;
        }

        return new AutoRoutingPolicy(virtualModel, targets, fallbackTier);
    }

    public static AutoRoutingTarget ParseTarget(string value, string parameterName)
    {
        var separator = value.IndexOf(':', StringComparison.Ordinal);
        if (separator <= 0 || separator == value.Length - 1)
        {
            throw new ArgumentException(
                $"Auto-routing target '{value}' must use the form copilot:<model> or custom:<model>.",
                parameterName);
        }

        var provider = value[..separator].Trim().ToLowerInvariant();
        var model = value[(separator + 1)..].Trim();
        if (provider is not ("copilot" or "custom") || string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException(
                $"Auto-routing target '{value}' must use the form copilot:<model> or custom:<model>.",
                parameterName);
        }

        return new AutoRoutingTarget { Provider = provider, Model = model };
    }

    public static bool UsesCopilotProvider(AutoRoutingOptions options)
    {
        var policy = BuildPolicy(options);
        return options.ComplexityRoutingEnabled && policy.UsesComplexityCopilot ||
            options.ContentRoutingEnabled &&
            (policy.FindComplexityTarget(policy.FallbackTier)?.Provider == AutoRoutingProvider.Copilot ||
             options.Content.Routes.Any(route => RouteUsesProvider(route, "copilot")));
    }

    public static bool UsesCustomProvider(AutoRoutingOptions options)
    {
        var policy = BuildPolicy(options);
        return options.ComplexityRoutingEnabled && policy.UsesComplexityCustom ||
            options.ContentRoutingEnabled &&
            (policy.FindComplexityTarget(policy.FallbackTier)?.Provider == AutoRoutingProvider.Custom ||
             options.Content.Routes.Any(route => RouteUsesProvider(route, "custom")));
    }

    public static bool HasUsableConfiguration(AutoRoutingOptions options)
    {
        var policy = BuildPolicy(options);
        return options.ComplexityRoutingEnabled && policy.HasDistinctComplexityTargets ||
            options.ContentRoutingEnabled && policy.HasFallbackTarget && options.Content.Routes.Count > 0;
    }

    public static IReadOnlyList<AutoRoutingConfiguredTarget> GetConfiguredTargets(AutoRoutingOptions options)
    {
        var policy = BuildPolicy(options);
        var targets = new List<AutoRoutingConfiguredTarget>();
        if (options.ComplexityRoutingEnabled)
        {
            targets.AddRange(policy.ComplexityTargets);
        }
        if (options.ContentRoutingEnabled)
        {
            var fallback = policy.FindComplexityTarget(policy.FallbackTier);
            if (fallback != null)
            {
                targets.Add(fallback);
            }
            foreach (var route in options.Content.Routes)
            {
                var parsed = ParseTarget(route.Target, $"content route '{route.Name}'");
                targets.Add(new AutoRoutingConfiguredTarget(
                    null,
                    parsed.Provider.Equals("custom", StringComparison.OrdinalIgnoreCase)
                        ? AutoRoutingProvider.Custom
                        : AutoRoutingProvider.Copilot,
                    parsed.Model,
                    route.ContextWindowTokens));
            }
        }
        return targets
            .GroupBy(target => (target.Provider, target.Model), new TargetIdentityComparer())
            .Select(group => group.First())
            .ToArray();
    }

    private sealed class TargetIdentityComparer : IEqualityComparer<(AutoRoutingProvider Provider, string Model)>
    {
        public bool Equals((AutoRoutingProvider Provider, string Model) x, (AutoRoutingProvider Provider, string Model) y) =>
            x.Provider == y.Provider && string.Equals(x.Model, y.Model, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((AutoRoutingProvider Provider, string Model) value) =>
            HashCode.Combine(value.Provider, value.Model.ToLowerInvariant());
    }

    private static bool RouteUsesProvider(AutoRoutingContentRouteOptions route, string provider)
    {
        try
        {
            return string.Equals(ParseTarget(route.Target, nameof(route)).Provider, provider, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static AutoRoutingComplexityTier ParseTier(string value, string parameterName)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "low" => AutoRoutingComplexityTier.Low,
            "middle" => AutoRoutingComplexityTier.Middle,
            "high" => AutoRoutingComplexityTier.High,
            _ => throw new ArgumentException("Auto-routing tier must be low, middle, or high.", parameterName)
        };
    }

    public static void Validate(AutoRoutingOptions options)
    {
        var policy = BuildPolicy(options);
        if (options.ComplexityThresholds.LowToMiddle < 0 || options.ComplexityThresholds.LowToMiddle > 1 ||
            options.ComplexityThresholds.MiddleToHigh < 0 || options.ComplexityThresholds.MiddleToHigh > 1)
        {
            throw new ArgumentException("Auto-routing thresholds must be between zero and one.", nameof(options));
        }

        if (options.ComplexityThresholds.LowToMiddle > options.ComplexityThresholds.MiddleToHigh)
        {
            throw new ArgumentException(
                "The low-to-middle auto-routing threshold cannot exceed the middle-to-high threshold.",
                nameof(options));
        }

        if (options.ComplexityRouterModel.MaxSequenceLength < 2)
        {
            throw new ArgumentException("Auto-routing MaxSequenceLength must be at least two.", nameof(options));
        }

        if (options.ComplexityRouterModel.IntraOpThreads < 1)
        {
            throw new ArgumentException("Auto-routing IntraOpThreads must be positive.", nameof(options));
        }

        if (options.ComplexityEscalation.MaxLowTurns < 0 || options.ComplexityEscalation.MaxMiddleTurns < 0)
        {
            throw new ArgumentException("Auto-routing escalation turn limits cannot be negative.", nameof(options));
        }

        if (options.Stickiness.ConversationTtl <= TimeSpan.Zero || options.Stickiness.MaxCachedConversations <= 0)
        {
            throw new ArgumentException("Auto-routing sticky-session limits must be positive.", nameof(options));
        }

        if (options.Context.DefaultOutputReserveTokens < 0)
        {
            throw new ArgumentException("Auto-routing output reserve cannot be negative.", nameof(options));
        }
        if (options.Context.TokenSafetyMarginPercent is < 0 or > 100)
        {
            throw new ArgumentException("Auto-routing token safety margin must be between zero and 100 percent.", nameof(options));
        }
        if (!string.Equals(options.Context.OverflowBehavior, "promote", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(options.Context.OverflowBehavior, "error", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Auto-routing context overflow behavior must be 'promote' or 'error'.", nameof(options));
        }

        if (options.RoutingEnabled && UsesCustomProvider(options) && string.IsNullOrWhiteSpace(options.Providers.Custom.BaseUrl))
        {
            throw new ArgumentException("Custom auto-routing targets require --custom-provider-base-url or a configured Custom Provider base URL.", nameof(options));
        }

        if (options.Content.Enabled)
        {
            ValidateContentRouting(options, policy);
        }
    }

    public static void Initialize(string path, AutoRoutingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var fullPath = PlatformPath.GetFullPath(path);
        EnsureJsoncExtension(fullPath, nameof(path));
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(fullPath))
        {
            throw new InvalidOperationException($"Auto-routing configuration file '{fullPath}' already exists.");
        }

        var configuration = new AutoRoutingConfigurationFile
        {
            AutoRouting = new AutoRoutingCommonOptions
            {
                VirtualModel = options.VirtualModel,
                Providers = options.Providers,
                Context = options.Context,
                FallbackTier = options.FallbackTier,
                Stickiness = options.Stickiness
            },
            ComplexityRouting = new AutoRoutingComplexityRoutingOptions
            {
                Enabled = options.Complexity.Enabled,
                RouterModel = options.ComplexityRouterModel,
                Targets = options.ComplexityTargets,
                Thresholds = options.ComplexityThresholds,
                Escalation = options.ComplexityEscalation,
                Download = options.ComplexityDownload,
                UpdateModel = options.UpdateComplexityRouterModel
            },
            ContentRouting = options.Content
        };
        var json = JsonSerializer.Serialize(configuration, new JsonSerializerOptions(JsonOptions)
        {
            WriteIndented = true
        });
        File.WriteAllText(fullPath, AddGeneratedComments(json) + Environment.NewLine);
        SetOwnerOnlyPermissions(fullPath);
        options.ConfigurationPath = fullPath;
        Console.Error.WriteLine($"Created auto-routing configuration at '{fullPath}'.");
    }

    private static void EnsureJsoncExtension(string path, string parameterName)
    {
        if (!string.Equals(Path.GetExtension(path), ".jsonc", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Auto-routing configuration files must use the .jsonc extension.", parameterName);
        }
    }

    private static string AddGeneratedComments(string json)
    {
        return "// Copilot Proxy auto-routing configuration (JSON with comments).\n" +
            "// CLI values override this file. Keep provider credentials in environment variables.\n" +
            json
                .Replace("\n  \"autoRouting\":", "\n  // Shared virtual model, providers, context enforcement, fallback, and stickiness.\n  \"autoRouting\":", StringComparison.Ordinal)
                .Replace("\n  \"complexityRouting\":", "\n  // RouteLLM complexity tiers, thresholds, escalation, model, and downloads.\n  \"complexityRouting\":", StringComparison.Ordinal)
                .Replace("\n  \"contentRouting\":", "\n  // Exact path, MCP server, keyword, and local embedding routes.\n  \"contentRouting\":", StringComparison.Ordinal)
                .Replace("\n    \"fallbackTier\":", "\n    // Used when content routing misses/fails, and as the complexity inference fallback.\n    \"fallbackTier\":", StringComparison.Ordinal)
                .Replace("\n    \"download\":", "\n    // Downloads missing model assets; updateModel remains separate and opt-in.\n    \"download\":", StringComparison.Ordinal)
                .Replace("\n    \"updateModel\":", "\n    // false means use existing/downloaded assets without checking for a newer release.\n    \"updateModel\":", StringComparison.Ordinal)
                .Replace("\n    \"routes\":", "\n    // Highest similarity wins only when its threshold and ambiguity margin are satisfied.\n    \"routes\":", StringComparison.Ordinal);
    }

    private static void ValidateContentRouting(AutoRoutingOptions options, AutoRoutingPolicy policy)
    {
        if (!policy.HasFallbackTarget)
        {
            throw new ArgumentException("Content routing requires FallbackTier to resolve to a configured target.", nameof(options));
        }
        if (options.Content.EmbeddingModel.MaxSequenceLength < 2)
        {
            throw new ArgumentException("Content router MaxSequenceLength must be at least two.", nameof(options));
        }
        if (options.Content.EmbeddingModel.IntraOpThreads < 1)
        {
            throw new ArgumentException("Content router IntraOpThreads must be positive.", nameof(options));
        }
        if (options.Content.Input.RecentUserMessages < 1 || options.Content.Input.MaxCharacters < 1)
        {
            throw new ArgumentException("Content router input limits must be positive.", nameof(options));
        }
        if (options.Content.MinMatchMargin < 0)
        {
            throw new ArgumentException("Content router minimum match margin cannot be negative.", nameof(options));
        }
        if (!string.Equals(options.Content.NoMatchBehavior, "fallback", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Content router no-match behavior must be 'fallback'.", nameof(options));
        }
        if (options.Content.Routes.Count == 0)
        {
            throw new ArgumentException("Enabled content routing requires at least one path, MCP server, keyword, or semantic route.", nameof(options));
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mcpServers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var route in options.Content.Routes)
        {
            if (string.IsNullOrWhiteSpace(route.Name) || !names.Add(route.Name.Trim()))
            {
                throw new ArgumentException("Content route names must be non-empty and unique.", nameof(options));
            }
            _ = ParseTarget(route.Target, $"content route '{route.Name}'");
            if (route.ContextWindowTokens is <= 0)
            {
                throw new ArgumentException($"Content route '{route.Name}' context window must be positive.", nameof(options));
            }
            if (route.Examples.Length == 0 &&
                route.Keywords.Length == 0 &&
                route.Paths.Length == 0 &&
                route.McpServers.Length == 0)
            {
                throw new ArgumentException($"Content route '{route.Name}' requires paths, MCP servers, keywords, or semantic examples.", nameof(options));
            }
            if (route.McpServers.Any(string.IsNullOrWhiteSpace))
            {
                throw new ArgumentException($"Content route '{route.Name}' MCP server names must be non-empty.", nameof(options));
            }
            if (route.McpServers.Any(server => server.Contains("__", StringComparison.Ordinal)))
            {
                throw new ArgumentException($"Content route '{route.Name}' MCP server names cannot contain '__'.", nameof(options));
            }
            var normalizedMcpServers = route.McpServers.Select(server => server.Trim()).ToArray();
            if (normalizedMcpServers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != route.McpServers.Length)
            {
                throw new ArgumentException($"Content route '{route.Name}' MCP server names must be unique.", nameof(options));
            }
            foreach (var server in normalizedMcpServers)
            {
                if (!mcpServers.Add(server))
                {
                    throw new ArgumentException($"Content route MCP server '{server}' cannot be assigned to multiple routes.", nameof(options));
                }
            }
            if (route.Paths.Any(string.IsNullOrWhiteSpace))
            {
                throw new ArgumentException($"Content route '{route.Name}' paths must be non-empty.", nameof(options));
            }
            var normalizedPaths = route.Paths.Select(ContentPathMatcher.Normalize).ToArray();
            if (normalizedPaths.Any(string.IsNullOrEmpty))
            {
                throw new ArgumentException($"Content route '{route.Name}' paths must resolve to non-empty normalized paths.", nameof(options));
            }
            if (normalizedPaths.Distinct(StringComparer.Ordinal).Count() != route.Paths.Length)
            {
                throw new ArgumentException($"Content route '{route.Name}' paths must be unique after separator normalization.", nameof(options));
            }
            if (route.Threshold < -1 || route.Threshold > 1)
            {
                throw new ArgumentException($"Content route '{route.Name}' threshold must be between -1 and 1.", nameof(options));
            }
            if (route.Examples.Length > 0 &&
                (route.Examples.Length < 2 || route.Examples.Any(string.IsNullOrWhiteSpace)))
            {
                throw new ArgumentException($"Content route '{route.Name}' requires at least two non-empty examples.", nameof(options));
            }
            var examples = route.Examples.Select(example => example.Trim()).ToArray();
            if (examples.Distinct(StringComparer.OrdinalIgnoreCase).Count() != route.Examples.Length)
            {
                throw new ArgumentException($"Content route '{route.Name}' examples must be unique.", nameof(options));
            }

            if (route.MaxEditDistance < 0)
            {
                throw new ArgumentException($"Content route '{route.Name}' MaxEditDistance cannot be negative.", nameof(options));
            }
            if (route.Keywords.Any(keyword => string.IsNullOrWhiteSpace(keyword.Phrase)))
            {
                throw new ArgumentException($"Content route '{route.Name}' keyword phrases must be non-empty.", nameof(options));
            }
            var keywords = route.Keywords.Select(keyword => keyword.Phrase.Trim()).ToArray();
            if (keywords.Distinct(StringComparer.OrdinalIgnoreCase).Count() != route.Keywords.Length)
            {
                throw new ArgumentException($"Content route '{route.Name}' keyword phrases must be unique.", nameof(options));
            }
            foreach (var keyword in route.Keywords)
            {
                if (keyword.MaxEditDistance < 0)
                {
                    throw new ArgumentException(
                        $"Content route '{route.Name}' keyword '{keyword.Phrase}' MaxEditDistance cannot be negative.",
                        nameof(options));
                }
            }
            if (route.Keywords.Length > 0 &&
                (route.MinKeywordMatches < 1 || route.MinKeywordMatches > route.Keywords.Length))
            {
                throw new ArgumentException(
                    $"Content route '{route.Name}' MinKeywordMatches must be between 1 and {route.Keywords.Length}.",
                    nameof(options));
            }
        }
    }

    private static void AddTarget(
        List<AutoRoutingConfiguredTarget> targets,
        AutoRoutingComplexityTier tier,
        AutoRoutingTarget? target)
    {
        if (target == null || string.IsNullOrWhiteSpace(target.Model) || string.IsNullOrWhiteSpace(target.Provider))
        {
            return;
        }

        var provider = target.Provider.Trim().ToLowerInvariant() switch
        {
            "copilot" => AutoRoutingProvider.Copilot,
            "custom" => AutoRoutingProvider.Custom,
            _ => throw new ArgumentException($"Auto-routing provider '{target.Provider}' is invalid.", nameof(target))
        };
        if (target.ContextWindowTokens is <= 0)
        {
            throw new ArgumentException("Auto-routing context window sizes must be positive.", nameof(target));
        }
        targets.Add(new AutoRoutingConfiguredTarget(tier, provider, target.Model.Trim(), target.ContextWindowTokens));
    }

    private static void ResolveRelativePaths(AutoRoutingOptions options, string baseDirectory)
    {
        options.ComplexityRouterModel.ModelPath = ResolvePath(options.ComplexityRouterModel.ModelPath, baseDirectory);
        options.ComplexityRouterModel.VocabPath = ResolvePath(options.ComplexityRouterModel.VocabPath, baseDirectory);
        options.ComplexityRouterModel.MetadataPath = ResolvePath(options.ComplexityRouterModel.MetadataPath, baseDirectory);
        options.Content.EmbeddingModel.ModelPath = ResolvePath(options.Content.EmbeddingModel.ModelPath, baseDirectory);
        options.Content.EmbeddingModel.TokenizerPath = ResolvePath(options.Content.EmbeddingModel.TokenizerPath, baseDirectory);
        options.Content.EmbeddingModel.MetadataPath = ResolvePath(options.Content.EmbeddingModel.MetadataPath, baseDirectory);
    }

    private static string? ResolvePath(string? path, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var expanded = path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : path;
        return Path.IsPathFullyQualified(expanded)
            ? Path.GetFullPath(expanded)
            : Path.GetFullPath(Path.Combine(baseDirectory, expanded));
    }

    private static void SetOwnerOnlyPermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var owner = WindowsIdentity.GetCurrent().User
                ?? throw new InvalidOperationException("The current Windows user SID could not be determined.");
            var security = new FileSecurity();
            security.SetOwner(owner);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                owner,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
