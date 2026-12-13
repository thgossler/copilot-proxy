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
    public string LogLevel { get; set; } = "Information";
    public TlsOptions Tls { get; set; } = new();
    public ProxyServiceOptions Service { get; set; } = new();
    public CopilotOptions Copilot { get; set; } = new();
    public GitHubEnterpriseServerOptions GitHubEnterpriseServer { get; set; } = new();
    public AzureFoundryOptions AzureFoundry { get; set; } = new();
    public ByokProviderOptions Byok { get; set; } = new();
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

public sealed class ByokProviderOptions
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
