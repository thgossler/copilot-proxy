// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

namespace CopilotProxy.Services;

/// <summary>
/// Expands user-relative paths without relying on shell-specific behavior.
/// </summary>
internal static class PlatformPath
{
    public static string ExpandUserPath(string value, string? userProfile = null)
    {
        if (value == "~")
        {
            return GetUserProfile(userProfile);
        }

        if (value.Length >= 2 && value[0] == '~' && (value[1] == '/' || value[1] == '\\'))
        {
            var profile = GetUserProfile(userProfile);
            return Path.Combine(profile, value[2..].Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
        }

        return value;
    }

    public static string GetFullPath(string value)
    {
        return Path.GetFullPath(ExpandUserPath(value));
    }

    internal static string GetUserProfilePath() => GetUserProfile(null);

    public static string ResolveCommandPath(string value)
    {
        var expanded = ExpandUserPath(value);
        if (expanded.StartsWith('~') ||
            Path.IsPathRooted(expanded) ||
            expanded.Contains(Path.DirectorySeparatorChar) ||
            expanded.Contains(Path.AltDirectorySeparatorChar))
        {
            return Path.GetFullPath(expanded);
        }

        return expanded;
    }

    private static string GetUserProfile(string? suppliedProfile)
    {
        var profile = suppliedProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(profile))
        {
            throw new InvalidOperationException("The current operating system did not provide a user profile directory.");
        }
        return profile;
    }
}
