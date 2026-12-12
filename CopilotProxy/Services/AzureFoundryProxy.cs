// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

namespace CopilotProxy.Services;

public interface IAzureFoundryProxy
{
    bool IsEnabled { get; }
    IReadOnlyCollection<string> Deployments { get; }
    bool CanRoute(string? model);
    Task ProxyAsync(HttpContext context, string subPath, string deployment, string rawBody, CancellationToken cancellationToken);
}

public sealed class AzureFoundryProxy : IAzureFoundryProxy
{
    private static readonly HashSet<string> IgnoredResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "transfer-encoding",
        "content-length"
    };

    private readonly HttpClient _httpClient;
    private readonly AzureFoundryOptions _options;

    public AzureFoundryProxy(HttpClient httpClient, ProxyOptions options)
    {
        _httpClient = httpClient;
        _options = options.AzureFoundry;
    }

    public bool IsEnabled => _options.IsEnabled;

    public IReadOnlyCollection<string> Deployments => _options.Deployments;

    public bool CanRoute(string? model)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(model))
        {
            return false;
        }
        return _options.Deployments.Any(x => string.Equals(x, model, StringComparison.OrdinalIgnoreCase));
    }

    public async Task ProxyAsync(HttpContext context, string subPath, string deployment, string rawBody, CancellationToken cancellationToken)
    {
        if (!CanRoute(deployment))
        {
            throw new ApiException(404, "model_not_found", $"Model '{deployment}' is not configured for Azure Foundry routing.");
        }

        var endpoint = _options.Endpoint!.TrimEnd('/');
        var path = $"{endpoint}/openai/deployments/{Uri.EscapeDataString(deployment)}/{subPath.TrimStart('/')}?api-version={Uri.EscapeDataString(_options.ApiVersion)}";

        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(rawBody, System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add("api-key", _options.ApiKey!);

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        context.Response.StatusCode = (int)response.StatusCode;
        CopyResponseHeaders(response, context);

        await using var upstream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await upstream.CopyToAsync(context.Response.Body, cancellationToken);
        await context.Response.Body.FlushAsync(cancellationToken);
    }

    private static void CopyResponseHeaders(HttpResponseMessage response, HttpContext context)
    {
        foreach (var header in response.Headers)
        {
            if (IgnoredResponseHeaders.Contains(header.Key)) continue;
            context.Response.Headers[header.Key] = header.Value.ToArray();
        }
        foreach (var header in response.Content.Headers)
        {
            if (IgnoredResponseHeaders.Contains(header.Key)) continue;
            context.Response.Headers[header.Key] = header.Value.ToArray();
        }
    }
}
