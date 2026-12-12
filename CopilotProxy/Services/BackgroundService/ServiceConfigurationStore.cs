// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace CopilotProxy.Services.BackgroundService;

/// <summary>
/// Stores the user-scoped server configuration consumed by an installed background service.
/// </summary>
internal static class ServiceConfigurationStore
{
    public static Task SaveAsync(
        ProxyOptions options,
        CancellationToken cancellationToken) =>
        SaveAsync(options, ProxyServicePaths.ConfigurationPath, cancellationToken);

    internal static async Task SaveAsync(
        ProxyOptions options,
        string path,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (File.Create(temporaryPath, 1, FileOptions.None))
            {
            }
            ProtectFile(temporaryPath);

            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.Open,
                FileAccess.Write,
                FileShare.None))
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    options,
                    JsonOptions,
                    cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporaryPath);
            throw;
        }
    }

    public static Task<ProxyOptions> LoadAsync(CancellationToken cancellationToken) =>
        LoadAsync(ProxyServicePaths.ConfigurationPath, cancellationToken);

    internal static async Task<ProxyOptions> LoadAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new InvalidOperationException(
                "The proxy background service is not installed. Run 'service install' first.");
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<ProxyOptions>(
            stream,
            JsonOptions,
            cancellationToken) ?? throw new InvalidOperationException(
                "The saved background-service configuration is invalid.");
    }

    private static void ProtectFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var owner = WindowsIdentity.GetCurrent().User ??
                throw new InvalidOperationException("The current Windows user SID could not be determined.");
            var security = new FileSecurity();
            security.SetOwner(owner);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                owner,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
}
