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

public enum AutoRoutingTier
{
    Low,
    Middle,
    High
}

public sealed record AutoRoutingConfiguredTarget(
    AutoRoutingTier Tier,
    AutoRoutingProvider Provider,
    string Model,
    int? ContextWindowTokens);

public sealed record AutoRoutingPolicy(
    string VirtualModel,
    IReadOnlyList<AutoRoutingConfiguredTarget> Targets,
    AutoRoutingTier FallbackTier)
{
    public bool IsEnabled => Targets.Select(target => $"{target.Provider}:{target.Model}")
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Count() > 1;

    public bool UsesCopilot => Targets.Any(target => target.Provider == AutoRoutingProvider.Copilot);

    public bool UsesCustom => Targets.Any(target => target.Provider == AutoRoutingProvider.Custom);

    public AutoRoutingConfiguredTarget? FindTarget(AutoRoutingTier tier) =>
        Targets.FirstOrDefault(target => target.Tier == tier);
}

public static class AutoRoutingConfiguration
{
    public const string CopilotAutoModel = "auto";
    public const string DefaultVirtualModel = "router";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static AutoRoutingOptions Load(
        string? configurationPath,
        string? baseDirectory = null)
    {
        var options = new AutoRoutingOptions();
        if (!string.IsNullOrWhiteSpace(configurationPath))
        {
            var fullPath = PlatformPath.GetFullPath(configurationPath);
            if (!File.Exists(fullPath))
            {
                throw new ArgumentException($"Auto-routing configuration file '{fullPath}' was not found.", nameof(configurationPath));
            }

            using var stream = File.OpenRead(fullPath);
            options = JsonSerializer.Deserialize<AutoRoutingOptions>(stream, JsonOptions)
                ?? throw new ArgumentException($"Auto-routing configuration file '{fullPath}' is empty.", nameof(configurationPath));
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
        AddTarget(targets, AutoRoutingTier.Low, options.Targets.Low);
        AddTarget(targets, AutoRoutingTier.Middle, options.Targets.Middle);
        AddTarget(targets, AutoRoutingTier.High, options.Targets.High);

        var fallbackTier = ParseTier(options.FallbackTier, nameof(options.FallbackTier));
        var fallback = targets.FirstOrDefault(target => target.Tier == fallbackTier);
        if (fallback == null)
        {
            fallbackTier = targets.FirstOrDefault(target => target.Tier == AutoRoutingTier.Middle)?.Tier
                ?? targets.FirstOrDefault(target => target.Tier == AutoRoutingTier.High)?.Tier
                ?? targets.FirstOrDefault()?.Tier
                ?? AutoRoutingTier.Middle;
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

    public static AutoRoutingTier ParseTier(string value, string parameterName)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "low" => AutoRoutingTier.Low,
            "middle" => AutoRoutingTier.Middle,
            "high" => AutoRoutingTier.High,
            _ => throw new ArgumentException("Auto-routing tier must be low, middle, or high.", parameterName)
        };
    }

    public static void Validate(AutoRoutingOptions options)
    {
        var policy = BuildPolicy(options);
        if (options.Thresholds.LowToMiddle < 0 || options.Thresholds.LowToMiddle > 1 ||
            options.Thresholds.MiddleToHigh < 0 || options.Thresholds.MiddleToHigh > 1)
        {
            throw new ArgumentException("Auto-routing thresholds must be between zero and one.", nameof(options));
        }

        if (options.Thresholds.LowToMiddle > options.Thresholds.MiddleToHigh)
        {
            throw new ArgumentException(
                "The low-to-middle auto-routing threshold cannot exceed the middle-to-high threshold.",
                nameof(options));
        }

        if (options.RouterModel.MaxSequenceLength < 2)
        {
            throw new ArgumentException("Auto-routing MaxSequenceLength must be at least two.", nameof(options));
        }

        if (options.RouterModel.IntraOpThreads < 1)
        {
            throw new ArgumentException("Auto-routing IntraOpThreads must be positive.", nameof(options));
        }

        if (options.Escalation.MaxLowTurns < 0 || options.Escalation.MaxMiddleTurns < 0)
        {
            throw new ArgumentException("Auto-routing escalation turn limits cannot be negative.", nameof(options));
        }

        if (options.Escalation.ConversationTtl <= TimeSpan.Zero || options.Escalation.MaxCachedConversations <= 0)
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

        if (policy.IsEnabled && policy.UsesCustom && string.IsNullOrWhiteSpace(options.Providers.Custom.BaseUrl))
        {
            throw new ArgumentException("Custom auto-routing targets require --custom-provider-base-url or a configured Custom Provider base URL.", nameof(options));
        }
    }

    public static void Initialize(string path, AutoRoutingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var fullPath = PlatformPath.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(fullPath))
        {
            throw new InvalidOperationException($"Auto-routing configuration file '{fullPath}' already exists.");
        }

        var json = JsonSerializer.Serialize(options, new JsonSerializerOptions(JsonOptions)
        {
            WriteIndented = true
        });
        File.WriteAllText(fullPath, json + Environment.NewLine);
        SetOwnerOnlyPermissions(fullPath);
        options.ConfigurationPath = fullPath;
        Console.Error.WriteLine($"Created auto-routing configuration at '{fullPath}'.");
    }

    private static void AddTarget(
        List<AutoRoutingConfiguredTarget> targets,
        AutoRoutingTier tier,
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
        options.RouterModel.ModelPath = ResolvePath(options.RouterModel.ModelPath, baseDirectory);
        options.RouterModel.VocabPath = ResolvePath(options.RouterModel.VocabPath, baseDirectory);
        options.RouterModel.MetadataPath = ResolvePath(options.RouterModel.MetadataPath, baseDirectory);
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
