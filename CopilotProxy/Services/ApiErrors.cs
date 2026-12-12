// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace CopilotProxy.Services;

public enum ApiStyle
{
    OpenAi,
    Anthropic
}

public sealed class ApiException : Exception
{
    public ApiException(int statusCode, string code, string message, string? type = null)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
        Type = type;
    }

    public int StatusCode { get; }
    public string Code { get; }
    public string? Type { get; }
}

public static class ApiRequestParser
{
    public static T Deserialize<T>(string rawBody, JsonSerializerOptions options) where T : class
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            throw new ApiException(400, "invalid_json", "The request body must contain a JSON object.", "invalid_request_error");
        }

        try
        {
            return JsonSerializer.Deserialize<T>(rawBody, options)
                ?? throw new ApiException(400, "invalid_json", "The request body must contain a JSON object.", "invalid_request_error");
        }
        catch (JsonException)
        {
            throw new ApiException(400, "invalid_json", "The request body is not valid JSON.", "invalid_request_error");
        }
    }

    public static JsonDocument ParseDocument(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            throw new ApiException(400, "invalid_json", "The request body must contain a JSON object.", "invalid_request_error");
        }

        try
        {
            var document = JsonDocument.Parse(rawBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
            throw new ApiException(400, "invalid_json", "The request body must contain a JSON object.", "invalid_request_error");
        }
        catch (JsonException)
        {
            throw new ApiException(400, "invalid_json", "The request body is not valid JSON.", "invalid_request_error");
        }
    }
}

public static class ApiRequestGuard
{
    public static bool RejectConflictingFramingHeaders(HttpContext context)
    {
        var hasContentLength = context.Request.Headers.ContainsKey("Content-Length") ||
            context.Request.Headers.ContainsKey("X-Content-Length");
        if (!hasContentLength || !context.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            return false;
        }

        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        context.Response.Headers.Connection = "close";
        return true;
    }
}

public static class ApiErrorResponder
{
    public static IResult ToResult(ApiException ex, ApiStyle style)
    {
        if (style == ApiStyle.Anthropic)
        {
            return Results.Json(new
            {
                type = "error",
                error = new
                {
                    type = ex.Type ?? MapAnthropicErrorType(ex.StatusCode),
                    message = ex.Message
                }
            }, statusCode: ex.StatusCode);
        }

        return Results.Json(new
        {
            error = new
            {
                message = ex.Message,
                type = ex.Type ?? "invalid_request_error",
                param = (string?)null,
                code = ex.Code
            }
        }, statusCode: ex.StatusCode);
    }

    public static ApiStyle DetectStyle(HttpRequest request)
    {
        var path = request.Path;
        if (path.StartsWithSegments("/v1/messages", StringComparison.OrdinalIgnoreCase))
        {
            return ApiStyle.Anthropic;
        }

        if (path.StartsWithSegments("/v1/models", StringComparison.OrdinalIgnoreCase) &&
            (request.Headers.ContainsKey("x-api-key") || request.Headers.ContainsKey("anthropic-version")))
        {
            return ApiStyle.Anthropic;
        }

        return ApiStyle.OpenAi;
    }

    public static void SetResponsesStreamState(
        HttpContext context,
        string responseId,
        long createdAt,
        string model)
    {
        context.Items[ResponsesStreamStateKey] = new ResponsesStreamState(responseId, createdAt, model);
    }

    public static async Task WriteSseErrorAsync(HttpContext context, ApiException exception, CancellationToken cancellationToken)
    {
        if (context.Request.Path.StartsWithSegments("/v1/responses", StringComparison.OrdinalIgnoreCase))
        {
            var state = context.Items.TryGetValue(ResponsesStreamStateKey, out var value)
                ? value as ResponsesStreamState
                : null;
            var payload = new
            {
                type = "response.failed",
                response = new
                {
                    id = state?.ResponseId,
                    @object = "response",
                    created_at = state?.CreatedAt,
                    model = state?.Model,
                    status = "failed",
                    output = Array.Empty<object>(),
                    usage = (object?)null,
                    error = new
                    {
                        message = exception.Message,
                        type = exception.Type ?? "api_error",
                        code = exception.Code
                    }
                }
            };
            await context.Response.WriteAsync($"event: response.failed\ndata: {JsonSerializer.Serialize(payload)}\n\n", cancellationToken);
        }
        else if (context.Request.Path.StartsWithSegments("/v1/messages", StringComparison.OrdinalIgnoreCase))
        {
            var payload = new
            {
                type = "error",
                error = new
                {
                    type = exception.Type ?? "api_error",
                    message = exception.Message
                }
            };
            await context.Response.WriteAsync($"event: error\ndata: {JsonSerializer.Serialize(payload)}\n\n", cancellationToken);
        }
        else
        {
            var payload = new
            {
                error = new
                {
                    message = exception.Message,
                    type = exception.Type ?? "api_error",
                    param = (string?)null,
                    code = exception.Code
                }
            };
            await context.Response.WriteAsync($"data: {JsonSerializer.Serialize(payload)}\n\n", cancellationToken);
            await context.Response.WriteAsync("data: [DONE]\n\n", cancellationToken);
        }

        await context.Response.Body.FlushAsync(cancellationToken);
    }

    public static ApiStyle DetectStyle(PathString path)
    {
        if (path.StartsWithSegments("/v1/messages", StringComparison.OrdinalIgnoreCase))
        {
            return ApiStyle.Anthropic;
        }

        return ApiStyle.OpenAi;
    }

    private const string ResponsesStreamStateKey = "CopilotProxy.ResponsesStreamState";

    private sealed record ResponsesStreamState(string ResponseId, long CreatedAt, string Model);

    private static string MapAnthropicErrorType(int statusCode) => statusCode switch
    {
        400 => "invalid_request_error",
        401 => "authentication_error",
        403 => "permission_error",
        404 => "not_found_error",
        413 => "request_too_large",
        429 => "rate_limit_error",
        500 => "api_error",
        529 => "overloaded_error",
        _ => "api_error"
    };
}
