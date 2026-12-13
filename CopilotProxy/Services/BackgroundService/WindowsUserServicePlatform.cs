// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Security;
using System.Xml;
using System.Xml.Linq;

namespace CopilotProxy.Services.BackgroundService;

internal sealed class WindowsUserServicePlatform : IProxyServicePlatform
{
    public static string TaskXmlPath => Path.Combine(ProxyServicePaths.DirectoryPath, "windows-task.xml");

    public async Task InstallAsync(ServiceLaunchCommand launch, CancellationToken cancellationToken)
    {
        ProxyServicePaths.EnsureDirectory();
        await File.WriteAllTextAsync(
            ProxyServicePaths.WindowsLauncherScriptPath,
            CreateHiddenLauncherScript(launch),
            cancellationToken);
        await File.WriteAllTextAsync(TaskXmlPath, CreateTaskXml(launch), cancellationToken);
        await RunSchtasksAsync(
            ["/Create", "/TN", ProxyServicePaths.WindowsTaskName, "/XML", TaskXmlPath, "/F"],
            cancellationToken);
        await StartAsync(cancellationToken);
    }

    public async Task UninstallAsync(CancellationToken cancellationToken)
    {
        await RunSchtasksAsync(
            ["/Delete", "/TN", ProxyServicePaths.WindowsTaskName, "/F"],
            cancellationToken,
            ignoreExitCode: true);
        File.Delete(TaskXmlPath);
        File.Delete(ProxyServicePaths.WindowsLauncherScriptPath);
        File.Delete(ProxyServicePaths.ServiceProcessPath);
        File.Delete(ProxyServicePaths.ServiceStopRequestPath);
        File.Delete(ProxyServicePaths.ReauthenticationPromptPath);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        File.Delete(ProxyServicePaths.ServiceStopRequestPath);
        await RunSchtasksAsync(["/Run", "/TN", ProxyServicePaths.WindowsTaskName], cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        ProxyServicePaths.EnsureDirectory();
        await File.WriteAllTextAsync(
            ProxyServicePaths.ServiceStopRequestPath,
            Environment.ProcessId.ToString(),
            cancellationToken);

        var processIdentity = ReadCurrentProcessMarker();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            while (processIdentity != null && IsAlive(processIdentity.Value) &&
                !timeout.IsCancellationRequested)
            {
                await Task.Delay(250, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }

        if (processIdentity != null && TryGetProcess(processIdentity.Value, out var process))
        {
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
            finally
            {
                process.Dispose();
            }
        }

        await RunSchtasksAsync(
            ["/End", "/TN", ProxyServicePaths.WindowsTaskName],
            cancellationToken,
            ignoreExitCode: true);
        File.Delete(ProxyServicePaths.ServiceProcessPath);
        File.Delete(ProxyServicePaths.ServiceStopRequestPath);
    }

    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        await StopAsync(cancellationToken);
        await StartAsync(cancellationToken);
    }

    public async Task<string> GetStatusAsync(CancellationToken cancellationToken)
    {
        var result = await ServiceProcessRunner.RunAsync(
            "schtasks.exe",
            ["/Query", "/TN", ProxyServicePaths.WindowsTaskName, "/V", "/FO", "LIST"],
            cancellationToken,
            ignoreExitCode: true);
        return result.ExitCode == 0
            ? result.Output.Trim()
            : $"Not installed ({result.Error.Trim()})";
    }

    internal static string CreateTaskXml(ServiceLaunchCommand launch)
    {
        XNamespace task = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var document = new XDocument(
            new XElement(task + "Task",
                new XAttribute("version", "1.4"),
                new XElement(task + "RegistrationInfo",
                    new XElement(task + "Description", "Runs Copilot Proxy as the current user."),
                    new XElement(task + "Author", "Thomas Gossler")),
                new XElement(task + "Triggers",
                    new XElement(task + "LogonTrigger",
                        new XElement(task + "Enabled", "true"),
                        new XElement(task + "Delay", "PT10S"))),
                new XElement(task + "Principals",
                    new XElement(task + "Principal",
                        new XAttribute("id", "Author"),
                        new XElement(task + "LogonType", "InteractiveToken"),
                        new XElement(task + "RunLevel", "LeastPrivilege"))),
                new XElement(task + "Settings",
                    new XElement(task + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(task + "DisallowStartIfOnBatteries", "false"),
                    new XElement(task + "StopIfGoingOnBatteries", "false"),
                    new XElement(task + "AllowHardTerminate", "true"),
                    new XElement(task + "StartWhenAvailable", "true"),
                    new XElement(task + "RunOnlyIfNetworkAvailable", "false"),
                    new XElement(task + "IdleSettings",
                        new XElement(task + "StopOnIdleEnd", "false"),
                        new XElement(task + "RestartOnIdle", "false")),
                    new XElement(task + "AllowStartOnDemand", "true"),
                    new XElement(task + "Enabled", "true"),
                    new XElement(task + "Hidden", "false"),
                    new XElement(task + "ExecutionTimeLimit", "PT0S"),
                    new XElement(task + "Priority", "7"),
                    new XElement(task + "RestartOnFailure",
                        new XElement(task + "Interval", "PT1M"),
                        new XElement(task + "Count", "999"))),
                new XElement(task + "Actions",
                    new XAttribute("Context", "Author"),
                    new XElement(task + "Exec",
                        new XElement(task + "Command", "wscript.exe"),
                        new XElement(task + "Arguments", Quote(ProxyServicePaths.WindowsLauncherScriptPath)),
                        new XElement(task + "WorkingDirectory", launch.ResolveWorkingDirectory())))));

        using var text = new StringWriter();
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings
        {
            Indent = true,
            OmitXmlDeclaration = false
        }))
        {
            document.Save(writer);
        }
        return text.ToString();
    }

    internal static string CreateHiddenLauncherScript(ServiceLaunchCommand launch)
    {
        var command = string.Join(" ", launch.Arguments.Prepend(launch.Executable).Select(QuoteVbScript));
        return $"Set shell = CreateObject(\"WScript.Shell\"){Environment.NewLine}" +
            $"shell.CurrentDirectory = \"{launch.ResolveWorkingDirectory().Replace("\"", "\"\"")}\"{Environment.NewLine}" +
            $"shell.Run \"{command}\", 0, True{Environment.NewLine}";
    }

    internal static void WriteCurrentProcessMarker()
    {
        using var process = Process.GetCurrentProcess();
        ProxyServicePaths.EnsureDirectory();
        File.WriteAllText(
            ProxyServicePaths.ServiceProcessPath,
            $"{process.Id}{Environment.NewLine}{process.StartTime.ToFileTimeUtc()}");
    }

    internal static void ClearCurrentProcessMarker()
    {
        var current = new ServiceProcessIdentity(
            Environment.ProcessId,
            Process.GetCurrentProcess().StartTime.ToFileTimeUtc());
        var marker = ReadCurrentProcessMarker();
        if (marker == current)
        {
            File.Delete(ProxyServicePaths.ServiceProcessPath);
        }
    }

    private static ServiceProcessIdentity? ReadCurrentProcessMarker()
    {
        try
        {
            var values = File.ReadAllLines(ProxyServicePaths.ServiceProcessPath);
            return values.Length == 2 &&
                int.TryParse(values[0], out var processId) &&
                long.TryParse(values[1], out var startTime)
                ? new ServiceProcessIdentity(processId, startTime)
                : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsAlive(ServiceProcessIdentity identity) =>
        TryGetProcess(identity, out var process, dispose: true);

    private static bool TryGetProcess(
        ServiceProcessIdentity identity,
        out Process process,
        bool dispose = false)
    {
        try
        {
            process = Process.GetProcessById(identity.Id);
            if (process.HasExited || process.StartTime.ToFileTimeUtc() != identity.StartTime)
            {
                process.Dispose();
                process = null!;
                return false;
            }

            if (dispose)
            {
                process.Dispose();
            }
            return true;
        }
        catch (ArgumentException)
        {
            process = null!;
            return false;
        }
        catch (InvalidOperationException)
        {
            process = null!;
            return false;
        }
    }

    private static Task RunSchtasksAsync(
        IEnumerable<string> arguments,
        CancellationToken cancellationToken,
        bool ignoreExitCode = false) =>
        ServiceProcessRunner.RunAsync(
            "schtasks.exe",
            arguments,
            cancellationToken,
            ignoreExitCode);

    private static string Quote(string value) =>
        $"\"{value.Replace("\"", "\\\"")}\"";

    private static string QuoteVbScript(string value) =>
        $"\"\"{value.Replace("\"", "\"\"")}\"\"";

    private readonly record struct ServiceProcessIdentity(int Id, long StartTime);
}
