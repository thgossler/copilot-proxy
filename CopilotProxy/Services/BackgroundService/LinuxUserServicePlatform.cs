// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

namespace CopilotProxy.Services.BackgroundService;

internal sealed class LinuxUserServicePlatform : IProxyServicePlatform
{
    public static string UnitPath => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } configHome
            ? configHome
            : Path.Combine(PlatformPath.GetUserProfilePath(), ".config"),
        "systemd",
        "user",
        $"{ProxyServicePaths.ServiceName}.service");

    public async Task InstallAsync(ServiceLaunchCommand launch, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UnitPath)!);
        await File.WriteAllTextAsync(UnitPath, CreateUnitFile(launch), cancellationToken);
        ProtectUnitFile();
        await SystemctlAsync(["daemon-reload"], cancellationToken);
        await SystemctlAsync(["enable", ProxyServicePaths.ServiceName], cancellationToken);
        await SystemctlAsync(["restart", ProxyServicePaths.ServiceName], cancellationToken);
    }

    public async Task UninstallAsync(CancellationToken cancellationToken)
    {
        var result = await ServiceProcessRunner.RunAsync(
            "systemctl",
            ["--user", "disable", "--now", ProxyServicePaths.ServiceName],
            cancellationToken,
            ignoreExitCode: true);
        if (File.Exists(UnitPath))
        {
            File.Delete(UnitPath);
        }
        File.Delete(ProxyServicePaths.ReauthenticationPromptPath);
        await SystemctlAsync(["daemon-reload"], cancellationToken);
        if (result.ExitCode != 0 && !result.Error.Contains("not loaded", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Failed to uninstall the systemd user service: {result.Error.Trim()}");
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) =>
        SystemctlAsync(["start", ProxyServicePaths.ServiceName], cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) =>
        SystemctlAsync(["stop", ProxyServicePaths.ServiceName], cancellationToken);

    public Task RestartAsync(CancellationToken cancellationToken) =>
        SystemctlAsync(["restart", ProxyServicePaths.ServiceName], cancellationToken);

    public async Task<string> GetStatusAsync(CancellationToken cancellationToken)
    {
        var result = await ServiceProcessRunner.RunAsync(
            "systemctl",
            ["--user", "status", "--no-pager", ProxyServicePaths.ServiceName],
            cancellationToken,
            ignoreExitCode: true);
        return string.IsNullOrWhiteSpace(result.Output) ? result.Error.Trim() : result.Output.Trim();
    }

    internal static string CreateUnitFile(ServiceLaunchCommand launch)
    {
        var command = Quote(launch.Executable) + " " + string.Join(" ", launch.Arguments.Select(Quote));
        return $$"""
        [Unit]
        Description=Copilot Proxy API service
        After=network-online.target
        Wants=network-online.target

        [Service]
        Type=simple
        WorkingDirectory={{Quote(launch.ResolveWorkingDirectory())}}
        ExecStart={{command}}
        Restart=always
        RestartSec=5
        TimeoutStopSec=20
        StandardOutput=append:{{ProxyServicePaths.StandardOutputPath}}
        StandardError=append:{{ProxyServicePaths.StandardErrorPath}}

        [Install]
        WantedBy=default.target
        """;
    }

    private static async Task SystemctlAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        await ServiceProcessRunner.RunAsync(
            "systemctl",
            arguments.Prepend("--user"),
            cancellationToken);
    }

    private static string Quote(string value) =>
        $"\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";

    private static void ProtectUnitFile()
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(UnitPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
