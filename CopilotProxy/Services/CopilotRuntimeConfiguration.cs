// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CopilotProxy.Services;

/// <summary>
/// Builds Copilot runtime/client settings from application options and isolates host-specific startup details.
/// </summary>
internal static class CopilotRuntimeConfiguration
{
    public static CopilotClientOptions BuildClientOptions(ProxyOptions options, ILogger logger)
    {
        ValidateConfiguration(options);
        var copilot = options.Copilot;
        var ghes = options.GitHubEnterpriseServer;
        var usesExternalRuntime = !string.IsNullOrWhiteSpace(copilot.CliUrl);
        if (usesExternalRuntime &&
            (!string.IsNullOrWhiteSpace(copilot.GithubHost) ||
             ghes.IsConfigured ||
             !string.IsNullOrWhiteSpace(copilot.HomeDirectory) ||
             copilot.Environment.Count > 0))
        {
            throw new ArgumentException(
                "GitHub host, GHES provider, Copilot home, and environment overrides require a managed Copilot runtime; configure them on the external runtime process.",
                nameof(options));
        }

        var clientOptions = new CopilotClientOptions
        {
            Mode = CopilotClientMode.CodingAgent,
            Runtime = BuildConnection(copilot, ghes: ghes),
            Observability = new ClientObservabilityOptions
            {
                Logger = logger,
                LogLevel = string.IsNullOrWhiteSpace(copilot.LogLevel)
                    ? null
                    : new CopilotLogLevel(copilot.LogLevel)
            }
        };

        if (!usesExternalRuntime)
        {
            clientOptions.GitHub = new ClientGitHubOptions
            {
                Token = ghes.IsConfigured ? null : copilot.GithubToken,
                UseLoggedInUser = ghes.IsConfigured ? false : copilot.UseLoggedInUser
            };
        }

        return clientOptions;
    }

    public static void ValidateConfiguration(ProxyOptions options)
    {
        var reservedGhesVariables = options.Copilot.Environment.Keys.FirstOrDefault(key =>
            key.Equals("COPILOT_PROVIDER_GHES_HOST", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("COPILOT_PROVIDER_GHES_TOKEN", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("COPILOT_OFFLINE", StringComparison.OrdinalIgnoreCase));
        if (reservedGhesVariables != null)
        {
            throw new ArgumentException(
                $"{reservedGhesVariables} is managed by the GitHub Enterprise Server options; use --copilot-ghes-host and --copilot-ghes-token instead of --copilot-env.",
                nameof(options));
        }

        if (options.AutoRouting.RoutingEnabled && options.Custom.IsConfigured)
        {
            if (AutoRoutingConfiguration.UsesCopilotProvider(options.AutoRouting))
            {
                throw new ArgumentException(
                    "Proxy auto-routing that contains Copilot targets cannot be combined with process-wide custom provider configuration.",
                    nameof(options));
            }
        }

        var ghes = options.GitHubEnterpriseServer;
        if (ghes.IsPartiallyConfigured)
        {
            throw new ArgumentException(
                "GitHub Enterprise Server mode requires both --copilot-ghes-host and --copilot-ghes-token (or their environment variables).",
                nameof(options));
        }

        if (!ghes.IsConfigured)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(options.Copilot.GithubHost) ||
            !string.IsNullOrWhiteSpace(options.Copilot.GithubToken) ||
            options.Custom.IsConfigured)
        {
            throw new ArgumentException(
                "GitHub Enterprise Server mode cannot be combined with GitHub Enterprise Cloud authentication or proxy-level custom provider configuration.",
                nameof(options));
        }
    }

    public static string ResolveHomeDirectory(CopilotOptions copilot)
    {
        if (!string.IsNullOrWhiteSpace(copilot.HomeDirectory))
        {
            return PlatformPath.GetFullPath(copilot.HomeDirectory);
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            throw new InvalidOperationException("The current operating system did not provide a user profile directory for Copilot Proxy state.");
        }

        return Path.Combine(userProfile, ".copilot-proxy", "copilot");
    }

    public static RuntimeConnection BuildConnection(
        CopilotOptions copilot,
        bool isWindows = false,
        GitHubEnterpriseServerOptions? ghes = null)
    {
        if (!string.IsNullOrWhiteSpace(copilot.CliUrl))
        {
            var endpoint = ParseRuntimeEndpoint(copilot.CliUrl);
            return RuntimeConnection.ForTcp(endpoint.Host, endpoint.Port);
        }

        isWindows = isWindows || OperatingSystem.IsWindows();
        var cliPath = string.IsNullOrWhiteSpace(copilot.CliPath)
            ? null
            : PlatformPath.ResolveCommandPath(copilot.CliPath);
        var cliArgs = copilot.CliArgs;
        if (isWindows && !string.IsNullOrWhiteSpace(cliPath) &&
            (cliPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
             cliPath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            var commandShimArgs = new List<string> { "/d", "/c", cliPath };
            commandShimArgs.AddRange(copilot.CliArgs);
            cliPath = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            cliArgs = commandShimArgs.ToArray();
        }

        var workingDirectory = string.IsNullOrWhiteSpace(copilot.Cwd)
            ? null
            : PlatformPath.GetFullPath(copilot.Cwd);
        var environment = BuildEnvironment(copilot, ghes: ghes);
        var baseDirectory = ResolveHomeDirectory(copilot);

        return copilot.UseStdio
            ? RuntimeConnection.ForSpawnedStdio(
                path: cliPath,
                args: cliArgs,
                environment: environment,
                workingDirectory: workingDirectory,
                baseDirectory: baseDirectory)
            : RuntimeConnection.ForSpawnedTcp(
                copilot.Port ?? 0,
                path: cliPath,
                args: cliArgs,
                environment: environment,
                workingDirectory: workingDirectory,
                baseDirectory: baseDirectory);
    }

    public static IReadOnlyDictionary<string, string>? BuildEnvironment(
        CopilotOptions copilot,
        GitHubEnterpriseServerOptions? ghes = null)
    {
        return BuildEnvironment(copilot, null, ghes);
    }

    public static IReadOnlyDictionary<string, string>? BuildEnvironment(
        CopilotOptions copilot,
        IReadOnlyDictionary<string, string>? inheritedEnvironment,
        GitHubEnterpriseServerOptions? ghes = null)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (inheritedEnvironment == null)
        {
            foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
            {
                if (variable.Key is string key &&
                    variable.Value is string value &&
                    ShouldForwardEnvironmentVariable(key))
                {
                    environment[key] = value;
                }
            }
        }
        else
        {
            foreach (var (key, value) in inheritedEnvironment)
            {
                if (ShouldForwardEnvironmentVariable(key))
                {
                    environment[key] = value;
                }
            }
        }

        foreach (var (key, value) in copilot.Environment)
        {
            if (ShouldForwardEnvironmentVariable(key))
            {
                environment[key] = value;
            }
        }

        if (!string.IsNullOrWhiteSpace(copilot.GithubHost))
        {
            environment["COPILOT_GH_HOST"] = NormalizeGithubHost(copilot.GithubHost);
        }

        if (ghes?.IsConfigured == true)
        {
            environment["COPILOT_PROVIDER_GHES_HOST"] = NormalizeGithubHostUrl(ghes.Host!);
            environment["COPILOT_PROVIDER_GHES_TOKEN"] = ghes.Token!;
            environment["COPILOT_OFFLINE"] = "true";
        }

        return environment;
    }

    internal static bool ShouldForwardEnvironmentVariable(string key)
    {
        return !string.Equals(key, "COPILOT_HOME", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(key, "COPILOT_PROXY_ACCESS_KEY", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(key, "COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD", StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeGithubHostUrl(string value)
    {
        var trimmed = value.Trim();
        var candidate = trimmed.Contains("://", StringComparison.Ordinal)
            ? trimmed
            : $"https://{trimmed}";

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.PathAndQuery != "/" ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException("GitHub host must be a hostname or an HTTP(S) origin without a path.", nameof(value));
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }

    public static string NormalizeGithubHost(string value)
    {
        var uri = new Uri(NormalizeGithubHostUrl(value));
        return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
    }

    public static void EnforceAutoStartPolicy(CopilotClient client, bool autoStart)
    {
        if (!autoStart)
        {
            _ = client.Rpc;
        }
    }

    public static List<string> BuildAvailableTools(IReadOnlyList<ToolDefinition> tools, ToolChoice? toolChoice)
    {
        if (tools.Count == 0 || string.Equals(toolChoice?.Mode, "none", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var selectedFunction = toolChoice?.FunctionName;
        if (string.Equals(toolChoice?.Mode, "function", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(selectedFunction))
        {
            return [$"custom:{selectedFunction}"];
        }

        return ["custom:*"];
    }

    public static List<AIFunctionDeclaration> BuildClientToolDeclarations(
        IEnumerable<ToolDefinition> tools,
        bool skipPermission = true)
    {
        var declarations = new List<AIFunctionDeclaration>();
        foreach (var tool in tools)
        {
            var schema = tool.Parameters?.Clone() ?? JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new { }
            });
            declarations.Add(new ClientToolDeclaration(
                AIFunctionFactory.CreateDeclaration(
                    tool.Name,
                    tool.Description,
                    schema,
                    returnJsonSchema: null),
                skipPermission));
        }
        return declarations;
    }

#pragma warning disable MCPSDK001 // Named provider routing API.
    public static NamedProviderConfig? BuildProviderConfig(CustomProviderOptions custom)
    {
        if (!custom.IsConfigured) return null;
        var provider = new NamedProviderConfig
        {
            Name = "copilot-proxy-custom",
            Type = custom.Type
        };
        if (!string.IsNullOrWhiteSpace(custom.WireApi)) provider.WireApi = custom.WireApi;
        if (!string.IsNullOrWhiteSpace(custom.BaseUrl)) provider.BaseUrl = custom.BaseUrl;
        if (!string.IsNullOrWhiteSpace(custom.ApiKey)) provider.ApiKey = custom.ApiKey;
        if (!string.IsNullOrWhiteSpace(custom.BearerToken)) provider.BearerToken = custom.BearerToken;
        if (!string.IsNullOrWhiteSpace(custom.AzureApiVersion))
        {
            provider.Azure = new AzureOptions { ApiVersion = custom.AzureApiVersion };
        }
        if (custom.Headers.Count > 0)
        {
            provider.Headers = new Dictionary<string, string>(custom.Headers, StringComparer.OrdinalIgnoreCase);
        }
        return provider;
    }
#pragma warning restore MCPSDK001

    internal static (string Host, int Port) ParseRuntimeEndpoint(string value)
    {
        var candidate = value.Trim();
        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            candidate = $"tcp://{candidate}";
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "tcp" && uri.Scheme != "http" && uri.Scheme != "https") ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.Port < 1 ||
            !uri.PathAndQuery.Equals("/", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Copilot runtime URL must be a host and port, for example localhost:41000 or tcp://localhost:41000.",
                nameof(value));
        }

        return (uri.Host, uri.Port);
    }

    private sealed class ClientToolDeclaration : AIFunctionDeclaration
    {
        private readonly AIFunctionDeclaration _inner;
        private readonly IReadOnlyDictionary<string, object?> _additionalProperties;

        public ClientToolDeclaration(AIFunctionDeclaration declaration, bool skipPermission)
        {
            ArgumentNullException.ThrowIfNull(declaration);
            _inner = declaration;

            var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (declaration.AdditionalProperties != null)
            {
                foreach (var (key, value) in declaration.AdditionalProperties)
                {
                    properties[key] = value;
                }
            }
            if (skipPermission)
            {
                properties["skip_permission"] = true;
            }
            // Client tools such as apply_patch or bash share names with Copilot built-ins and must take precedence.
            properties["is_override"] = true;
            _additionalProperties = properties;
        }

        public override string Name => _inner.Name;
        public override string Description => _inner.Description ?? string.Empty;
        public override JsonElement JsonSchema => _inner.JsonSchema;
        public override JsonElement? ReturnJsonSchema => _inner.ReturnJsonSchema;
        public override IReadOnlyDictionary<string, object?> AdditionalProperties => _additionalProperties;
        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            _inner.GetService(serviceType, serviceKey);
    }
}
