// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CopilotProxy.Services;

internal sealed class OwnedCopilotRuntimeProcesses : IDisposable
{
    private readonly string _runtimeDirectory;
    private readonly Dictionary<ProcessIdentity, Process> _ownedProcesses = new();
    private HashSet<ProcessIdentity>? _baseline;

    public OwnedCopilotRuntimeProcesses()
        : this(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "runtimes",
            RuntimeInformation.RuntimeIdentifier,
            "native")))
    {
    }

    internal OwnedCopilotRuntimeProcesses(string runtimeDirectory)
    {
        _runtimeDirectory = TrimDirectory(runtimeDirectory);
    }

    public void CaptureBaseline()
    {
        _baseline ??= CaptureProcesses()
            .Select(candidate => candidate.Identity)
            .ToHashSet();
    }

    public void CaptureStartedProcesses()
    {
        CaptureBaseline();
        foreach (var candidate in CaptureProcesses())
        {
            if (_baseline!.Contains(candidate.Identity) ||
                !_ownedProcesses.TryAdd(candidate.Identity, candidate.Process))
            {
                candidate.Process.Dispose();
            }
        }
    }

    public void StopOwnedProcesses()
    {
        CaptureStartedProcesses();
        foreach (var process in _ownedProcesses.Values)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
            finally
            {
                process.Dispose();
            }
        }
        _ownedProcesses.Clear();
    }

    internal static bool IsOwnedRuntime(
        string executablePath,
        ProcessIdentity identity,
        string runtimeDirectory,
        IReadOnlySet<ProcessIdentity> baseline)
    {
        if (baseline.Contains(identity))
        {
            return false;
        }

        var normalizedExecutable = Path.GetFullPath(executablePath);
        var normalizedDirectory = TrimDirectory(runtimeDirectory) + Path.DirectorySeparatorChar;
        return normalizedExecutable.StartsWith(
                normalizedDirectory,
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal) &&
            Path.GetFileNameWithoutExtension(normalizedExecutable).Equals(
                "copilot-runtime",
                StringComparison.OrdinalIgnoreCase);
    }

    private List<CandidateProcess> CaptureProcesses()
    {
        var candidates = new List<CandidateProcess>();
        foreach (var process in Process.GetProcessesByName("copilot-runtime"))
        {
            try
            {
                var executablePath = process.MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(executablePath))
                {
                    process.Dispose();
                    continue;
                }

                var identity = new ProcessIdentity(process.Id, process.StartTime.ToFileTimeUtc());
                if (IsOwnedRuntime(executablePath, identity, _runtimeDirectory, _baseline ?? new HashSet<ProcessIdentity>()))
                {
                    candidates.Add(new CandidateProcess(identity, process));
                }
                else
                {
                    process.Dispose();
                }
            }
            catch (InvalidOperationException)
            {
                process.Dispose();
            }
            catch (System.ComponentModel.Win32Exception)
            {
                process.Dispose();
            }
        }

        return candidates;
    }

    private static string TrimDirectory(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public void Dispose()
    {
        foreach (var process in _ownedProcesses.Values)
        {
            process.Dispose();
        }
        _ownedProcesses.Clear();
    }

    internal readonly record struct ProcessIdentity(int Id, long StartTimeUtc);
    private sealed record CandidateProcess(ProcessIdentity Identity, Process Process);
}
