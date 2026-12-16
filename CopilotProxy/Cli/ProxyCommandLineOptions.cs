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
    public Option<string> Host { get; } = new("host", ["--host"])
    {
        Description = "Host/interface to bind.",
        DefaultValueFactory = _ => "127.0.0.1"
    };

    public Option<int> Port { get; } = new("port", ["--port"])
    {
        Description = "Port to listen on.",
        DefaultValueFactory = _ => 31415
    };

    public Option<string?> Model { get; } = new("model", ["--model"])
    {
        Description = "Default model to use when none is specified."
    };

    public Option<string?> AccessKey { get; } = new("access-key", ["--access-key"])
    {
        Description = "Optional shared access key required for all /v1 requests.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROXY_ACCESS_KEY")
    };

    public Option<bool> Https { get; } = new("https", ["--https", "--tls"])
    {
        Description = "Serve HTTPS instead of HTTP, using a configured or .NET developer certificate.",
        DefaultValueFactory = _ => false
    };

    public Option<bool> TlsTrustDeveloperCertificate { get; } = new(
        "tls-trust-dev-certificate",
        ["--tls-trust", "--tls-trust-dev-certificate"])
    {
        Description = "Create and trust the standard .NET HTTPS developer certificate. Implies --https.",
        DefaultValueFactory = _ => false
    };

    public Option<string?> TlsCertificatePath { get; } = new("tls-certificate-path", ["--tls-certificate-path"])
    {
        Description = "PFX/P12 certificate or PEM certificate path. Implies --https."
    };

    public Option<string?> TlsCertificateKeyPath { get; } = new("tls-certificate-key-path", ["--tls-certificate-key-path"])
    {
        Description = "PEM private-key path when the certificate and key are separate."
    };

    public Option<string?> TlsCertificatePassword { get; } = new("tls-certificate-password", ["--tls-certificate-password"])
    {
        Description = "TLS certificate private-key password; prefer COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD")
    };

    public Option<string?> TlsCertificateThumbprint { get; } = new("tls-certificate-thumbprint", ["--tls-certificate-thumbprint"])
    {
        Description = "Certificate store thumbprint. Implies --https."
    };

    public Option<string[]> TlsCertificateSubjectAlternativeNames { get; } = new("tls-certificate-san", ["--tls-certificate-san"])
    {
        Description = "DNS name or IP address to add to a generated certificate. Repeatable.",
        AllowMultipleArgumentsPerToken = true
    };

    public Option<string> TlsCertificateStore { get; } = new("tls-certificate-store", ["--tls-certificate-store"])
    {
        Description = "Certificate store name used with --tls-certificate-thumbprint.",
        DefaultValueFactory = _ => "My"
    };

    public Option<string> TlsCertificateStoreLocation { get; } = new("tls-certificate-store-location", ["--tls-certificate-store-location"])
    {
        Description = "Certificate store location: CurrentUser or LocalMachine.",
        DefaultValueFactory = _ => "CurrentUser"
    };

    public Option<string> LogLevel { get; } = new("log-level", ["--log-level"])
    {
        Description = "Minimum log level.",
        DefaultValueFactory = _ => "Information"
    };

    public Option<string?> CliPath { get; } = new("copilot-cli-path", ["--copilot-cli-path"])
    {
        Description = "Path to the GitHub Copilot CLI executable."
    };

    public Option<string[]> CliArgs { get; } = new("copilot-cli-args", ["--copilot-cli-args"])
    {
        Description = "Arguments to pass to the Copilot CLI.",
        AllowMultipleArgumentsPerToken = true
    };

    public Option<string?> CliUrl { get; } = new("copilot-cli-url", ["--copilot-cli-url"])
    {
        Description = "Connect to an already running Copilot CLI server."
    };

    public Option<int?> CopilotPort { get; } = new("copilot-port", ["--copilot-port"])
    {
        Description = "Port for the Copilot CLI server."
    };

    public Option<bool> UseStdio { get; } = new("copilot-stdio", ["--copilot-stdio"])
    {
        Description = "Use stdio instead of TCP for the Copilot CLI server.",
        DefaultValueFactory = _ => false
    };

    public Option<bool> AutoStart { get; } = new("copilot-auto-start", ["--copilot-auto-start"])
    {
        Description = "Auto-start Copilot CLI if not running.",
        DefaultValueFactory = _ => true
    };

    public Option<bool> AutoRestart { get; } = new("copilot-auto-restart", ["--copilot-auto-restart"])
    {
        Description = "Auto-restart Copilot CLI if it exits.",
        DefaultValueFactory = _ => true
    };

    public Option<bool> NativeHistory { get; } = new("copilot-native-history", ["--copilot-native-history"])
    {
        Description = "Replay conversation history as native Copilot session turns instead of a flattened transcript.",
        DefaultValueFactory = _ => true
    };

    public Option<string?> Cwd { get; } = new("copilot-cwd", ["--copilot-cwd"])
    {
        Description = "Working directory for the Copilot CLI process."
    };

    public Option<string?> HomeDirectory { get; } = new("copilot-home", ["--copilot-home"])
    {
        Description = "Isolated Copilot data directory. Defaults to the user's .copilot-proxy/copilot directory."
    };

    public Option<string?> CopilotLogLevel { get; } = new("copilot-log-level", ["--copilot-log-level"])
    {
        Description = "Copilot CLI log level override."
    };

    public Option<string?> GithubHost { get; } = new("copilot-github-host", ["--copilot-github-host"])
    {
        Description = "GitHub Enterprise Cloud host for Copilot authentication (hostname or URL)."
    };

    public Option<string?> GithubToken { get; } = new("copilot-github-token", ["--copilot-github-token"])
    {
        Description = "GitHub token override (otherwise uses logged-in user)."
    };

    public Option<bool?> UseLoggedInUser { get; } = new("copilot-use-logged-in-user", ["--copilot-use-logged-in-user"])
    {
        Description = "Force using the logged-in GitHub user (true/false)."
    };

    public Option<string?> GhesHost { get; } = new("copilot-ghes-host", ["--copilot-ghes-host"])
    {
        Description = "GitHub Enterprise Server hostname or URL for the offline Copilot provider.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROVIDER_GHES_HOST")
    };

    public Option<string?> GhesToken { get; } = new("copilot-ghes-token", ["--copilot-ghes-token"])
    {
        Description = "GitHub Enterprise Server personal access token; prefer COPILOT_PROVIDER_GHES_TOKEN.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROVIDER_GHES_TOKEN")
    };

    public Option<string[]> Environment { get; } = new("copilot-env", ["--copilot-env"])
    {
        Description = "Additional environment variables for Copilot CLI, e.g. KEY=VALUE.",
        AllowMultipleArgumentsPerToken = true
    };

    public Option<string?> AzureEndpoint { get; } = new("azure-foundry-endpoint", ["--azure-foundry-endpoint"])
    {
        Description = "Azure AI Foundry/OpenAI endpoint base URL for upstream fallback routing."
    };

    public Option<string?> AzureApiKey { get; } = new("azure-foundry-api-key", ["--azure-foundry-api-key"])
    {
        Description = "Azure AI Foundry API key used server-side for upstream requests."
    };

    public Option<string> AzureApiVersion { get; } = new("azure-foundry-api-version", ["--azure-foundry-api-version"])
    {
        Description = "Azure OpenAI API version used for deployment endpoints.",
        DefaultValueFactory = _ => "2024-10-21"
    };

    public Option<string[]> AzureDeployments { get; } = new("azure-foundry-deployments", ["--azure-foundry-deployments"])
    {
        Description = "Allowed Azure deployment names for fallback routing.",
        AllowMultipleArgumentsPerToken = true
    };

    public Option<string?> CustomType { get; } = new("custom-provider-type", ["--custom-provider-type"])
    {
        Description = "Custom provider type (e.g. 'openai', 'azure')."
    };

    public Option<string?> CustomWireApi { get; } = new("custom-provider-wire-api", ["--custom-provider-wire-api"])
    {
        Description = "Custom provider wire API (e.g. 'chat-completions', 'responses')."
    };

    public Option<string?> CustomBaseUrl { get; } = new("custom-provider-base-url", ["--custom-provider-base-url"])
    {
        Description = "Custom provider base URL.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROXY_CUSTOM_BASE_URL")
    };

    public Option<string?> CustomApiKey { get; } = new("custom-provider-api-key", ["--custom-provider-api-key"])
    {
        Description = "Custom provider API key; prefer COPILOT_PROXY_CUSTOM_API_KEY.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROXY_CUSTOM_API_KEY")
    };

    public Option<string?> CustomBearerToken { get; } = new("custom-provider-bearer-token", ["--custom-provider-bearer-token"])
    {
        Description = "Custom provider bearer token; prefer COPILOT_PROXY_CUSTOM_BEARER_TOKEN.",
        DefaultValueFactory = _ => System.Environment.GetEnvironmentVariable("COPILOT_PROXY_CUSTOM_BEARER_TOKEN")
    };

    public Option<string?> CustomAzureApiVersion { get; } = new("custom-provider-azure-api-version", ["--custom-provider-azure-api-version"])
    {
        Description = "Custom Azure-specific API version (when type is 'azure')."
    };

    public Option<string[]> CustomHeaders { get; } = new("custom-provider-header", ["--custom-provider-header"])
    {
        Description = "Custom provider HTTP header, KEY=VALUE (repeatable).",
        AllowMultipleArgumentsPerToken = true
    };

    public Option<bool> AutoRouting { get; } = new("auto-routing", ["--auto-routing"])
    {
        Description = "Enable the proxy-owned 'router' virtual model."
    };

    public Option<string?> AutoRoutingVirtualModel { get; } = new("auto-routing-virtual-model", ["--auto-routing-virtual-model"])
    {
        Description = "Proxy-owned routing model name. Cannot be 'auto'."
    };

    public Option<string?> AutoRoutingConfig { get; } = new("auto-routing-config", ["--auto-routing-config"])
    {
        Description = "Path to an auto-routing JSON configuration file."
    };

    public Option<string?> AutoRoutingInit { get; } = new("auto-routing-init", ["--auto-routing-init"])
    {
        Description = "Create an auto-routing config template at the optional path and continue startup.",
        Arity = ArgumentArity.ZeroOrOne
    };

    public Option<string?> AutoRoutingLow { get; } = new("auto-routing-low", ["--auto-routing-low"])
    {
        Description = "Low tier target in copilot:<model> or custom:<model> form."
    };

    public Option<string?> AutoRoutingMiddle { get; } = new("auto-routing-middle", ["--auto-routing-middle"])
    {
        Description = "Middle tier target in copilot:<model> or custom:<model> form."
    };

    public Option<string?> AutoRoutingHigh { get; } = new("auto-routing-high", ["--auto-routing-high"])
    {
        Description = "High tier target in copilot:<model> or custom:<model> form."
    };

    public Option<double?> AutoRoutingLowToMiddleThreshold { get; } = new("auto-routing-threshold-low-middle", ["--auto-routing-threshold-low-middle"])
    {
        Description = "Strong-model win-rate threshold for selecting the middle tier."
    };

    public Option<double?> AutoRoutingMiddleToHighThreshold { get; } = new("auto-routing-threshold-middle-high", ["--auto-routing-threshold-middle-high"])
    {
        Description = "Strong-model win-rate threshold for selecting the high tier."
    };

    public Option<string?> AutoRoutingFallback { get; } = new("auto-routing-fallback", ["--auto-routing-fallback"])
    {
        Description = "Fallback tier when router inference is unavailable: low, middle, or high."
    };

    public Option<int?> AutoRoutingLowContextTokens { get; } = new("auto-routing-low-context-tokens", ["--auto-routing-low-context-tokens"])
    {
        Description = "Low-tier total context window in tokens."
    };

    public Option<int?> AutoRoutingMiddleContextTokens { get; } = new("auto-routing-middle-context-tokens", ["--auto-routing-middle-context-tokens"])
    {
        Description = "Middle-tier total context window in tokens."
    };

    public Option<int?> AutoRoutingHighContextTokens { get; } = new("auto-routing-high-context-tokens", ["--auto-routing-high-context-tokens"])
    {
        Description = "High-tier total context window in tokens."
    };

    public Option<string?> AutoRoutingContextOverflow { get; } = new("auto-routing-context-overflow", ["--auto-routing-context-overflow"])
    {
        Description = "Context overflow behavior: promote or error."
    };

    public Option<int?> AutoRoutingOutputReserveTokens { get; } = new("auto-routing-output-reserve-tokens", ["--auto-routing-output-reserve-tokens"])
    {
        Description = "Output-token reserve used for routing when max output is not specified."
    };

    public Option<string?> AutoRoutingModelPath { get; } = new("auto-routing-model-path", ["--auto-routing-model-path"])
    {
        Description = "Path to the quantized ONNX router model."
    };

    public Option<string?> AutoRoutingVocabPath { get; } = new("auto-routing-vocab-path", ["--auto-routing-vocab-path"])
    {
        Description = "Path to the router tokenizer.json or SentencePiece model."
    };

    public Option<string?> AutoRoutingMetadataPath { get; } = new("auto-routing-metadata-path", ["--auto-routing-metadata-path"])
    {
        Description = "Path to router metadata JSON."
    };

    public Option<bool> UpdateAutoRoutingModel { get; } = new("update-model", ["--update-model"])
    {
        Description = "Check and update the managed auto-routing model bundle before startup."
    };

    public IEnumerable<Option> All =>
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
        AutoRouting, AutoRoutingVirtualModel, AutoRoutingConfig, AutoRoutingInit,
        AutoRoutingLow, AutoRoutingMiddle, AutoRoutingHigh,
        AutoRoutingLowToMiddleThreshold, AutoRoutingMiddleToHighThreshold, AutoRoutingFallback,
        AutoRoutingLowContextTokens, AutoRoutingMiddleContextTokens, AutoRoutingHighContextTokens,
        AutoRoutingContextOverflow, AutoRoutingOutputReserveTokens,
        AutoRoutingModelPath, AutoRoutingVocabPath, AutoRoutingMetadataPath, UpdateAutoRoutingModel
    ];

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
        if (autoRouting.Enabled &&
            AutoRoutingConfiguration.BuildPolicy(autoRouting).UsesCustom)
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
            LogLevel = parseResult.GetValue(LogLevel) ?? "Information",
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
        options.Enabled |= parseResult.GetValue(AutoRouting);
        options.UpdateModel |= parseResult.GetValue(UpdateAutoRoutingModel);

        var virtualModel = parseResult.GetValue(AutoRoutingVirtualModel);
        if (!string.IsNullOrWhiteSpace(virtualModel)) options.VirtualModel = virtualModel;
        var low = parseResult.GetValue(AutoRoutingLow);
        var middle = parseResult.GetValue(AutoRoutingMiddle);
        var high = parseResult.GetValue(AutoRoutingHigh);
        if (!string.IsNullOrWhiteSpace(low)) options.Targets.Low = AutoRoutingConfiguration.ParseTarget(low, "--auto-routing-low");
        if (!string.IsNullOrWhiteSpace(middle)) options.Targets.Middle = AutoRoutingConfiguration.ParseTarget(middle, "--auto-routing-middle");
        if (!string.IsNullOrWhiteSpace(high)) options.Targets.High = AutoRoutingConfiguration.ParseTarget(high, "--auto-routing-high");

        var baseUrl = parseResult.GetValue(CustomBaseUrl);
        var apiKey = parseResult.GetValue(CustomApiKey);
        var bearerToken = parseResult.GetValue(CustomBearerToken);
        if (!string.IsNullOrWhiteSpace(baseUrl)) options.Providers.Custom.BaseUrl = baseUrl;
        if (!string.IsNullOrWhiteSpace(apiKey)) options.Providers.Custom.ApiKey = apiKey;
        if (!string.IsNullOrWhiteSpace(bearerToken)) options.Providers.Custom.BearerToken = bearerToken;
        var headers = parseResult.GetValue(CustomHeaders) ?? [];
        if (headers.Length > 0) options.Providers.Custom.Headers = CopilotOptions.ParseEnvironment(headers);

        var lowToMiddle = parseResult.GetValue(AutoRoutingLowToMiddleThreshold);
        var middleToHigh = parseResult.GetValue(AutoRoutingMiddleToHighThreshold);
        if (lowToMiddle.HasValue) options.Thresholds.LowToMiddle = lowToMiddle.Value;
        if (middleToHigh.HasValue) options.Thresholds.MiddleToHigh = middleToHigh.Value;
        var fallback = parseResult.GetValue(AutoRoutingFallback);
        if (!string.IsNullOrWhiteSpace(fallback)) options.FallbackTier = fallback;
        var lowContext = parseResult.GetValue(AutoRoutingLowContextTokens);
        var middleContext = parseResult.GetValue(AutoRoutingMiddleContextTokens);
        var highContext = parseResult.GetValue(AutoRoutingHighContextTokens);
        if (lowContext.HasValue)
        {
            options.Targets.Low ??= new AutoRoutingTarget();
            options.Targets.Low.ContextWindowTokens = lowContext.Value;
        }
        if (middleContext.HasValue)
        {
            options.Targets.Middle ??= new AutoRoutingTarget();
            options.Targets.Middle.ContextWindowTokens = middleContext.Value;
        }
        if (highContext.HasValue)
        {
            options.Targets.High ??= new AutoRoutingTarget();
            options.Targets.High.ContextWindowTokens = highContext.Value;
        }
        var contextOverflow = parseResult.GetValue(AutoRoutingContextOverflow);
        if (!string.IsNullOrWhiteSpace(contextOverflow)) options.Context.OverflowBehavior = contextOverflow;
        var outputReserve = parseResult.GetValue(AutoRoutingOutputReserveTokens);
        if (outputReserve.HasValue) options.Context.DefaultOutputReserveTokens = outputReserve.Value;

        var modelPath = parseResult.GetValue(AutoRoutingModelPath);
        var vocabPath = parseResult.GetValue(AutoRoutingVocabPath);
        var metadataPath = parseResult.GetValue(AutoRoutingMetadataPath);
        if (!string.IsNullOrWhiteSpace(modelPath)) options.RouterModel.ModelPath = PlatformPath.GetFullPath(modelPath);
        if (!string.IsNullOrWhiteSpace(vocabPath)) options.RouterModel.VocabPath = PlatformPath.GetFullPath(vocabPath);
        if (!string.IsNullOrWhiteSpace(metadataPath)) options.RouterModel.MetadataPath = PlatformPath.GetFullPath(metadataPath);

        var initResult = parseResult.GetResult(AutoRoutingInit);
        if (initResult != null)
        {
            var initPath = parseResult.GetValue(AutoRoutingInit);
            if (string.IsNullOrWhiteSpace(initPath))
            {
                var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
                initPath = Path.Combine(home, ".copilot-proxy", "auto-routing.json");
            }
            AutoRoutingConfiguration.Initialize(initPath, options);
        }

        if (options.Enabled || options.UpdateModel)
        {
            AutoRoutingConfiguration.Validate(options);
        }

        return options;
    }
}
