// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;

namespace CopilotProxy.Services;

/// <summary>
/// Enforces an optional shared access key for API requests exposed beyond loopback.
/// </summary>
public static class AccessKeyGuard
{
    public static bool RequiresAuthentication(HttpContext context, string? accessKey)
    {
        return !string.IsNullOrWhiteSpace(accessKey) &&
            context.Request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase) &&
            !HttpMethods.IsOptions(context.Request.Method);
    }

    public static bool IsAuthorized(HttpRequest request, string accessKey)
    {
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(accessKey));
        foreach (var headerValue in request.Headers.Authorization)
        {
            if (headerValue != null && TryBearerValue(headerValue, out var bearerValue) &&
                FixedTimeEquals(bearerValue, expected))
            {
                return true;
            }
        }

        foreach (var headerValue in request.Headers["x-api-key"])
        {
            if (headerValue != null && FixedTimeEquals(headerValue, expected))
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<bool> RejectUnauthorizedAsync(
        HttpContext context,
        string? accessKey)
    {
        if (!RequiresAuthentication(context, accessKey) || IsAuthorized(context.Request, accessKey!))
        {
            return false;
        }

        context.Response.Headers.WWWAuthenticate = "Bearer";
        var error = new ApiException(
            StatusCodes.Status401Unauthorized,
            "invalid_api_key",
            "A valid proxy access key is required.",
            "authentication_error");
        await ApiErrorResponder
            .ToResult(error, ApiErrorResponder.DetectStyle(context.Request))
            .ExecuteAsync(context);
        return true;
    }

    private static bool TryBearerValue(string authorization, out string value)
    {
        const string prefix = "Bearer ";
        if (authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            authorization.Length > prefix.Length)
        {
            value = authorization[prefix.Length..].Trim();
            return value.Length > 0;
        }

        value = string.Empty;
        return false;
    }

    private static bool FixedTimeEquals(string value, byte[] expected)
    {
        var candidate = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return CryptographicOperations.FixedTimeEquals(candidate, expected);
    }
}
