// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace CopilotProxy.Services;

/// <summary>
/// Launches the installed Copilot CLI login command inside the proxy-owned isolated home.
/// </summary>
public static class CopilotLogin
{
    public static Task<int> RunAsync(
        ProxyOptions options,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        return RunAsync(options, arguments, force: false, cancellationToken);
    }

    public static async Task<int> RunAsync(
        ProxyOptions options,
        IReadOnlyList<string> arguments,
        bool force,
        CancellationToken cancellationToken)
    {
        CopilotRuntimeConfiguration.ValidateConfiguration(options);
        if (options.GitHubEnterpriseServer.IsConfigured)
        {
            Console.Error.WriteLine(
                "GitHub Enterprise Server uses COPILOT_PROVIDER_GHES_TOKEN and does not use interactive Copilot OAuth login. " +
                "Verify the configured token with 'list-models' instead.");
            return 1;
        }

        if (force)
        {
            return await RunForcedAsync(options, arguments, cancellationToken);
        }

        var startInfo = CreateStartInfo(options, arguments);
        Directory.CreateDirectory(CopilotRuntimeConfiguration.ResolveHomeDirectory(options.Copilot));

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start Copilot CLI '{startInfo.FileName}'.");
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode;
    }

    private static async Task<int> RunForcedAsync(
        ProxyOptions options,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(options.Copilot.GithubToken))
        {
            Console.Error.WriteLine(
                "Forced login cannot replace an explicit --copilot-github-token value. " +
                "Remove that option first so the newly selected account can be used.");
            return 1;
        }

        var selectedHost = SelectForcedLoginHost(options.Copilot.GithubHost);
        if (selectedHost == null)
        {
            return 1;
        }

        var startInfo = CreateStartInfo(
            options,
            arguments,
            forcedHost: selectedHost,
            forceAccountSelection: true);
        Directory.CreateDirectory(CopilotRuntimeConfiguration.ResolveHomeDirectory(options.Copilot));

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start Copilot CLI '{startInfo.FileName}'.");
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode;
    }

    private static string? SelectForcedLoginHost(string? configuredHost)
    {
        var normalizedConfiguredHost = string.IsNullOrWhiteSpace(configuredHost)
            ? null
            : CopilotRuntimeConfiguration.NormalizeGithubHostUrl(configuredHost);
        if (Console.IsInputRedirected || Console.IsOutputRedirected || !Environment.UserInteractive)
        {
            return normalizedConfiguredHost ?? "https://github.com";
        }

        var configuredEnterpriseHost = normalizedConfiguredHost != null &&
            !normalizedConfiguredHost.Equals("https://github.com", StringComparison.OrdinalIgnoreCase)
            ? normalizedConfiguredHost
            : null;
        var defaultSelection = configuredEnterpriseHost == null ? "1" : "2";
        Console.Error.WriteLine("Choose the GitHub authentication provider:");
        Console.Error.WriteLine("  1. GitHub.com");
        Console.Error.WriteLine("  2. GitHub Enterprise Cloud");
        Console.Error.WriteLine("  3. GitHub Enterprise Server");
        Console.Error.Write($"Selection [{defaultSelection}]: ");
        var selection = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(selection))
        {
            selection = defaultSelection;
        }

        if (selection == "1")
        {
            return "https://github.com";
        }

        if (selection == "3")
        {
            Console.Error.WriteLine(
                "GitHub Enterprise Server uses a static personal access token and does not support OAuth login. " +
                "Set COPILOT_PROVIDER_GHES_HOST and COPILOT_PROVIDER_GHES_TOKEN, then run 'list-models'.");
            return null;
        }

        if (selection != "2")
        {
            Console.Error.WriteLine("Invalid provider selection. Choose 1, 2, or 3.");
            return null;
        }

        var hostPrompt = configuredEnterpriseHost == null
            ? "GitHub Enterprise Cloud host (for example, https://example.ghe.com): "
            : $"GitHub Enterprise Cloud host [{configuredEnterpriseHost}]: ";
        Console.Error.Write(hostPrompt);
        var enterpriseHost = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(enterpriseHost))
        {
            if (configuredEnterpriseHost != null)
            {
                return configuredEnterpriseHost;
            }

            Console.Error.WriteLine("A GitHub Enterprise Cloud host is required.");
            return null;
        }

        return CopilotRuntimeConfiguration.NormalizeGithubHostUrl(enterpriseHost);
    }

    internal static string AddAccountSelectionPrompt(string url)
    {
        var builder = new UriBuilder(url);
        var existingQuery = builder.Query.TrimStart('?');
        var queryParts = existingQuery
            .Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => !part.Split('=', 2)[0].Equals("prompt", StringComparison.OrdinalIgnoreCase))
            .Append("prompt=select_account");
        builder.Query = string.Join('&', queryParts);
        return builder.Uri.AbsoluteUri;
    }

    internal static string BuildForcedBrowserCommand(
        string? processPath = null,
        string? assemblyLocation = null)
    {
        processPath ??= Environment.ProcessPath;
        assemblyLocation ??= Assembly.GetExecutingAssembly().Location;
        if (string.IsNullOrWhiteSpace(processPath))
        {
            throw new InvalidOperationException("The current Copilot Proxy executable path is unavailable.");
        }

        var arguments = string.Equals(
            Path.GetFileNameWithoutExtension(processPath),
            "dotnet",
            StringComparison.OrdinalIgnoreCase)
            ? new[] { assemblyLocation, ForcedBrowserCommandName }
            : new[] { ForcedBrowserCommandName };
        return JsonSerializer.Serialize(arguments.Prepend(processPath));
    }

    internal static int OpenForcedLoginBrowser(string url)
    {
        OpenBrowser(AddAccountSelectionPrompt(url));
        return 0;
    }

    private static void OpenBrowser(string url)
    {
        try
        {
            using var browser = Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Could not open the browser automatically: {exception.Message}");
            Console.Error.WriteLine($"Open this URL to continue: {url}");
        }
    }

    internal const string ForcedBrowserCommandName = "open-forced-login-browser";

    internal static ProcessStartInfo CreateStartInfo(
        ProxyOptions options,
        IReadOnlyList<string>? loginArguments = null,
        bool isWindows = false,
        string? pathOverride = null,
        string? pathExtensionsOverride = null,
        string? forcedHost = null,
        bool forceAccountSelection = false)
    {
        isWindows = isWindows || OperatingSystem.IsWindows();
        var copilot = options.Copilot;
        var executable = ResolveExecutable(copilot.CliPath, isWindows, pathOverride, pathExtensionsOverride);
        var homeDirectory = CopilotRuntimeConfiguration.ResolveHomeDirectory(copilot);
        var isCommandShim = isWindows &&
            (executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
             executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        var startInfo = new ProcessStartInfo
        {
            FileName = isCommandShim
                ? Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe"
                : executable,
            UseShellExecute = false,
            WorkingDirectory = string.IsNullOrWhiteSpace(copilot.Cwd)
                ? Environment.CurrentDirectory
                : PlatformPath.GetFullPath(copilot.Cwd)
        };
        if (isCommandShim)
        {
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(executable);
        }
        startInfo.ArgumentList.Add("login");
        foreach (var argument in loginArguments ?? [])
        {
            startInfo.ArgumentList.Add(argument);
        }
        var githubHost = forcedHost ?? copilot.GithubHost;
        if (!string.IsNullOrWhiteSpace(githubHost))
        {
            startInfo.ArgumentList.Add("--host");
            startInfo.ArgumentList.Add(CopilotRuntimeConfiguration.NormalizeGithubHostUrl(githubHost));
        }

        foreach (var key in startInfo.Environment.Keys
            .Where(key => !CopilotRuntimeConfiguration.ShouldForwardEnvironmentVariable(key))
            .ToArray())
        {
            startInfo.Environment.Remove(key);
        }

        foreach (var (key, value) in copilot.Environment)
        {
            if (CopilotRuntimeConfiguration.ShouldForwardEnvironmentVariable(key))
            {
                startInfo.Environment[key] = value;
            }
        }
        startInfo.Environment["COPILOT_HOME"] = homeDirectory;
        if (!string.IsNullOrWhiteSpace(githubHost))
        {
            startInfo.Environment["COPILOT_GH_HOST"] = CopilotRuntimeConfiguration.NormalizeGithubHost(githubHost);
        }
        if (!string.IsNullOrWhiteSpace(copilot.GithubToken))
        {
            startInfo.Environment["COPILOT_GITHUB_TOKEN"] = copilot.GithubToken;
        }

        if (forceAccountSelection)
        {
            foreach (var tokenVariable in new[]
            {
                "COPILOT_GITHUB_TOKEN",
                "GITHUB_COPILOT_GITHUB_TOKEN",
                "GH_TOKEN",
                "GITHUB_TOKEN",
                "GITHUB_ASKPASS"
            })
            {
                startInfo.Environment.Remove(tokenVariable);
            }

            startInfo.Environment["COPILOT_DEBUG_BROWSER"] = BuildForcedBrowserCommand();
        }

        return startInfo;
    }

    internal static string ResolveExecutable(
        string? configuredPath,
        bool isWindows,
        string? pathOverride = null,
        string? pathExtensionsOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return PlatformPath.ResolveCommandPath(configuredPath);
        }

        var searchPath = pathOverride ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var separator = isWindows ? ';' : Path.PathSeparator;
        var extensions = isWindows
            ? (pathExtensionsOverride ?? Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [string.Empty];

        foreach (var directory in searchPath.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalizedDirectory = directory.Trim('"');
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(normalizedDirectory, $"copilot{extension}");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return isWindows ? "copilot.exe" : "copilot";
    }
}
