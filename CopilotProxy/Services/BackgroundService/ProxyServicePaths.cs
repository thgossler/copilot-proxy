// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

namespace CopilotProxy.Services.BackgroundService;

internal static class ProxyServicePaths
{
    public const string ServiceName = "copilot-proxy";
    public const string WindowsTaskName = "CopilotProxy";
    public const string MacLabel = "com.thomasgossler.copilot-proxy";

    public static string RootDirectory => Path.Combine(
        PlatformPath.GetUserProfilePath(),
        ".copilot-proxy");

    public static string DirectoryPath => Path.Combine(RootDirectory, "service");
    public static string ConfigurationPath => Path.Combine(DirectoryPath, "service-options.json");
    public static string StandardOutputPath => Path.Combine(DirectoryPath, "stdout.log");
    public static string StandardErrorPath => Path.Combine(DirectoryPath, "stderr.log");
    public static string WindowsLauncherScriptPath => Path.Combine(DirectoryPath, "launch-hidden.vbs");
    public static string ServiceProcessPath => Path.Combine(DirectoryPath, "service-process.txt");
    public static string ServiceStopRequestPath => Path.Combine(DirectoryPath, "stop-request.txt");
    public static string ReauthenticationScriptPath => Path.Combine(
        DirectoryPath,
        OperatingSystem.IsWindows() ? "reauth.cmd" : "reauth.sh");
    public static string ReauthenticationPromptPath =>
        Path.Combine(DirectoryPath, "reauth-prompt.txt");

    public static void EnsureDirectory()
    {
        Directory.CreateDirectory(DirectoryPath);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                DirectoryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
