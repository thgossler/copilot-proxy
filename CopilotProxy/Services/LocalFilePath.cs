// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

namespace CopilotProxy.Services;

/// <summary>
/// Converts file URIs into native drive, UNC, or Unix paths for local attachments.
/// </summary>
internal static class LocalFilePath
{
    public static string FromUri(string value, bool isWindows = false)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase))
        {
            throw new UriFormatException("The value is not an absolute file URI.");
        }

        var path = uri.LocalPath;
        if (!isWindows)
        {
            return path;
        }

        if (!string.IsNullOrWhiteSpace(uri.Host) &&
            !string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            var uncPath = Uri.UnescapeDataString(uri.AbsolutePath).Replace('/', '\\').TrimStart('\\');
            return $"\\\\{uri.Host}\\{uncPath}";
        }

        if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            path = Uri.UnescapeDataString(uri.AbsolutePath);
        }

        if (path.Length >= 3 && path[0] == '/' && char.IsLetter(path[1]) && path[2] == ':')
        {
            path = path[1..];
        }

        return path.Replace('/', '\\');
    }
}
