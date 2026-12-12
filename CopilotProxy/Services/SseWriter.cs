// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Threading.Channels;

namespace CopilotProxy.Services;

public sealed class SseWriter : IProgress<string>, IAsyncDisposable
{
    private readonly HttpResponse _response;
    private readonly CancellationToken _cancellationToken;
    private readonly Func<string, string> _formatter;
    private readonly Channel<string> _channel;
    private readonly Task _pumpTask;
    private readonly TimeSpan _keepAliveInterval;
    private readonly string? _keepAlivePayload;

    public SseWriter(
        HttpResponse response,
        CancellationToken cancellationToken,
        Func<string, string> formatter,
        TimeSpan? keepAliveInterval = null,
        string? keepAlivePayload = null)
    {
        _response = response;
        _cancellationToken = cancellationToken;
        _formatter = formatter;
        _keepAliveInterval = keepAliveInterval ?? TimeSpan.Zero;
        _keepAlivePayload = keepAlivePayload;
        _channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _pumpTask = PumpAsync();
    }

    public void Report(string value)
    {
        _channel.Writer.TryWrite(value);
    }

    public ValueTask WriteRawAsync(string raw)
    {
        return new ValueTask(_response.WriteAsync(raw, _cancellationToken).ContinueWith(
            _ => _response.Body.FlushAsync(_cancellationToken),
            TaskContinuationOptions.OnlyOnRanToCompletion).Unwrap());
    }

    private async Task PumpAsync()
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync(_cancellationToken))
            {
                while (_channel.Reader.TryRead(out var value))
                {
                    var payload = _formatter(value);
                    await _response.WriteAsync(payload, _cancellationToken);
                    await _response.Body.FlushAsync(_cancellationToken);
                }

                if (_keepAliveInterval > TimeSpan.Zero && _keepAlivePayload is not null)
                {
                    await IdleWaitAsync();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // expected during shutdown
        }
    }

    private async Task IdleWaitAsync()
    {
        while (true)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
            cts.CancelAfter(_keepAliveInterval);
            try
            {
                if (await _channel.Reader.WaitToReadAsync(cts.Token))
                {
                    return;
                }
                return;
            }
            catch (OperationCanceledException) when (!_cancellationToken.IsCancellationRequested)
            {
                await _response.WriteAsync(_keepAlivePayload!, _cancellationToken);
                await _response.Body.FlushAsync(_cancellationToken);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        try
        {
            await _pumpTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    public static string ToSseJson(object payload)
    {
        return $"data: {JsonSerializer.Serialize(payload)}\n\n";
    }
}
