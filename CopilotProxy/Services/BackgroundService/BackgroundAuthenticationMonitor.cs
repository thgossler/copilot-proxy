// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;

namespace CopilotProxy.Services.BackgroundService;

/// <summary>
/// Periodically checks managed-service authentication and initiates visible user recovery.
/// </summary>
internal sealed class BackgroundAuthenticationMonitor : IAsyncDisposable
{
    private readonly ICopilotBackend _backend;
    private readonly ProxyOptions _options;
    private readonly ILogger _logger;
    private readonly Func<CancellationToken, Task> _requestReauthenticationAsync;
    private Task? _monitorTask;

    public BackgroundAuthenticationMonitor(
        ICopilotBackend backend,
        ProxyOptions options,
        ILogger logger)
        : this(
            backend,
            options,
            logger,
            new InteractiveReauthenticationPrompt(options, logger).RequestAsync)
    {
    }

    internal BackgroundAuthenticationMonitor(
        ICopilotBackend backend,
        ProxyOptions options,
        ILogger logger,
        Func<CancellationToken, Task> requestReauthenticationAsync)
    {
        _backend = backend;
        _options = options;
        _logger = logger;
        _requestReauthenticationAsync = requestReauthenticationAsync;
    }

    public void Start(CancellationToken cancellationToken)
    {
        if (!ShouldMonitor(_options))
        {
            return;
        }

        _monitorTask = MonitorAsync(cancellationToken);
    }

    internal static bool ShouldMonitor(ProxyOptions options) =>
        options.Service.Managed &&
        !options.Custom.IsConfigured;

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        var intervalMinutes = Math.Clamp(_options.Service.AuthenticationCheckMinutes, 1, 60);
        var interval = TimeSpan.FromMinutes(intervalMinutes);
        var consecutiveFailures = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var status = await _backend.GetAuthenticationStatusAsync(cancellationToken);
                if (status.IsAuthenticated)
                {
                    consecutiveFailures = 0;
                    _logger.LogDebug(
                        "Copilot authentication is active for {Login} on {Host}.",
                        status.Login ?? "unknown user",
                        status.Host ?? "configured host");
                }
                else
                {
                    _logger.LogWarning(
                        "Copilot authentication is unavailable: {Status}. Re-authentication is required.",
                        status.StatusMessage ?? "not authenticated");
                    await _requestReauthenticationAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                consecutiveFailures++;
                if (consecutiveFailures >= 2)
                {
                    _logger.LogWarning(
                        exception,
                        "Copilot authentication health checks have failed repeatedly; prompting for re-authentication.");
                    await _requestReauthenticationAsync(cancellationToken);
                    consecutiveFailures = 0;
                }
                else
                {
                    _logger.LogDebug(exception, "Copilot authentication health check failed; retrying on the next interval.");
                }
            }

            try
            {
                await Task.Delay(interval, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_monitorTask == null)
        {
            return;
        }

        try
        {
            await _monitorTask;
        }
        catch (OperationCanceledException)
        {
        }
    }
}
