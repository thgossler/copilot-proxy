// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.CommandLine;
using CopilotProxy.Services;

namespace CopilotProxy.Cli;

/// <summary>
/// Defines the command-line options and binds parsed values into <see cref="ProxyOptions"/>.
/// </summary>
internal sealed class ProxyCommandLineOptions
{
    public Option<string> Host { get; } = new("--host")
    {
        Description = "Host/interface to bind.",
        DefaultValueFactory = _ => "127.0.0.1"
    };

    public Option<int> Port { get; } = new("--port")
    {
        Description = "Port to listen on.",
        DefaultValueFactory = _ => 31415
    };

    public Option<string?> Model { get; } = new("--model")
    {
        Description = "Default model to use when none is specified."
    };

    public Option<string?> AccessKey { get; } = new("--access-key")
    {
        Description = "Optional shared access key required for all /v1 requests.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROXY_ACCESS_KEY")
    };

    public Option<bool> Https { get; } = new("--https")
    {
        Description = "Serve HTTPS instead of HTTP, using a configured or .NET developer certificate.",
        DefaultValueFactory = _ => false
    };

    public Option<bool> TlsTrustDeveloperCertificate { get; } = new("--tls-trust-dev-certificate")
    {
        Description = "Create and trust the standard .NET HTTPS developer certificate. Implies --https.",
        DefaultValueFactory = _ => false
    };

    public Option<string?> TlsCertificatePath { get; } = new("--tls-certificate-path")
    {
        Description = "PFX/P12 certificate or PEM certificate path. Implies --https."
    };

    public Option<string?> TlsCertificateKeyPath { get; } = new("--tls-certificate-key-path")
    {
        Description = "PEM private-key path when the certificate and key are separate."
    };

    public Option<string?> TlsCertificatePassword { get; } = new("--tls-certificate-password")
    {
        Description = "TLS certificate private-key password; prefer COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD")
    };

    public Option<string?> TlsCertificateThumbprint { get; } = new("--tls-certificate-thumbprint")
    {
        Description = "Certificate store thumbprint. Implies --https."
    };

    public Option<string[]> TlsCertificateSubjectAlternativeNames { get; } = new("--tls-certificate-san")
    {
        Description = "DNS name or IP address to add to a generated certificate. Repeatable.",
        AllowMultipleArgumentsPerToken = true
    };

    public Option<string> TlsCertificateStore { get; } = new("--tls-certificate-store")
    {
        Description = "Certificate store name used with --tls-certificate-thumbprint.",
        DefaultValueFactory = _ => "My"
    };

    public Option<string> TlsCertificateStoreLocation { get; } = new("--tls-certificate-store-location")
    {
        Description = "Certificate store location: CurrentUser or LocalMachine.",
        DefaultValueFactory = _ => "CurrentUser"
    };

    public Option<string> LogLevel { get; } = new("--log-level")
    {
        Description = "Minimum log level.",
        DefaultValueFactory = _ => "Warning",
        Recursive = true
    };

    public Option<string?> CliPath { get; } = new("--copilot-cli-path")
    {
        Description = "Path to the GitHub Copilot CLI executable."
    };

    public Option<string[]> CliArgs { get; } = new("--copilot-cli-args")
    {
        Description = "Arguments to pass to the Copilot CLI.",
        AllowMultipleArgumentsPerToken = true
    };

    public Option<string?> CliUrl { get; } = new("--copilot-cli-url")
    {
        Description = "Connect to an already running Copilot CLI server."
    };

    public Option<int?> CopilotPort { get; } = new("--copilot-port")
    {
        Description = "Port for the Copilot CLI server."
    };

    public Option<bool> UseStdio { get; } = new("--copilot-stdio")
    {
        Description = "Use stdio instead of TCP for the Copilot CLI server.",
        DefaultValueFactory = _ => false
    };

    public Option<bool> AutoStart { get; } = new("--copilot-auto-start")
    {
        Description = "Auto-start Copilot CLI if not running.",
        DefaultValueFactory = _ => true
    };

    public Option<bool> AutoRestart { get; } = new("--copilot-auto-restart")
    {
        Description = "Auto-restart Copilot CLI if it exits.",
        DefaultValueFactory = _ => true
    };

    public Option<bool> NativeHistory { get; } = new("--copilot-native-history")
    {
        Description = "Replay conversation history as native Copilot session turns instead of a flattened transcript.",
        DefaultValueFactory = _ => true
    };

    public Option<string?> Cwd { get; } = new("--copilot-cwd")
    {
        Description = "Working directory for the Copilot CLI process."
    };

    public Option<string?> HomeDirectory { get; } = new("--copilot-home")
    {
        Description = "Isolated Copilot data directory. Defaults to the user's .copilot-proxy/copilot directory."
    };

    public Option<string?> CopilotLogLevel { get; } = new("--copilot-log-level")
    {
        Description = "Copilot CLI log level override."
    };

    public Option<string?> GithubHost { get; } = new("--copilot-github-host")
    {
        Description = "GitHub Enterprise Cloud host for Copilot authentication (hostname or URL)."
    };

    public Option<string?> GithubToken { get; } = new("--copilot-github-token")
    {
        Description = "GitHub token override (otherwise uses logged-in user)."
    };

    public Option<bool?> UseLoggedInUser { get; } = new("--copilot-use-logged-in-user")
    {
        Description = "Force using the logged-in GitHub user (true/false)."
    };

    public Option<string?> GhesHost { get; } = new("--copilot-ghes-host")
    {
        Description = "GitHub Enterprise Server hostname or URL for the offline Copilot provider.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROVIDER_GHES_HOST")
    };

    public Option<string?> GhesToken { get; } = new("--copilot-ghes-token")
    {
        Description = "GitHub Enterprise Server personal access token; prefer COPILOT_PROVIDER_GHES_TOKEN.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROVIDER_GHES_TOKEN")
    };

    public Option<string[]> Environment { get; } = new("--copilot-env")
    {
        Description = "Additional environment variables for Copilot CLI, e.g. KEY=VALUE.",
        AllowMultipleArgumentsPerToken = true
    };

    public Option<string?> AzureEndpoint { get; } = new("--azure-foundry-endpoint")
    {
        Description = "Azure AI Foundry/OpenAI endpoint base URL for upstream fallback routing."
    };

    public Option<string?> AzureApiKey { get; } = new("--azure-foundry-api-key")
    {
        Description = "Azure AI Foundry API key used server-side for upstream requests."
    };

    public Option<string> AzureApiVersion { get; } = new("--azure-foundry-api-version")
    {
        Description = "Azure OpenAI API version used for deployment endpoints.",
        DefaultValueFactory = _ => "2024-10-21"
    };

    public Option<string[]> AzureDeployments { get; } = new("--azure-foundry-deployments")
    {
        Description = "Allowed Azure deployment names for fallback routing.",
        AllowMultipleArgumentsPerToken = true
    };

    public Option<string?> CustomType { get; } = new("--custom-provider-type")
    {
        Description = "Custom provider type (e.g. 'openai', 'azure')."
    };

    public Option<string?> CustomWireApi { get; } = new("--custom-provider-wire-api")
    {
        Description = "Custom provider wire API (e.g. 'chat-completions', 'responses')."
    };

    public Option<string?> CustomBaseUrl { get; } = new("--custom-provider-base-url")
    {
        Description = "Custom provider base URL.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROXY_CUSTOM_BASE_URL")
    };

    public Option<string?> CustomApiKey { get; } = new("--custom-provider-api-key")
    {
        Description = "Custom provider API key; prefer COPILOT_PROXY_CUSTOM_API_KEY.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROXY_CUSTOM_API_KEY")
    };

    public Option<string?> CustomBearerToken { get; } = new("--custom-provider-bearer-token")
    {
        Description = "Custom provider bearer token; prefer COPILOT_PROXY_CUSTOM_BEARER_TOKEN.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROXY_CUSTOM_BEARER_TOKEN")
    };

    public Option<string?> CustomAzureApiVersion { get; } = new("--custom-provider-azure-api-version")
    {
        Description = "Custom Azure-specific API version (when type is 'azure')."
    };

    public Option<string[]> CustomHeaders { get; } = new("--custom-provider-header")
    {
        Description = "Custom provider HTTP header, KEY=VALUE (repeatable).",
        AllowMultipleArgumentsPerToken = true
    };

    public Option<bool> AutoRoutingComplexity { get; } = new("--auto-routing-complexity")
    {
        Description = "Enable complexity auto-routing and the proxy-owned 'router' virtual model."
    };

    public Option<bool> AutoRoutingContent { get; } = new("--auto-routing-content")
    {
        Description = "Enable path, MCP server, keyword, and semantic content auto-routing."
    };

    public Option<bool> UpdateContentRouterModel { get; } = new("--update-content-router-model")
    {
        Description = "Check and update the managed content-router model bundle before startup."
    };

    public Option<string?> AutoRoutingVirtualModel { get; } = new("--auto-routing-virtual-model")
    {
        Description = "Proxy-owned routing model name. Cannot be 'auto'."
    };

    public Option<string?> AutoRoutingConfig { get; } = new("--auto-routing-config")
    {
        Description = "Path to an auto-routing JSONC configuration file.",
        Recursive = true
    };

    public Option<string?> AutoRoutingInit { get; } = new("--auto-routing-init")
    {
        Description = "Create an auto-routing JSONC template at FILE or ~/.copilot-proxy/auto-routing.jsonc by default, then continue startup.",
        Arity = ArgumentArity.ZeroOrOne
    };

    public Option<string?> AutoRoutingComplexityLow { get; } = new("--auto-routing-complexity-low")
    {
        Description = "Low complexity tier target in copilot:<model> or custom:<model> form."
    };

    public Option<string?> AutoRoutingComplexityMiddle { get; } = new("--auto-routing-complexity-middle")
    {
        Description = "Middle complexity tier target in copilot:<model> or custom:<model> form."
    };

    public Option<string?> AutoRoutingComplexityHigh { get; } = new("--auto-routing-complexity-high")
    {
        Description = "High complexity tier target in copilot:<model> or custom:<model> form."
    };

    public Option<double?> AutoRoutingComplexityLowToMiddleThreshold { get; } = new("--auto-routing-complexity-threshold-low-middle")
    {
        Description = "Complexity strong-model win-rate threshold for selecting the middle tier."
    };

    public Option<double?> AutoRoutingComplexityMiddleToHighThreshold { get; } = new("--auto-routing-complexity-threshold-middle-high")
    {
        Description = "Complexity strong-model win-rate threshold for selecting the high tier."
    };

    public Option<string?> AutoRoutingFallback { get; } = new("--auto-routing-fallback")
    {
        Description = "Fallback tier when router inference is unavailable: low, middle, or high."
    };

    public Option<int?> AutoRoutingComplexityLowContextTokens { get; } = new("--auto-routing-complexity-low-context-tokens")
    {
        Description = "Low complexity-tier total context window in tokens."
    };

    public Option<int?> AutoRoutingComplexityMiddleContextTokens { get; } = new("--auto-routing-complexity-middle-context-tokens")
    {
        Description = "Middle complexity-tier total context window in tokens."
    };

    public Option<int?> AutoRoutingComplexityHighContextTokens { get; } = new("--auto-routing-complexity-high-context-tokens")
    {
        Description = "High complexity-tier total context window in tokens."
    };

    public Option<string?> AutoRoutingContextOverflow { get; } = new("--auto-routing-context-overflow")
    {
        Description = "Context overflow behavior: promote or error."
    };

    public Option<int?> AutoRoutingOutputReserveTokens { get; } = new("--auto-routing-output-reserve-tokens")
    {
        Description = "Output-token reserve used for routing when max output is not specified."
    };

    public Option<string?> AutoRoutingComplexityModelPath { get; } = new("--auto-routing-complexity-model-path")
    {
        Description = "Path to the quantized ONNX complexity router model."
    };

    public Option<string?> AutoRoutingComplexityVocabPath { get; } = new("--auto-routing-complexity-vocab-path")
    {
        Description = "Path to the complexity router tokenizer JSON or SentencePiece model."
    };

    public Option<string?> AutoRoutingComplexityMetadataPath { get; } = new("--auto-routing-complexity-metadata-path")
    {
        Description = "Path to complexity router metadata JSON."
    };

    public Option<bool> UpdateComplexityRouterModel { get; } = new("--update-complexity-router-model")
    {
        Description = "Check and update the managed complexity router model bundle before startup."
    };

    public Option<bool> HelpAdvanced { get; } = new("--help-advanced")
    {
        Description = "Show all options, including advanced and infrequently used settings."
    };

    public IEnumerable<Option> All
    {
        get
        {
            ConfigureHelpNames();
            ConfigureRecursiveOptions();
            ConfigureAdvancedVisibility(showAdvanced: false);
            return
            [
        Host, Port, Model, AccessKey, Https, TlsTrustDeveloperCertificate,
        TlsCertificatePath, TlsCertificateKeyPath, TlsCertificatePassword,
        TlsCertificateThumbprint, TlsCertificateSubjectAlternativeNames,
        TlsCertificateStore, TlsCertificateStoreLocation,
        LogLevel,
        CliPath, CliArgs, CliUrl, CopilotPort,
        UseStdio, AutoStart, AutoRestart, NativeHistory, Cwd, HomeDirectory,
        CopilotLogLevel, GithubHost, GithubToken, UseLoggedInUser,
        GhesHost, GhesToken, Environment,
        AzureEndpoint, AzureApiKey, AzureApiVersion, AzureDeployments,
        CustomType, CustomWireApi, CustomBaseUrl, CustomApiKey, CustomBearerToken, CustomAzureApiVersion, CustomHeaders,
        AutoRoutingComplexity, AutoRoutingContent, UpdateContentRouterModel,
        AutoRoutingVirtualModel, AutoRoutingConfig, AutoRoutingInit,
        AutoRoutingComplexityLow, AutoRoutingComplexityMiddle, AutoRoutingComplexityHigh,
        AutoRoutingComplexityLowToMiddleThreshold, AutoRoutingComplexityMiddleToHighThreshold, AutoRoutingFallback,
        AutoRoutingComplexityLowContextTokens, AutoRoutingComplexityMiddleContextTokens, AutoRoutingComplexityHighContextTokens,
        AutoRoutingContextOverflow, AutoRoutingOutputReserveTokens,
                AutoRoutingComplexityModelPath, AutoRoutingComplexityVocabPath, AutoRoutingComplexityMetadataPath, UpdateComplexityRouterModel,
                HelpAdvanced
            ];
        }
    }

    public void ConfigureAdvancedVisibility(bool showAdvanced)
    {
        foreach (var option in Advanced)
        {
            option.Hidden = !showAdvanced;
        }
    }

    private void ConfigureRecursiveOptions()
    {
        foreach (var option in Recursive)
        {
            option.Recursive = true;
        }
    }

    private IEnumerable<Option> Recursive =>
    [
        Host, Port, Model, AccessKey, Https, TlsTrustDeveloperCertificate,
        TlsCertificatePath, TlsCertificateKeyPath, TlsCertificatePassword,
        TlsCertificateThumbprint, TlsCertificateSubjectAlternativeNames,
        TlsCertificateStore, TlsCertificateStoreLocation, LogLevel,
        CliPath, CliArgs, CliUrl, CopilotPort, UseStdio, AutoStart, AutoRestart,
        NativeHistory, Cwd, HomeDirectory, CopilotLogLevel, GithubHost, GithubToken,
        UseLoggedInUser, GhesHost, GhesToken, Environment,
        AzureEndpoint, AzureApiKey, AzureApiVersion, AzureDeployments,
        CustomType, CustomWireApi, CustomBaseUrl, CustomApiKey, CustomBearerToken,
        CustomAzureApiVersion, CustomHeaders,
        AutoRoutingComplexity, AutoRoutingContent, AutoRoutingVirtualModel,
        AutoRoutingConfig,
        AutoRoutingComplexityLow, AutoRoutingComplexityMiddle, AutoRoutingComplexityHigh,
        AutoRoutingComplexityLowToMiddleThreshold, AutoRoutingComplexityMiddleToHighThreshold,
        AutoRoutingFallback, AutoRoutingComplexityLowContextTokens,
        AutoRoutingComplexityMiddleContextTokens, AutoRoutingComplexityHighContextTokens,
        AutoRoutingContextOverflow, AutoRoutingOutputReserveTokens,
        AutoRoutingComplexityModelPath, AutoRoutingComplexityVocabPath,
        AutoRoutingComplexityMetadataPath
    ];

    private IEnumerable<Option> Advanced =>
    [
        LogLevel,
        CliPath, CliArgs, CliUrl, CopilotPort, UseStdio, AutoStart, AutoRestart, NativeHistory,
        Cwd, HomeDirectory, CopilotLogLevel, GithubHost, GithubToken, UseLoggedInUser,
        GhesHost, GhesToken, Environment,
        AzureEndpoint, AzureApiKey, AzureApiVersion, AzureDeployments,
        AutoRoutingContent, UpdateContentRouterModel,
        AutoRoutingComplexityLow, AutoRoutingComplexityMiddle, AutoRoutingComplexityHigh,
        AutoRoutingComplexityLowToMiddleThreshold, AutoRoutingComplexityMiddleToHighThreshold,
        AutoRoutingFallback,
        AutoRoutingComplexityLowContextTokens, AutoRoutingComplexityMiddleContextTokens,
        AutoRoutingComplexityHighContextTokens,
        AutoRoutingComplexityModelPath, AutoRoutingComplexityVocabPath,
        AutoRoutingComplexityMetadataPath, UpdateComplexityRouterModel
    ];

    private void ConfigureHelpNames()
    {
        SetHelpName(Host, "HOST");
        SetHelpName(Port, "PORT");
        SetHelpName(Model, "MODEL");
        SetHelpName(AccessKey, "KEY");
        SetHelpName(TlsCertificatePath, "FILE");
        SetHelpName(TlsCertificateKeyPath, "FILE");
        SetHelpName(TlsCertificatePassword, "SECRET");
        SetHelpName(TlsCertificateThumbprint, "THUMBPRINT");
        SetHelpName(TlsCertificateSubjectAlternativeNames, "HOST");
        SetHelpName(TlsCertificateStore, "NAME");
        SetHelpName(TlsCertificateStoreLocation, "LOCATION");
        SetHelpName(LogLevel, "LEVEL");
        SetHelpName(CliPath, "FILE");
        SetHelpName(CliArgs, "ARG");
        SetHelpName(CliUrl, "URL");
        SetHelpName(CopilotPort, "PORT");
        SetHelpName(Cwd, "PATH");
        SetHelpName(HomeDirectory, "PATH");
        SetHelpName(CopilotLogLevel, "LEVEL");
        SetHelpName(GithubHost, "HOST");
        SetHelpName(GithubToken, "TOKEN");
        SetHelpName(UseLoggedInUser, "BOOLEAN");
        SetHelpName(GhesHost, "HOST");
        SetHelpName(GhesToken, "TOKEN");
        SetHelpName(Environment, "KEY=VALUE");
        SetHelpName(AzureEndpoint, "URL");
        SetHelpName(AzureApiKey, "KEY");
        SetHelpName(AzureApiVersion, "VERSION");
        SetHelpName(AzureDeployments, "DEPLOYMENT");
        SetHelpName(CustomType, "TYPE");
        SetHelpName(CustomWireApi, "API");
        SetHelpName(CustomBaseUrl, "URL");
        SetHelpName(CustomApiKey, "KEY");
        SetHelpName(CustomBearerToken, "TOKEN");
        SetHelpName(CustomAzureApiVersion, "VERSION");
        SetHelpName(CustomHeaders, "KEY=VALUE");
        SetHelpName(AutoRoutingVirtualModel, "MODEL");
        SetHelpName(AutoRoutingConfig, "FILE");
        SetHelpName(AutoRoutingInit, "FILE");
        SetHelpName(AutoRoutingComplexityLow, "PROVIDER:MODEL");
        SetHelpName(AutoRoutingComplexityMiddle, "PROVIDER:MODEL");
        SetHelpName(AutoRoutingComplexityHigh, "PROVIDER:MODEL");
        SetHelpName(AutoRoutingComplexityLowToMiddleThreshold, "NUMBER");
        SetHelpName(AutoRoutingComplexityMiddleToHighThreshold, "NUMBER");
        SetHelpName(AutoRoutingFallback, "TIER");
        SetHelpName(AutoRoutingComplexityLowContextTokens, "NUMBER");
        SetHelpName(AutoRoutingComplexityMiddleContextTokens, "NUMBER");
        SetHelpName(AutoRoutingComplexityHighContextTokens, "NUMBER");
        SetHelpName(AutoRoutingContextOverflow, "MODE");
        SetHelpName(AutoRoutingOutputReserveTokens, "NUMBER");
        SetHelpName(AutoRoutingComplexityModelPath, "FILE");
        SetHelpName(AutoRoutingComplexityVocabPath, "FILE");
        SetHelpName(AutoRoutingComplexityMetadataPath, "FILE");
    }

    private static void SetHelpName(Option option, string helpName) =>
        option.HelpName = helpName;

    public ProxyOptions Bind(ParseResult parseResult)
    {
        var certificatePath = parseResult.GetValue(TlsCertificatePath);
        var certificateKeyPath = parseResult.GetValue(TlsCertificateKeyPath);
        var certificateThumbprint = parseResult.GetValue(TlsCertificateThumbprint);
        var certificateSubjectAlternativeNames = parseResult.GetValue(TlsCertificateSubjectAlternativeNames) ?? [];
        var trustDeveloperCertificate = parseResult.GetValue(TlsTrustDeveloperCertificate);
        var tlsEnabled = parseResult.GetValue(Https) ||
            trustDeveloperCertificate ||
            certificateSubjectAlternativeNames.Length > 0 ||
            !string.IsNullOrWhiteSpace(certificatePath) ||
            !string.IsNullOrWhiteSpace(certificateKeyPath) ||
            !string.IsNullOrWhiteSpace(certificateThumbprint);
        var autoRouting = BindAutoRouting(parseResult);
        var custom = new CustomProviderOptions
        {
            Type = parseResult.GetValue(CustomType),
            WireApi = parseResult.GetValue(CustomWireApi),
            BaseUrl = parseResult.GetValue(CustomBaseUrl),
            ApiKey = parseResult.GetValue(CustomApiKey),
            BearerToken = parseResult.GetValue(CustomBearerToken),
            AzureApiVersion = parseResult.GetValue(CustomAzureApiVersion),
            Headers = CopilotOptions.ParseEnvironment(parseResult.GetValue(CustomHeaders) ?? [])
        };
        if (autoRouting.RoutingEnabled &&
            AutoRoutingConfiguration.UsesCustomProvider(autoRouting))
        {
            if (!string.IsNullOrWhiteSpace(custom.Type) &&
                !string.Equals(custom.Type, "openai", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Custom auto-routing targets use an OpenAI-compatible endpoint; --custom-provider-type must be 'openai' or omitted.");
            }
            custom = new CustomProviderOptions();
        }

        return new ProxyOptions
        {
            Host = parseResult.GetValue(Host) ?? "127.0.0.1",
            Port = parseResult.GetValue(Port),
            DefaultModel = parseResult.GetValue(Model),
            AccessKey = parseResult.GetValue(AccessKey),
            LogLevel = parseResult.GetValue(LogLevel) ?? "Warning",
            Tls = new TlsOptions
            {
                Enabled = tlsEnabled,
                TrustDeveloperCertificate = trustDeveloperCertificate,
                CertificatePath = certificatePath,
                CertificateKeyPath = certificateKeyPath,
                CertificatePassword = parseResult.GetValue(TlsCertificatePassword),
                CertificateThumbprint = certificateThumbprint,
                CertificateSubjectAlternativeNames = certificateSubjectAlternativeNames,
                CertificateStore = parseResult.GetValue(TlsCertificateStore) ?? "My",
                CertificateStoreLocation = parseResult.GetValue(TlsCertificateStoreLocation) ?? "CurrentUser"
            },
            Copilot = new CopilotOptions
            {
                CliPath = parseResult.GetValue(CliPath),
                CliArgs = parseResult.GetValue(CliArgs) ?? [],
                CliUrl = parseResult.GetValue(CliUrl),
                Port = parseResult.GetValue(CopilotPort),
                UseStdio = parseResult.GetValue(UseStdio),
                AutoStart = parseResult.GetValue(AutoStart),
                AutoRestart = parseResult.GetValue(AutoRestart),
                NativeHistory = parseResult.GetValue(NativeHistory),
                Cwd = parseResult.GetValue(Cwd),
                HomeDirectory = parseResult.GetValue(HomeDirectory),
                LogLevel = parseResult.GetValue(CopilotLogLevel),
                GithubHost = parseResult.GetValue(GithubHost),
                GithubToken = parseResult.GetValue(GithubToken),
                UseLoggedInUser = parseResult.GetValue(UseLoggedInUser),
                Environment = CopilotOptions.ParseEnvironment(parseResult.GetValue(Environment) ?? [])
            },
            GitHubEnterpriseServer = new GitHubEnterpriseServerOptions
            {
                Host = parseResult.GetValue(GhesHost),
                Token = parseResult.GetValue(GhesToken)
            },
            AzureFoundry = new AzureFoundryOptions
            {
                Endpoint = parseResult.GetValue(AzureEndpoint),
                ApiKey = parseResult.GetValue(AzureApiKey),
                ApiVersion = parseResult.GetValue(AzureApiVersion) ?? "2024-10-21",
                Deployments = parseResult.GetValue(AzureDeployments) ?? []
            },
            Custom = custom,
            AutoRouting = autoRouting
        };
    }

    private AutoRoutingOptions BindAutoRouting(ParseResult parseResult)
    {
        var configurationPath = parseResult.GetValue(AutoRoutingConfig);
        var options = AutoRoutingConfiguration.Load(configurationPath);
        options.Complexity.Enabled |= parseResult.GetValue(AutoRoutingComplexity);
        options.Content.Enabled |= parseResult.GetValue(AutoRoutingContent);
        options.UpdateComplexityRouterModel |= parseResult.GetValue(UpdateComplexityRouterModel);
        options.Content.UpdateModel |= parseResult.GetValue(UpdateContentRouterModel);

        var virtualModel = parseResult.GetValue(AutoRoutingVirtualModel);
        if (!string.IsNullOrWhiteSpace(virtualModel)) options.VirtualModel = virtualModel;
        var low = parseResult.GetValue(AutoRoutingComplexityLow);
        var middle = parseResult.GetValue(AutoRoutingComplexityMiddle);
        var high = parseResult.GetValue(AutoRoutingComplexityHigh);
        if (!string.IsNullOrWhiteSpace(low)) options.ComplexityTargets.Low = AutoRoutingConfiguration.ParseTarget(low, "--auto-routing-complexity-low");
        if (!string.IsNullOrWhiteSpace(middle)) options.ComplexityTargets.Middle = AutoRoutingConfiguration.ParseTarget(middle, "--auto-routing-complexity-middle");
        if (!string.IsNullOrWhiteSpace(high)) options.ComplexityTargets.High = AutoRoutingConfiguration.ParseTarget(high, "--auto-routing-complexity-high");

        var baseUrl = parseResult.GetValue(CustomBaseUrl);
        var apiKey = parseResult.GetValue(CustomApiKey);
        var bearerToken = parseResult.GetValue(CustomBearerToken);
        if (!string.IsNullOrWhiteSpace(baseUrl)) options.Providers.Custom.BaseUrl = baseUrl;
        if (!string.IsNullOrWhiteSpace(apiKey)) options.Providers.Custom.ApiKey = apiKey;
        if (!string.IsNullOrWhiteSpace(bearerToken)) options.Providers.Custom.BearerToken = bearerToken;
        var headers = parseResult.GetValue(CustomHeaders) ?? [];
        if (headers.Length > 0) options.Providers.Custom.Headers = CopilotOptions.ParseEnvironment(headers);

        var lowToMiddle = parseResult.GetValue(AutoRoutingComplexityLowToMiddleThreshold);
        var middleToHigh = parseResult.GetValue(AutoRoutingComplexityMiddleToHighThreshold);
        if (lowToMiddle.HasValue) options.ComplexityThresholds.LowToMiddle = lowToMiddle.Value;
        if (middleToHigh.HasValue) options.ComplexityThresholds.MiddleToHigh = middleToHigh.Value;
        var fallback = parseResult.GetValue(AutoRoutingFallback);
        if (!string.IsNullOrWhiteSpace(fallback)) options.FallbackTier = fallback;
        var lowContext = parseResult.GetValue(AutoRoutingComplexityLowContextTokens);
        var middleContext = parseResult.GetValue(AutoRoutingComplexityMiddleContextTokens);
        var highContext = parseResult.GetValue(AutoRoutingComplexityHighContextTokens);
        if (lowContext.HasValue)
        {
            options.ComplexityTargets.Low ??= new AutoRoutingTarget();
            options.ComplexityTargets.Low.ContextWindowTokens = lowContext.Value;
        }
        if (middleContext.HasValue)
        {
            options.ComplexityTargets.Middle ??= new AutoRoutingTarget();
            options.ComplexityTargets.Middle.ContextWindowTokens = middleContext.Value;
        }
        if (highContext.HasValue)
        {
            options.ComplexityTargets.High ??= new AutoRoutingTarget();
            options.ComplexityTargets.High.ContextWindowTokens = highContext.Value;
        }
        var contextOverflow = parseResult.GetValue(AutoRoutingContextOverflow);
        if (!string.IsNullOrWhiteSpace(contextOverflow)) options.Context.OverflowBehavior = contextOverflow;
        var outputReserve = parseResult.GetValue(AutoRoutingOutputReserveTokens);
        if (outputReserve.HasValue) options.Context.DefaultOutputReserveTokens = outputReserve.Value;

        var modelPath = parseResult.GetValue(AutoRoutingComplexityModelPath);
        var vocabPath = parseResult.GetValue(AutoRoutingComplexityVocabPath);
        var metadataPath = parseResult.GetValue(AutoRoutingComplexityMetadataPath);
        if (!string.IsNullOrWhiteSpace(modelPath)) options.ComplexityRouterModel.ModelPath = PlatformPath.GetFullPath(modelPath);
        if (!string.IsNullOrWhiteSpace(vocabPath)) options.ComplexityRouterModel.VocabPath = PlatformPath.GetFullPath(vocabPath);
        if (!string.IsNullOrWhiteSpace(metadataPath)) options.ComplexityRouterModel.MetadataPath = PlatformPath.GetFullPath(metadataPath);

        var initResult = parseResult.GetResult(AutoRoutingInit);
        if (initResult != null)
        {
            var initPath = parseResult.GetValue(AutoRoutingInit);
            if (string.IsNullOrWhiteSpace(initPath))
            {
                var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
                initPath = Path.Combine(home, ".copilot-proxy", "auto-routing.jsonc");
            }
            AutoRoutingConfiguration.Initialize(initPath, options);
        }

        if (options.RoutingEnabled || options.UpdateComplexityRouterModel || options.Content.UpdateModel)
        {
            AutoRoutingConfiguration.Validate(options);
        }

        return options;
    }
}
