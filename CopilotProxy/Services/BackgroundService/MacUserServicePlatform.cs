// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Xml;

namespace CopilotProxy.Services.BackgroundService;

internal sealed class MacUserServicePlatform : IProxyServicePlatform
{
    public static string PlistPath => Path.Combine(
        PlatformPath.GetUserProfilePath(),
        "Library",
        "LaunchAgents",
        $"{ProxyServicePaths.MacLabel}.plist");

    public async Task InstallAsync(ServiceLaunchCommand launch, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PlistPath)!);
        await File.WriteAllTextAsync(PlistPath, CreatePlist(launch), cancellationToken);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(PlistPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        await ServiceProcessRunner.RunAsync("launchctl", ["unload", PlistPath], cancellationToken, ignoreExitCode: true);
        await ServiceProcessRunner.RunAsync("launchctl", ["load", "-w", PlistPath], cancellationToken);
        await StartAsync(cancellationToken);
    }

    public async Task UninstallAsync(CancellationToken cancellationToken)
    {
        await ServiceProcessRunner.RunAsync("launchctl", ["unload", PlistPath], cancellationToken, ignoreExitCode: true);
        File.Delete(PlistPath);
        File.Delete(ProxyServicePaths.ReauthenticationPromptPath);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await ServiceProcessRunner.RunAsync(
            "launchctl",
            ["start", ProxyServicePaths.MacLabel],
            cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await ServiceProcessRunner.RunAsync(
            "launchctl",
            ["stop", ProxyServicePaths.MacLabel],
            cancellationToken);
    }

    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        await StopAsync(cancellationToken);
        await StartAsync(cancellationToken);
    }

    public async Task<string> GetStatusAsync(CancellationToken cancellationToken)
    {
        var result = await ServiceProcessRunner.RunAsync(
            "launchctl",
            ["list", ProxyServicePaths.MacLabel],
            cancellationToken,
            ignoreExitCode: true);
        return result.ExitCode == 0
            ? result.Output.Trim()
            : $"Not running ({result.Error.Trim()})";
    }

    internal static string CreatePlist(ServiceLaunchCommand launch)
    {
        var settings = new XmlWriterSettings
        {
            Indent = true,
            OmitXmlDeclaration = false
        };
        using var text = new StringWriter();
        using (var xml = XmlWriter.Create(text, settings))
        {
            xml.WriteStartDocument();
            xml.WriteStartElement("plist");
            xml.WriteAttributeString("version", "1.0");
            xml.WriteStartElement("dict");
            WriteString(xml, "Label", ProxyServicePaths.MacLabel);
            xml.WriteElementString("key", "ProgramArguments");
            xml.WriteStartElement("array");
            foreach (var argument in launch.Arguments.Prepend(launch.Executable))
            {
                xml.WriteElementString("string", argument);
            }
            xml.WriteEndElement();
            WriteBoolean(xml, "RunAtLoad", true);
            WriteBoolean(xml, "KeepAlive", true);
            WriteString(xml, "ProcessType", "Interactive");
            WriteString(xml, "WorkingDirectory", launch.ResolveWorkingDirectory());
            WriteString(xml, "StandardOutPath", ProxyServicePaths.StandardOutputPath);
            WriteString(xml, "StandardErrorPath", ProxyServicePaths.StandardErrorPath);
            xml.WriteEndElement();
            xml.WriteEndElement();
        }

        return text.ToString();
    }

    private static void WriteString(XmlWriter xml, string key, string value)
    {
        xml.WriteElementString("key", key);
        xml.WriteElementString("string", value);
    }

    private static void WriteBoolean(XmlWriter xml, string key, bool value)
    {
        xml.WriteElementString("key", key);
        xml.WriteStartElement(value ? "true" : "false");
        xml.WriteEndElement();
    }
}
