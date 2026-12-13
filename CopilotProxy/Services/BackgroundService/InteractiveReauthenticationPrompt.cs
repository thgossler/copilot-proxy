// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace CopilotProxy.Services.BackgroundService;

/// <summary>
/// Opens a current-user terminal for a visible, interactive Copilot sign-in refresh.
/// </summary>
internal sealed class InteractiveReauthenticationPrompt
{
    private static readonly TimeSpan PromptCooldown = TimeSpan.FromMinutes(10);
    private readonly ILogger _logger;
    private readonly ProxyOptions _options;
    private DateTimeOffset _nextAllowedPrompt = DateTimeOffset.MinValue;

    public InteractiveReauthenticationPrompt(ProxyOptions options, ILogger logger)
    {
        _options = options;
        _logger = logger;
    }

    public async Task RequestAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var persistedNextPrompt = ReadPersistedNextPrompt();
        if (persistedNextPrompt > _nextAllowedPrompt)
        {
            _nextAllowedPrompt = persistedNextPrompt;
        }

        if (now < _nextAllowedPrompt)
        {
            return;
        }

        if (_options.GitHubEnterpriseServer.IsConfigured)
        {
            _logger.LogWarning(
                "GitHub Enterprise Server authentication uses a static personal access token. Update --copilot-ghes-token or COPILOT_PROVIDER_GHES_TOKEN and restart the service; interactive Copilot login does not apply.");
            _nextAllowedPrompt = now.AddMinutes(15);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_options.Copilot.GithubToken))
        {
            _logger.LogWarning(
                "Copilot authentication is unavailable, but --copilot-github-token is configured. Update the stored token and restart the service; interactive login cannot override an explicit token.");
            _nextAllowedPrompt = now.AddMinutes(15);
            return;
        }

        if (!TryReservePrompt(ProxyServicePaths.ReauthenticationPromptPath, now))
        {
            _nextAllowedPrompt = ReadPersistedNextPrompt();
            return;
        }

        _nextAllowedPrompt = now.Add(PromptCooldown);
        var launch = ServiceLaunchCommand.ForCurrentProcess([
            "service",
            "reauth",
            "--config",
            ProxyServicePaths.ConfigurationPath
        ]);
        var scriptPath = await CreateScriptAsync(launch, cancellationToken);
        if (!TryStartTerminal(scriptPath))
        {
            _logger.LogWarning(
                "Copilot Proxy needs re-authentication. Open a terminal and run: {Command}",
                launch.ToDisplayString());
        }
    }

    internal static bool TryReservePrompt(string path, DateTimeOffset now)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(
                path,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
            using var reader = new StreamReader(stream, leaveOpen: true);
            var persisted = reader.ReadToEnd().Trim();
            var nextPrompt = long.TryParse(persisted, out var persistedTicks)
                ? new DateTimeOffset(persistedTicks, TimeSpan.Zero)
                : DateTimeOffset.MinValue;
            if (now < nextPrompt)
            {
                return false;
            }

            stream.Position = 0;
            stream.SetLength(0);
            using var writer = new StreamWriter(stream, leaveOpen: true);
            writer.Write(now.Add(PromptCooldown).Ticks);
            writer.Flush();
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static string CreateUnixScript(ServiceLaunchCommand launch)
    {
        var command = string.Join(" ", launch.Arguments.Prepend(launch.Executable).Select(ShellQuote));
        return $$"""
        #!/bin/sh
        printf '%s\n' 'Copilot Proxy needs a GitHub Copilot sign-in refresh.'
        printf '%s\n' 'Complete the login below; the proxy service will restart after success.'
        {{command}}
        exit_code=$?
        if [ "$exit_code" -ne 0 ]; then
          printf '%s\n' 'Re-authentication did not complete successfully. Check the output above, then retry.'
          printf '%s' 'Press Enter to close... '
          read -r _
        fi
        """;
    }

    internal static string CreateWindowsScript(ServiceLaunchCommand launch)
    {
        var command = string.Join(" ", launch.Arguments.Prepend(launch.Executable).Select(QuoteCmd));
        return $$"""
        @echo off
        echo Copilot Proxy needs a GitHub Copilot sign-in refresh.
        echo Complete the login below; the proxy service will restart after success.
        {{command}}
        if errorlevel 1 (
          echo Re-authentication did not complete successfully. Check the output above, then retry.
          pause
        )
        """;
    }

    private async Task<string> CreateScriptAsync(
        ServiceLaunchCommand launch,
        CancellationToken cancellationToken)
    {
        ProxyServicePaths.EnsureDirectory();
        var path = ProxyServicePaths.ReauthenticationScriptPath;
        var contents = OperatingSystem.IsWindows()
            ? CreateWindowsScript(launch)
            : CreateUnixScript(launch);
        await File.WriteAllTextAsync(path, contents, cancellationToken);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private bool TryStartTerminal(string scriptPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/d /c \"{scriptPath}\"",
                    UseShellExecute = true
                });
                return true;
            }

            if (OperatingSystem.IsMacOS())
            {
                return Start("open", ["-a", "Terminal", scriptPath]);
            }

            var terminals = new (string Name, string[] Prefix)[]
            {
                ("xdg-terminal-exec", []),
                ("gnome-terminal", ["--"]),
                ("konsole", ["-e"]),
                ("xfce4-terminal", ["-e"]),
                ("x-terminal-emulator", ["-e"])
            };
            foreach (var terminal in terminals)
            {
                var executable = FindOnPath(terminal.Name);
                if (executable != null && Start(executable, [.. terminal.Prefix, scriptPath]))
                {
                    return true;
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to open an interactive Copilot re-authentication terminal.");
        }

        return false;
    }

    private DateTimeOffset ReadPersistedNextPrompt()
    {
        try
        {
            var path = ProxyServicePaths.ReauthenticationPromptPath;
            if (File.Exists(path) &&
                long.TryParse(File.ReadAllText(path).Trim(), out var ticks))
            {
                return new DateTimeOffset(ticks, TimeSpan.Zero);
            }
        }
        catch (IOException exception)
        {
            _logger.LogDebug(exception, "Could not read the persisted re-authentication prompt cooldown.");
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogDebug(exception, "Could not read the persisted re-authentication prompt cooldown.");
        }

        return DateTimeOffset.MinValue;
    }

    private static bool Start(string executable, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return Process.Start(startInfo) != null;
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory.Trim('"'), name))
            .FirstOrDefault(File.Exists);
    }

    private static string ShellQuote(string value) =>
        $"'{value.Replace("'", "'\\''")}'";

    private static string QuoteCmd(string value) =>
        $"\"{value.Replace("\"", "\\\"")}\"";
}
