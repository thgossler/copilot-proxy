// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

namespace CopilotProxy.Services.BackgroundService;

internal interface IProxyServicePlatform
{
    Task InstallAsync(ServiceLaunchCommand launch, CancellationToken cancellationToken);
    Task UninstallAsync(CancellationToken cancellationToken);
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
    Task RestartAsync(CancellationToken cancellationToken);
    Task<string> GetStatusAsync(CancellationToken cancellationToken);
}
