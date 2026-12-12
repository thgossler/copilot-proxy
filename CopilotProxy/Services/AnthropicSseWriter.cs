// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Threading.Channels;

namespace CopilotProxy.Services;

public sealed class AnthropicSseWriter : IAsyncDisposable
{
    private readonly HttpResponse _response;
    private readonly CancellationToken _cancellationToken;
    private readonly Channel<(string EventName, string Json)> _channel;
    private readonly Task _pumpTask;
    private readonly TimeSpan _keepAliveInterval;

    public AnthropicSseWriter(HttpResponse response, CancellationToken cancellationToken, TimeSpan? keepAliveInterval = null)
    {
        _response = response;
        _cancellationToken = cancellationToken;
        _keepAliveInterval = keepAliveInterval ?? TimeSpan.FromSeconds(15);
        _channel = Channel.CreateUnbounded<(string, string)>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _pumpTask = PumpAsync();
    }

    public void Send(string eventName, object payload)
    {
        var json = JsonSerializer.Serialize(payload);
        _channel.Writer.TryWrite((eventName, json));
    }

    public void Ping()
    {
        Send("ping", new { type = "ping" });
    }

    private async Task PumpAsync()
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync(_cancellationToken))
            {
                while (_channel.Reader.TryRead(out var item))
                {
                    var payload = $"event: {item.EventName}\ndata: {item.Json}\n\n";
                    await _response.WriteAsync(payload, _cancellationToken);
                    await _response.Body.FlushAsync(_cancellationToken);
                }

                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
                idleCts.CancelAfter(_keepAliveInterval);
                try
                {
                    if (await _channel.Reader.WaitToReadAsync(idleCts.Token))
                    {
                        continue;
                    }
                    break;
                }
                catch (OperationCanceledException) when (!_cancellationToken.IsCancellationRequested)
                {
                    var pingPayload = "event: ping\ndata: {\"type\":\"ping\"}\n\n";
                    await _response.WriteAsync(pingPayload, _cancellationToken);
                    await _response.Body.FlushAsync(_cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        try { await _pumpTask; }
        catch (OperationCanceledException) { }
    }
}
