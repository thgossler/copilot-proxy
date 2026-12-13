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

    public Option<string?> ByokType { get; } = new("byok-provider-type", ["--byok-provider-type"])
    {
        Description = "BYOK provider type for the Copilot SDK session (e.g. 'openai', 'azure')."
    };

    public Option<string?> ByokWireApi { get; } = new("byok-provider-wire-api", ["--byok-provider-wire-api"])
    {
        Description = "BYOK provider wire API (e.g. 'chat-completions', 'responses')."
    };

    public Option<string?> ByokBaseUrl { get; } = new("byok-provider-base-url", ["--byok-provider-base-url"])
    {
        Description = "BYOK provider base URL."
    };

    public Option<string?> ByokApiKey { get; } = new("byok-provider-api-key", ["--byok-provider-api-key"])
    {
        Description = "BYOK provider API key."
    };

    public Option<string?> ByokBearerToken { get; } = new("byok-provider-bearer-token", ["--byok-provider-bearer-token"])
    {
        Description = "BYOK provider bearer token (takes precedence over api-key)."
    };

    public Option<string?> ByokAzureApiVersion { get; } = new("byok-provider-azure-api-version", ["--byok-provider-azure-api-version"])
    {
        Description = "BYOK Azure-specific API version (when type is 'azure')."
    };

    public Option<string[]> ByokHeaders { get; } = new("byok-provider-header", ["--byok-provider-header"])
    {
        Description = "BYOK provider custom HTTP headers, KEY=VALUE (repeatable).",
        AllowMultipleArgumentsPerToken = true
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
        ByokType, ByokWireApi, ByokBaseUrl, ByokApiKey, ByokBearerToken, ByokAzureApiVersion, ByokHeaders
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
            Byok = new ByokProviderOptions
            {
                Type = parseResult.GetValue(ByokType),
                WireApi = parseResult.GetValue(ByokWireApi),
                BaseUrl = parseResult.GetValue(ByokBaseUrl),
                ApiKey = parseResult.GetValue(ByokApiKey),
                BearerToken = parseResult.GetValue(ByokBearerToken),
                AzureApiVersion = parseResult.GetValue(ByokAzureApiVersion),
                Headers = CopilotOptions.ParseEnvironment(parseResult.GetValue(ByokHeaders) ?? [])
            }
        };
    }
}
