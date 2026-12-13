// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

namespace CopilotProxy.Services.BackgroundService;

internal sealed record ServiceLaunchCommand(
    string Executable,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null)
{
    public static ServiceLaunchCommand ForCurrentProcess(string[] serviceArguments)
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
        {
            throw new InvalidOperationException("The current proxy executable path could not be determined.");
        }

        if (Path.GetFileNameWithoutExtension(processPath)
            .Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var assemblyName = typeof(Program).Assembly.GetName().Name
                ?? throw new InvalidOperationException("The current proxy assembly name could not be determined.");
            var assemblyPath = Path.Combine(AppContext.BaseDirectory, $"{assemblyName}.dll");
            return new ServiceLaunchCommand(
                processPath,
                [assemblyPath, .. serviceArguments],
                AppContext.BaseDirectory);
        }

        return new ServiceLaunchCommand(
            processPath,
            serviceArguments,
            Path.GetDirectoryName(processPath));
    }

    public string ResolveWorkingDirectory() =>
        WorkingDirectory ?? Path.GetDirectoryName(Executable) ?? Directory.GetCurrentDirectory();

    public string ToDisplayString()
    {
        return string.Join(" ", Arguments.Prepend(Executable).Select(QuoteForDisplay));
    }

    private static string QuoteForDisplay(string value)
    {
        return value.Any(char.IsWhiteSpace) || value.Contains('"')
            ? $"\"{value.Replace("\"", "\\\"")}\""
            : value;
    }
}
