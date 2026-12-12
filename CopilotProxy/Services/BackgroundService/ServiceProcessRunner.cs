// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Text;

namespace CopilotProxy.Services.BackgroundService;

internal sealed record ServiceProcessResult(int ExitCode, string Output, string Error);

internal static class ServiceProcessRunner
{
    public static async Task<ServiceProcessResult> RunAsync(
        string executable,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken,
        bool ignoreExitCode = false)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start service command '{executable}'.");
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await outputTask;
        var error = await errorTask;
        if (!ignoreExitCode && process.ExitCode != 0)
        {
            var message = new StringBuilder()
                .Append($"Service command '{executable}' failed with exit code {process.ExitCode}.");
            if (!string.IsNullOrWhiteSpace(error))
            {
                message.Append(' ').Append(error.Trim());
            }

            throw new InvalidOperationException(message.ToString());
        }

        return new ServiceProcessResult(process.ExitCode, output, error);
    }
}
