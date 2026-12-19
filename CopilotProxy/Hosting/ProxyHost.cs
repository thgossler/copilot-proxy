// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Net;
using System.Security.Cryptography.X509Certificates;
using CopilotProxy.Cli;
using CopilotProxy.Endpoints;
using CopilotProxy.Services;
using CopilotProxy.Services.BackgroundService;
using Microsoft.AspNetCore.Http.Json;

namespace CopilotProxy.Hosting;

/// <summary>
/// Composes the ASP.NET Core application, Copilot services, middleware, and protocol endpoints.
/// </summary>
internal static class ProxyHost
{
    public static async Task RunAsync(ProxyOptions options, CancellationToken cancellationToken)
    {
        using var serviceCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var serviceStopMonitor = CreateServiceStopMonitor(options, serviceCancellation);
        cancellationToken = serviceCancellation.Token;

        if (options.Tls.Enabled)
        {
            await TlsCertificateProvider.TrustDeveloperCertificateAsync(options, cancellationToken);
        }

        var resolvedTlsCertificate = options.Tls.Enabled
            ? TlsCertificateProvider.Resolve(options, ConsolePasswordReader.Read)
            : null;
        using var tlsCertificate = resolvedTlsCertificate?.Certificate;
        var app = BuildApplication(options, tlsCertificate);
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("CopilotProxy");
        await app.Services.GetRequiredService<ComplexityRouterModelBundleService>().PrepareAsync(cancellationToken);
        await app.Services.GetRequiredService<ContentRouterModelBundleService>().PrepareAsync(cancellationToken);
        var backend = app.Services.GetRequiredService<ICopilotBackend>();

        if (resolvedTlsCertificate?.Generated == true)
        {
            var persistence = resolvedTlsCertificate.Persisted
                ? "It was saved to the current user's certificate store and will be reused."
                : "It could not be persisted and a new certificate will be generated on the next start.";
            logger.LogWarning(
                "HTTPS is using a generated self-signed certificate. Clients must explicitly trust it; for local loopback HTTPS use --tls-trust-dev-certificate. {Persistence}",
                persistence);
        }

        if (!options.Tls.Enabled && !IsLoopbackHost(options.Host))
        {
            logger.LogWarning(
                "The proxy is bound to {Host} without TLS. Use --https before sending access keys over a network.",
                options.Host);
        }

        if (string.IsNullOrWhiteSpace(options.AccessKey) &&
            !IsLoopbackHost(options.Host))
        {
            logger.LogWarning(
                "The proxy is bound to {Host} without an access key. Configure --access-key or COPILOT_PROXY_ACCESS_KEY before exposing it to a network.",
                options.Host);
        }

        var reauthenticationPrompt = new InteractiveReauthenticationPrompt(options, logger);
        WarnIfAutoRoutingDisabled(options, logger);
        var startCopilotAtStartup = ShouldStartCopilotAtStartup(options);
        if (!startCopilotAtStartup)
        {
            logger.LogInformation("Copilot SDK startup is deferred because auto-routing uses a local OpenAI-compatible target.");
        }
        try
        {
            if (startCopilotAtStartup)
            {
                await StartBackendAsync(backend, logger, cancellationToken);
            }
            if (startCopilotAtStartup && options.GitHubEnterpriseServer.IsConfigured)
            {
                var status = await backend.GetAuthenticationStatusAsync(cancellationToken);
                if (!status.IsAuthenticated)
                {
                    throw new InvalidOperationException(
                        status.StatusMessage ?? "The GitHub Enterprise Server provider is unavailable.");
                }

                logger.LogInformation(
                    "GitHub Enterprise Server provider is reachable at {Host}.",
                    status.Host);
            }
        }
        catch (Exception exception)
        {
            if (!ShouldKeepManagedServiceAlive(options))
            {
                throw;
            }

            logger.LogWarning(
                exception,
                "Copilot Proxy could not start its managed Copilot runtime; keeping the service available while interactive re-authentication completes.");
            await reauthenticationPrompt.RequestAsync(cancellationToken);
        }

        await using var authenticationMonitor = new BackgroundAuthenticationMonitor(
            backend,
            options,
            logger,
            reauthenticationPrompt.RequestAsync);
        if (startCopilotAtStartup)
        {
            authenticationMonitor.Start(cancellationToken);
        }
        ConfigureMiddleware(app, logger);
        ConfigureEndpoints(app);

        app.Urls.Clear();
        app.Urls.Add(BuildListenerUrl(options));

        try
        {
            await app.RunAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Shutdown requested.");
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Proxy host terminated unexpectedly.");
            throw;
        }
        finally
        {
            await StopBackendAsync(backend, logger);
        }
    }

    internal static bool ShouldKeepManagedServiceAlive(ProxyOptions options) =>
        options.Service.Managed &&
        !options.Custom.IsConfigured &&
        !options.GitHubEnterpriseServer.IsConfigured;

    internal static bool ShouldStartCopilotAtStartup(ProxyOptions options)
    {
        if (!options.AutoRouting.RoutingEnabled)
        {
            return true;
        }

        return !AutoRoutingConfiguration.HasUsableConfiguration(options.AutoRouting) ||
            !AutoRoutingConfiguration.UsesCustomProvider(options.AutoRouting);
    }

    private static void WarnIfAutoRoutingDisabled(ProxyOptions options, ILogger logger)
    {
        if (!options.AutoRouting.RoutingEnabled)
        {
            return;
        }

        var policy = AutoRoutingConfiguration.BuildPolicy(options.AutoRouting);
        if (AutoRoutingConfiguration.HasUsableConfiguration(options.AutoRouting))
        {
            return;
        }

        logger.LogWarning(
            "Auto-routing is disabled because it requires at least two distinct configured targets. Requests for model '{VirtualModel}' will use normal model lookup.",
            policy.VirtualModel);
    }

    internal static Timer? CreateServiceStopMonitor(
        ProxyOptions options,
        CancellationTokenSource serviceCancellation)
    {
        if (!OperatingSystem.IsWindows() || !options.Service.Managed)
        {
            return null;
        }

        return new Timer(_ =>
        {
            if (!File.Exists(ProxyServicePaths.ServiceStopRequestPath))
            {
                return;
            }

            File.Delete(ProxyServicePaths.ServiceStopRequestPath);
            serviceCancellation.Cancel();
        }, null, TimeSpan.Zero, TimeSpan.FromMilliseconds(250));
    }

    internal static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var normalized = host.Trim('[', ']');
        return string.Equals(normalized, "localhost", StringComparison.OrdinalIgnoreCase) ||
            IPAddress.TryParse(normalized, out var address) && IPAddress.IsLoopback(address);
    }

    internal static string BuildListenerUrl(ProxyOptions options)
    {
        var host = options.Host.Trim();
        if (IPAddress.TryParse(host.Trim('[', ']'), out var address) &&
            address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            host = $"[{host.Trim('[', ']')}]";
        }

        var scheme = options.Tls.Enabled ? "https" : "http";
        return $"{scheme}://{host}:{options.Port}";
    }

    private static WebApplication BuildApplication(
        ProxyOptions options,
        X509Certificate2? tlsCertificate)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Logging
            .AddConsole(options => options.FormatterName = ProxyConsoleFormatter.FormatterName)
            .AddConsoleFormatter<ProxyConsoleFormatter, Microsoft.Extensions.Logging.Console.ConsoleFormatterOptions>();
        builder.Logging.SetMinimumLevel(LogLevelParser.Parse(options.LogLevel));
        if (tlsCertificate != null)
        {
            ConfigureKestrelHttps(builder.WebHost, tlsCertificate);
        }

        builder.Services.Configure<JsonOptions>(configuration =>
        {
            configuration.SerializerOptions.PropertyNameCaseInsensitive = true;
        });

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<ICopilotBackend, CopilotSdkBackend>();
        builder.Services.AddHttpClient<IOpenAiCompatibleChatBackend, OpenAiCompatibleChatBackend>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddHttpClient<ComplexityRouterModelBundleService>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddHttpClient<ContentRouterModelBundleService>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddSingleton<IChatBackend, ChatBackendDispatcher>();
        builder.Services.AddSingleton<IComplexityRouter>(services => new ComplexityRouter(
            options.AutoRouting.ComplexityRouterModel,
            services.GetRequiredService<ILogger<ComplexityRouter>>()));
        builder.Services.AddSingleton<IContentVectorRouter>(services => new ContentVectorRouter(
            options.AutoRouting.Content,
            services.GetRequiredService<ILogger<ContentVectorRouter>>()));
        builder.Services.AddSingleton<IAutoModelResolver, AutoModelResolver>();
        builder.Services.AddHttpClient<IAzureFoundryProxy, AzureFoundryProxy>();
        builder.Services.AddSingleton<ModelCatalog>();
        builder.Services.AddCors(cors =>
        {
            cors.AddDefaultPolicy(policy => policy
                .SetIsOriginAllowed(_ => true)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .WithExposedHeaders(
                    "x-copilot-proxy-cache",
                    "x-proxy-routed-provider",
                    "x-proxy-routed-tier",
                    "x-proxy-routed-model",
                    "x-proxy-route-reason",
                    "x-proxy-complexity-score",
                    "x-proxy-content-route",
                    "x-proxy-content-similarity",
                    "x-proxy-content-latency-ms",
                    "x-proxy-keyword-score",
                    "x-proxy-keyword-matches",
                    "x-proxy-keyword-edit-distance",
                    "x-proxy-router-latency-ms"));
        });

        return builder.Build();
    }

    internal static void ConfigureKestrelHttps(
        IWebHostBuilder webHost,
        X509Certificate2 certificate)
    {
        webHost.ConfigureKestrel(kestrel =>
        {
            kestrel.ConfigureHttpsDefaults(https => https.ServerCertificate = certificate);
        });
    }

    private static async Task StartBackendAsync(
        ICopilotBackend backend,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await backend.StartAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Failed to start GitHub Copilot backend. Verify Copilot CLI login and options.");
            throw;
        }
    }

    private static async Task StopBackendAsync(ICopilotBackend backend, ILogger logger)
    {
        try
        {
            await backend.StopAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to stop Copilot backend cleanly.");
        }
    }

    private static void ConfigureMiddleware(WebApplication app, ILogger logger)
    {
        app.Use(async (context, next) =>
        {
            if (ApiRequestGuard.RejectConflictingFramingHeaders(context))
            {
                return;
            }

            await next();
        });
        app.UseCors();

        app.Use(async (context, next) =>
        {
            var options = context.RequestServices.GetRequiredService<ProxyOptions>();
            if (await AccessKeyGuard.RejectUnauthorizedAsync(context, options.AccessKey))
            {
                return;
            }

            await next();
        });

        app.Use(async (context, next) =>
        {
            try
            {
                await next();
            }
            catch (ApiException apiException)
            {
                if (context.Response.HasStarted)
                {
                    logger.LogWarning(apiException, "API request failed after response streaming started.");
                    await ApiErrorResponder.WriteSseErrorAsync(context, apiException, context.RequestAborted);
                    return;
                }

                var result = ApiErrorResponder.ToResult(apiException, ApiErrorResponder.DetectStyle(context.Request));
                await result.ExecuteAsync(context);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Unhandled proxy request failure.");
                var generic = new ApiException(500, "internal_error", "An unexpected proxy error occurred.", "api_error");
                if (context.Response.HasStarted)
                {
                    await ApiErrorResponder.WriteSseErrorAsync(context, generic, context.RequestAborted);
                    return;
                }

                var result = ApiErrorResponder.ToResult(generic, ApiErrorResponder.DetectStyle(context.Request));
                await result.ExecuteAsync(context);
            }
        });

        app.UseStatusCodePages(async statusCodeContext =>
        {
            var http = statusCodeContext.HttpContext;
            if (http.Response.HasStarted ||
                !http.Request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var style = ApiErrorResponder.DetectStyle(http.Request);
            if (http.Response.StatusCode == StatusCodes.Status404NotFound)
            {
                var exception = new ApiException(404, "not_found", $"Route '{http.Request.Path}' was not found.");
                await ApiErrorResponder.ToResult(exception, style).ExecuteAsync(http);
            }
            else if (http.Response.StatusCode == StatusCodes.Status405MethodNotAllowed)
            {
                var exception = new ApiException(
                    405,
                    "method_not_allowed",
                    $"Method '{http.Request.Method}' is not allowed for '{http.Request.Path}'.");
                await ApiErrorResponder.ToResult(exception, style).ExecuteAsync(http);
            }
        });
    }

    private static void ConfigureEndpoints(WebApplication app)
    {
        app.MapGet("/", () => Results.Text("Copilot Proxy is running"));
        app.MapGet("/health", (ICopilotBackend backend, IAutoModelResolver autoResolver) => Results.Json(new
        {
            status = "ok",
            default_model = backend.DefaultModel,
            auto_routing = new
            {
                enabled = autoResolver.IsEnabled,
                virtual_model = autoResolver.VirtualModel,
                uses_copilot = autoResolver.UsesCopilot
            }
        }));

        OpenAiEndpoints.Map(app);
        OpenAiResponsesEndpoint.Map(app);
        AnthropicEndpoints.Map(app);
    }
}
