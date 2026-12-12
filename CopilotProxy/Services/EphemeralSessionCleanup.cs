// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using Microsoft.Copilot;
using Microsoft.Extensions.Logging;

namespace CopilotProxy.Services;

/// <summary>
/// Deletes proxy-owned sessions and then detaches the SDK object so proxy requests do not enter shared history.
/// </summary>
internal sealed class EphemeralSessionCleanup : IAsyncDisposable
{
    private readonly CopilotClient _client;
    private readonly CopilotSession _session;
    private readonly ILogger _logger;

    public EphemeralSessionCleanup(CopilotClient client, CopilotSession session, ILogger logger)
    {
        _client = client;
        _session = session;
        _logger = logger;
    }

    public async ValueTask DisposeAsync()
    {
        Exception? cleanupFailure = null;
        try
        {
            await _client.DeleteSessionAsync(_session.SessionId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            cleanupFailure = ex;
            _logger.LogError(ex, "Failed to delete ephemeral Copilot session {SessionId}.", _session.SessionId);
        }

        try
        {
            await _session.DisposeAsync();
        }
        catch (Exception ex) when (cleanupFailure == null)
        {
            cleanupFailure = ex;
            _logger.LogError(ex, "Failed to dispose ephemeral Copilot session {SessionId}.", _session.SessionId);
        }

        if (cleanupFailure != null)
        {
            throw new IOException("Failed to remove the ephemeral Copilot session.", cleanupFailure);
        }
    }
}
