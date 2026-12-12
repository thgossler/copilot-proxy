// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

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
    }

    public Task StartAsync(CancellationToken cancellationToken) =>
        RunSchtasksAsync(["/Run", "/TN", ProxyServicePaths.WindowsTaskName], cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) =>
        RunSchtasksAsync(["/End", "/TN", ProxyServicePaths.WindowsTaskName], cancellationToken);

    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        await RunSchtasksAsync(
            ["/End", "/TN", ProxyServicePaths.WindowsTaskName],
            cancellationToken,
            ignoreExitCode: true);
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
                        new XElement(task + "Command", launch.Executable),
                        new XElement(task + "Arguments", string.Join(" ", launch.Arguments.Select(Quote))),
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
}
