// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace CopilotProxy.Services;

public sealed class ProxyConsoleFormatter : ConsoleFormatter
{
    public const string FormatterName = "proxy-single-line";

    public ProxyConsoleFormatter()
        : base(FormatterName)
    {
    }

    public override void Write<TState>(
        in LogEntry<TState> logEntry,
        IExternalScopeProvider? scopeProvider,
        TextWriter textWriter)
    {
        var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception) ?? string.Empty;
        var exception = logEntry.Exception?.ToString();
        var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        var level = GetLevelName(logEntry.LogLevel);
        var eventId = logEntry.EventId.Id == 0 ? string.Empty : $"[{logEntry.EventId.Id}]";

        textWriter.Write(timestamp);
        textWriter.Write(" [");
        textWriter.Write(Environment.CurrentManagedThreadId);
        textWriter.Write("] ");
        if (ShouldUseColors())
        {
            textWriter.Write(GetLevelColor(logEntry.LogLevel));
            textWriter.Write(level);
            textWriter.Write("\u001b[0m");
        }
        else
        {
            textWriter.Write(level);
        }
        textWriter.Write(": ");
        textWriter.Write(logEntry.Category);
        textWriter.Write(eventId);
        textWriter.Write(' ');
        textWriter.Write(EscapeLineBreaks(message));
        if (!string.IsNullOrEmpty(exception))
        {
            textWriter.Write(" | exception=");
            textWriter.Write(EscapeLineBreaks(exception));
        }
        textWriter.WriteLine();
    }

    private static string GetLevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERROR",
        LogLevel.Critical => "CRITICAL",
        _ => "NONE"
    };

    private static bool ShouldUseColors() =>
        !Console.IsOutputRedirected &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));

    private static string GetLevelColor(LogLevel level) => level switch
    {
        LogLevel.Trace => "\u001b[90m",
        LogLevel.Debug => "\u001b[36m",
        LogLevel.Information => "\u001b[32m",
        LogLevel.Warning => "\u001b[33m",
        LogLevel.Error => "\u001b[31m",
        LogLevel.Critical => "\u001b[1;31m",
        _ => "\u001b[0m"
    };

    private static string EscapeLineBreaks(string value) =>
        value.Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
}
