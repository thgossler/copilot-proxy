// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Diagnostics;

namespace CopilotProxy.Services;

/// <summary>
/// Launches the installed Copilot CLI login command inside the proxy-owned isolated home.
/// </summary>
public static class CopilotLogin
{
    public static async Task<int> RunAsync(
        ProxyOptions options,
        IReadOnlyList<string> arguments,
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

        var startInfo = CreateStartInfo(options, arguments);
        Directory.CreateDirectory(CopilotRuntimeConfiguration.ResolveHomeDirectory(options.Copilot));

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start Copilot CLI '{startInfo.FileName}'.");
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode;
    }

    internal static ProcessStartInfo CreateStartInfo(
        ProxyOptions options,
        IReadOnlyList<string>? loginArguments = null,
        bool isWindows = false,
        string? pathOverride = null,
        string? pathExtensionsOverride = null)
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
        if (!string.IsNullOrWhiteSpace(copilot.GithubHost))
        {
            startInfo.ArgumentList.Add("--host");
            startInfo.ArgumentList.Add(CopilotRuntimeConfiguration.NormalizeGithubHostUrl(copilot.GithubHost));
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
        if (!string.IsNullOrWhiteSpace(copilot.GithubHost))
        {
            startInfo.Environment["COPILOT_GH_HOST"] = CopilotRuntimeConfiguration.NormalizeGithubHost(copilot.GithubHost);
        }
        if (!string.IsNullOrWhiteSpace(copilot.GithubToken))
        {
            startInfo.Environment["COPILOT_GITHUB_TOKEN"] = copilot.GithubToken;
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
