// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

namespace CopilotProxy.Services.BackgroundService;

/// <summary>
/// Installs and controls the proxy as a per-user background task on supported operating systems.
/// </summary>
internal sealed class ProxyServiceManager
{
    private readonly IProxyServicePlatform _platform;

    public ProxyServiceManager()
        : this(CreatePlatform())
    {
    }

    internal ProxyServiceManager(IProxyServicePlatform platform)
    {
        _platform = platform;
    }

    public async Task InstallAsync(ProxyOptions options, CancellationToken cancellationToken)
    {
        options.Service.Managed = true;
        CopilotRuntimeConfiguration.ValidateConfiguration(options);
        await ServiceConfigurationStore.SaveAsync(options, cancellationToken);
        var launch = ServiceLaunchCommand.ForCurrentProcess([
            "service",
            "run",
            "--config",
            ProxyServicePaths.ConfigurationPath
        ]);
        try
        {
            await _platform.InstallAsync(launch, cancellationToken);
        }
        catch
        {
            Console.Error.WriteLine(
                $"The service definition was not fully installed. The saved server configuration remains at '{ProxyServicePaths.ConfigurationPath}'.");
            throw;
        }
    }

    public Task UninstallAsync(CancellationToken cancellationToken) =>
        _platform.UninstallAsync(cancellationToken);

    public Task StartAsync(CancellationToken cancellationToken) =>
        _platform.StartAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) =>
        _platform.StopAsync(cancellationToken);

    public Task RestartAsync(CancellationToken cancellationToken) =>
        _platform.RestartAsync(cancellationToken);

    public Task<string> GetStatusAsync(CancellationToken cancellationToken) =>
        _platform.GetStatusAsync(cancellationToken);

    internal static Task<ProxyOptions> ResolveInstallOptionsAsync(
        ProxyOptions requested,
        bool reuseServiceConfig,
        bool replaceAutoRouting,
        bool enableTls,
        CancellationToken cancellationToken) =>
        ResolveInstallOptionsAsync(
            requested,
            reuseServiceConfig,
            replaceAutoRouting,
            enableTls,
            ProxyServicePaths.ConfigurationPath,
            cancellationToken);

    internal static async Task<ProxyOptions> ResolveInstallOptionsAsync(
        ProxyOptions requested,
        bool reuseServiceConfig,
        bool replaceAutoRouting,
        bool enableTls,
        string serviceConfigPath,
        CancellationToken cancellationToken)
    {
        if (!reuseServiceConfig || !File.Exists(serviceConfigPath))
        {
            return requested;
        }

        var saved = await ServiceConfigurationStore.LoadAsync(serviceConfigPath, cancellationToken);
        if (replaceAutoRouting)
        {
            saved.AutoRouting = requested.AutoRouting;
        }
        if (enableTls)
        {
            saved.Tls.Enabled = true;
        }
        return saved;
    }

    public static async Task<ProxyOptions> LoadAsync(
        string? path,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            Path.GetFullPath(path) == ProxyServicePaths.ConfigurationPath)
        {
            return await ServiceConfigurationStore.LoadAsync(cancellationToken);
        }

        throw new ArgumentException(
            "Service runtime configuration must use the protected per-user service-options.json path.",
            nameof(path));
    }

    public static IProxyServicePlatform CreatePlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsUserServicePlatform();
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacUserServicePlatform();
        }

        if (OperatingSystem.IsLinux())
        {
            return new LinuxUserServicePlatform();
        }

        throw new PlatformNotSupportedException(
            "Background service installation is currently supported on Windows, macOS, and Linux.");
    }
}
