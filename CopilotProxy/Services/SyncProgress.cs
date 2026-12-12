// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

namespace CopilotProxy.Services;

/// <summary>
/// IProgress implementation that runs the callback synchronously on the reporting thread,
/// preserving event ordering across multiple progress reporters.
/// </summary>
public sealed class SyncProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    public SyncProgress(Action<T> handler) { _handler = handler; }
    public void Report(T value) => _handler(value);
}
