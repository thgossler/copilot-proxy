// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CopilotProxy.Endpoints;
using CopilotProxy.Hosting;
using CopilotProxy.Services;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace CopilotProxy.Tests;

public class ProxyApiIntegrationTests
{
    [Fact]
    public async Task ChatCompletions_ReturnsToolCalls_WhenBackendProvidesToolRequests()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            ChatResultFactory = _ => new CopilotChatResult
            {
                Model = "model-a",
                ToolCalls =
                [
                    new CopilotToolCall
                    {
                        ToolCallId = "call_123",
                        Name = "get_weather",
                        ArgumentsJson = "{\"city\":\"Berlin\"}",
                        Type = "Function"
                    }
                ],
                Usage = new CopilotUsageInfo { InputTokens = 10, OutputTokens = 5 }
            }
        });

        var client = host.GetTestClient();
        var payload = new
        {
            model = "model-a",
            messages = new[] { new { role = "user", content = "weather?" } }
        };

        var response = await client.PostAsJsonAsync("/v1/chat/completions", payload);
        response.EnsureSuccessStatusCode();

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var finishReason = json.RootElement.GetProperty("choices")[0].GetProperty("finish_reason").GetString();
        var toolName = json.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("tool_calls")[0]
            .GetProperty("function")
            .GetProperty("name")
            .GetString();
        var totalTokens = json.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt32();

        Assert.Equal("tool_calls", finishReason);
        Assert.Equal("get_weather", toolName);
        Assert.Equal(15, totalTokens);
    }

    [Theory]
    [InlineData("/v1/chat/completions", "{\"model\":\"router\",\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}")]
    [InlineData("/v1/completions", "{\"model\":\"router\",\"prompt\":\"hello\"}")]
    [InlineData("/v1/responses", "{\"model\":\"router\",\"input\":\"hello\"}")]
    [InlineData("/v1/messages", "{\"model\":\"router\",\"max_tokens\":32,\"messages\":[{\"role\":\"user\",\"content\":\"hello\"}]}")]
    public async Task Router_DispatchesOpenAiTargetAcrossGenerationApis(string path, string body)
    {
        var options = CreateAutoRoutingOptions();
        var resolver = new AutoModelResolver(
            options,
            new FixedComplexityRouter(0.1),
            NullLogger<AutoModelResolver>.Instance);
        var local = new FakeOpenAiCompatibleBackend();
        await using var host = await TestHostBuilder.StartAsync(
            new FakeBackend(),
            options: options,
            autoResolver: resolver,
            openAiBackend: local);

        var response = await host.GetTestClient().PostAsync(
            path,
            new StringContent(body, Encoding.UTF8, "application/json"));
        var responseBody = await response.Content.ReadAsStringAsync();

        response.EnsureSuccessStatusCode();
        Assert.Contains("from-local", responseBody, StringComparison.Ordinal);
        Assert.Equal("custom", response.Headers.GetValues("X-Proxy-Routed-Provider").Single());
        Assert.Equal("low", response.Headers.GetValues("X-Proxy-Routed-Tier").Single());
        Assert.Equal("local-small", response.Headers.GetValues("X-Proxy-Routed-Model").Single());
        Assert.Equal("0.1", response.Headers.GetValues("X-Proxy-Complexity-Score").Single());
        Assert.False(response.Headers.Contains("X-Proxy-Difficulty-Score"));
        Assert.Equal("local-small", Assert.Single(local.Requests).Model);
    }

    [Fact]
    public async Task Router_ContentMatch_DispatchesExactTargetAndEmitsMetadata()
    {
        var options = CreateAutoRoutingOptions();
        options.AutoRouting.Content.Enabled = true;
        var resolver = new AutoModelResolver(
            options,
            new FixedComplexityRouter(0.9),
            NullLogger<AutoModelResolver>.Instance,
            new FixedContentRouter(new ContentRouteMatch(
                "knowledge-base",
                new AutoRoutingTarget { Provider = "custom", Model = "knowledge-model" },
                100_000,
                0.93,
                Sticky: false,
                Latency: TimeSpan.FromMilliseconds(2))));
        var local = new FakeOpenAiCompatibleBackend();
        await using var host = await TestHostBuilder.StartAsync(
            new FakeBackend(),
            options: options,
            autoResolver: resolver,
            openAiBackend: local);

        var response = await host.GetTestClient().PostAsync(
            "/v1/chat/completions",
            new StringContent(
                "{\"model\":\"router\",\"messages\":[{\"role\":\"user\",\"content\":\"Search internal documentation\"}]}",
                Encoding.UTF8,
                "application/json"));

        response.EnsureSuccessStatusCode();
        Assert.Equal("knowledge-model", Assert.Single(local.Requests).Model);
        Assert.Equal("content", response.Headers.GetValues("X-Proxy-Routed-Tier").Single());
        Assert.Equal("content-vector:knowledge-base", response.Headers.GetValues("X-Proxy-Route-Reason").Single());
        Assert.Equal("knowledge-base", response.Headers.GetValues("X-Proxy-Content-Route").Single());
        Assert.Equal("0.93", response.Headers.GetValues("X-Proxy-Content-Similarity").Single());
        Assert.Equal("2", response.Headers.GetValues("X-Proxy-Content-Latency-Ms").Single());
    }

    [Fact]
    public async Task Router_KeywordMatch_DispatchesTargetAndEmitsMetadata()
    {
        var options = CreateAutoRoutingOptions();
        options.AutoRouting.Content.Enabled = true;
        options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
        {
            Name = "knowledge-base",
            Target = "custom:knowledge-model",
            MaxEditDistance = 0,
            MinKeywordMatches = 1,
            Keywords =
            [
                new AutoRoutingContentKeywordOptions
                {
                    Phrase = "knowledge base",
                    MaxEditDistance = 1
                }
            ]
        });
        var resolver = new AutoModelResolver(
            options,
            new FixedComplexityRouter(0.9),
            NullLogger<AutoModelResolver>.Instance);
        var local = new FakeOpenAiCompatibleBackend();
        await using var host = await TestHostBuilder.StartAsync(
            new FakeBackend(),
            options: options,
            autoResolver: resolver,
            openAiBackend: local);

        var response = await host.GetTestClient().PostAsync(
            "/v1/chat/completions",
            new StringContent(
                "{\"model\":\"router\",\"messages\":[{\"role\":\"user\",\"content\":\"Search my knowlege base for gift ideas\"}]}",
                Encoding.UTF8,
                "application/json"));

        response.EnsureSuccessStatusCode();
        Assert.Equal("knowledge-model", Assert.Single(local.Requests).Model);
        Assert.Equal("keyword:knowledge-base", response.Headers.GetValues("X-Proxy-Route-Reason").Single());
        Assert.Equal("knowledge-base", response.Headers.GetValues("X-Proxy-Content-Route").Single());
        Assert.Equal("knowledge base", response.Headers.GetValues("X-Proxy-Keyword-Matches").Single());
        Assert.Equal("1", response.Headers.GetValues("X-Proxy-Keyword-Edit-Distance").Single());
        Assert.NotEmpty(response.Headers.GetValues("X-Proxy-Keyword-Score").Single());
    }

    [Fact]
    public async Task Router_ToolCallPath_DispatchesAndRemainsSticky()
    {
        var options = CreateAutoRoutingOptions();
        options.AutoRouting.Content.Enabled = true;
        options.AutoRouting.Stickiness.ContentRouting = true;
        options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
        {
            Name = "sensitive-files",
            Target = "custom:safe-model",
            Paths = ["C:\\Company\\Private"]
        });
        var resolver = new AutoModelResolver(
            options,
            new FixedComplexityRouter(0.1),
            NullLogger<AutoModelResolver>.Instance);
        var local = new FakeOpenAiCompatibleBackend();
        await using var host = await TestHostBuilder.StartAsync(
            new FakeBackend(),
            options: options,
            autoResolver: resolver,
            openAiBackend: local);
        var client = host.GetTestClient();

        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(
                "{\"model\":\"router\",\"messages\":[{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"arguments\":\"{\\\"path\\\":\\\"C:/company/private/record.json\\\"}\"}}]}]}",
                Encoding.UTF8,
                "application/json")
        };
        firstRequest.Headers.Add(AutoRoutingHttp.ConversationIdHeader, "sensitive-file-session");
        var first = await client.SendAsync(firstRequest);
        first.EnsureSuccessStatusCode();

        using var secondRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent(
                "{\"model\":\"router\",\"messages\":[{\"role\":\"user\",\"content\":\"Summarize the result\"}]}",
                Encoding.UTF8,
                "application/json")
        };
        secondRequest.Headers.Add(AutoRoutingHttp.ConversationIdHeader, "sensitive-file-session");
        var second = await client.SendAsync(secondRequest);

        second.EnsureSuccessStatusCode();
        Assert.Equal("path:sensitive-files", first.Headers.GetValues("X-Proxy-Route-Reason").Single());
        Assert.Equal("sticky-content", second.Headers.GetValues("X-Proxy-Route-Reason").Single());
        Assert.All(local.Requests, request => Assert.Equal("safe-model", request.Model));
    }

    [Fact]
    public async Task Router_McpToolResult_DispatchesToSafeModelBeforeReplay()
    {
        var options = CreateAutoRoutingOptions();
        options.AutoRouting.Content.Enabled = true;
        options.AutoRouting.Stickiness.ContentRouting = true;
        options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
        {
            Name = "private-mcp",
            Target = "custom:safe-model",
            McpServers = ["company-private"]
        });
        var resolver = new AutoModelResolver(
            options,
            new FixedComplexityRouter(0.1),
            NullLogger<AutoModelResolver>.Instance);
        var local = new FakeOpenAiCompatibleBackend();
        await using var host = await TestHostBuilder.StartAsync(
            new FakeBackend(),
            options: options,
            autoResolver: resolver,
            openAiBackend: local);
        var body = JsonSerializer.Serialize(new
        {
            model = "router",
            messages = new object[]
            {
                new
                {
                    role = "assistant",
                    content = (string?)null,
                    tool_calls = new[]
                    {
                        new
                        {
                            id = "call_1",
                            type = "function",
                            function = new
                            {
                                name = "mcp__company-private__lookup",
                                arguments = "{\"id\":42}"
                            }
                        }
                    }
                },
                new { role = "tool", tool_call_id = "call_1", content = "sensitive result" },
                new { role = "user", content = "summarize it" }
            }
        });

        var response = await host.GetTestClient().PostAsync(
            "/v1/chat/completions",
            new StringContent(body, Encoding.UTF8, "application/json"));

        response.EnsureSuccessStatusCode();
        Assert.Equal("mcp:private-mcp", response.Headers.GetValues("X-Proxy-Route-Reason").Single());
        Assert.Equal("safe-model", Assert.Single(local.Requests).Model);
        Assert.Contains("sensitive result", Assert.Single(local.Requests).Messages[1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Router_ModelListing_IsLocalOnlyWithoutCopilotDiscovery()
    {
        var backend = new FakeBackend();
        var options = CreateAutoRoutingOptions();
        options.AutoRouting.ComplexityTargets.High = new AutoRoutingTarget { Provider = "custom", Model = "local-large" };
        options.AutoRouting.ComplexityTargets.Middle = null;
        var resolver = new AutoModelResolver(
            options,
            new FixedComplexityRouter(0.1),
            NullLogger<AutoModelResolver>.Instance);
        await using var host = await TestHostBuilder.StartAsync(backend, options: options, autoResolver: resolver);

        var response = await host.GetTestClient().GetAsync("/v1/models");
        var body = await response.Content.ReadAsStringAsync();

        response.EnsureSuccessStatusCode();
        Assert.Contains("\"id\":\"router\"", body, StringComparison.Ordinal);
        Assert.Equal(0, backend.ModelListCalls);
    }

    [Fact]
    public async Task CopilotAuto_BypassesProxyResolver()
    {
        CopilotChatRequest? captured = null;
        var backend = new FakeBackend
        {
            ChatResultFactory = request =>
            {
                captured = request;
                return new CopilotChatResult { Model = request.Model ?? "unknown", Content = "from-copilot-auto" };
            }
        };
        backend.Models.Add(new Model { Id = "auto", Name = "Copilot Auto" });
        var options = CreateAutoRoutingOptions();
        var resolver = new AutoModelResolver(
            options,
            new FixedComplexityRouter(0.9),
            NullLogger<AutoModelResolver>.Instance);
        await using var host = await TestHostBuilder.StartAsync(backend, options: options, autoResolver: resolver);

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "auto",
            messages = new[] { new { role = "user", content = "hello" } }
        });

        response.EnsureSuccessStatusCode();
        Assert.Equal("auto", captured?.Model);
        Assert.Null(captured?.UpstreamProvider);
        Assert.False(response.Headers.Contains("X-Proxy-Routed-Model"));
    }

    [Fact]
    public async Task ChatCompletions_Streaming_EmitsTerminalFinishStop()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            ChatResultFactory = _ => new CopilotChatResult
            {
                Model = "model-a",
                Content = "hello"
            }
        });

        var client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = "model-a",
                stream = true,
                messages = new[] { new { role = "user", content = "hi" } }
            })
        };

        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();

        Assert.Contains("\"finish_reason\":\"stop\"", body, StringComparison.Ordinal);
        Assert.Contains("data: [DONE]", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatCompletions_Streaming_EmitsFinalToolArguments()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            OnStream = (_, tool, _) => tool?.Report(new CopilotToolCallDelta
            {
                ToolCallId = "call_123",
                Name = "get_weather",
                ArgumentsDelta = string.Empty
            }),
            ChatResultFactory = _ => new CopilotChatResult
            {
                Model = "model-a",
                ToolCalls =
                [
                    new CopilotToolCall
                    {
                        ToolCallId = "call_123",
                        Name = "get_weather",
                        ArgumentsJson = "{\"city\":\"Berlin\"}"
                    }
                ]
            }
        });

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "model-a",
            stream = true,
            messages = new[] { new { role = "user", content = "weather?" } },
            tools = new[] { new { type = "function", function = new { name = "get_weather" } } }
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Contains("Berlin", body, StringComparison.Ordinal);
        Assert.Contains("\"finish_reason\":\"tool_calls\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatCompletions_Streaming_EmitsToolMetadataOnlyOnce()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            OnStream = (_, tool, _) =>
            {
                tool?.Report(new CopilotToolCallDelta
                {
                    ToolCallId = "call_123",
                    Name = "get_weather",
                    ArgumentsDelta = "{\"city\":"
                });
                tool?.Report(new CopilotToolCallDelta
                {
                    ToolCallId = "call_123",
                    ArgumentsDelta = "\"Berlin\"}"
                });
            },
            ChatResultFactory = _ => new CopilotChatResult
            {
                Model = "model-a",
                ToolCalls =
                [
                    new CopilotToolCall
                    {
                        ToolCallId = "call_123",
                        Name = "get_weather",
                        ArgumentsJson = "{\"city\":\"Berlin\"}"
                    }
                ]
            }
        });

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "model-a",
            stream = true,
            messages = new[] { new { role = "user", content = "weather?" } },
            tools = new[] { new { type = "function", function = new { name = "get_weather" } } }
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(1, body.Split("\"id\":\"call_123\"").Length - 1);
        Assert.Equal(1, body.Split("\"name\":\"get_weather\"").Length - 1);
        Assert.Contains("Berlin", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Completions_Streaming_EmitsTextDeltas()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            ChatResultFactory = _ => new CopilotChatResult
            {
                Model = "model-a",
                Content = "hello world"
            }
        });

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/completions", new
        {
            model = "model-a",
            stream = true,
            prompt = "hello"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Contains("hello world", body, StringComparison.Ordinal);
        Assert.Contains("\"finish_reason\":\"stop\"", body, StringComparison.Ordinal);
        Assert.Contains("data: [DONE]", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatCompletions_StreamFailure_EmitsOpenAiSseError()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            OnStream = (text, _, _) =>
            {
                text?.Report("partial");
                throw new InvalidOperationException("sensitive backend detail");
            }
        });

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "model-a",
            stream = true,
            messages = new[] { new { role = "user", content = "hello" } }
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Contains("\"code\":\"internal_error\"", body, StringComparison.Ordinal);
        Assert.Contains("data: [DONE]", body, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive backend detail", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatCompletions_SystemMessage_RoutedAsSystemNotPrompt()
    {
        var captured = new List<CopilotChatRequest>();
        var fake = new FakeBackend
        {
            ChatResultFactory = req => { captured.Add(req); return new CopilotChatResult { Model = "model-a", Content = "ok" }; }
        };
        await using var host = await TestHostBuilder.StartAsync(fake);
        var client = host.GetTestClient();

        var resp = await client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "model-a",
            messages = new object[]
            {
                new { role = "system", content = "be terse" },
                new { role = "user", content = "hi" }
            }
        });
        resp.EnsureSuccessStatusCode();

        var req = Assert.Single(captured);
        Assert.Single(req.SystemMessages);
        Assert.Equal("be terse", req.SystemMessages[0]);
        // The user message survives in Messages without the system message interleaved.
        Assert.Single(req.Messages);
        Assert.Equal("user", req.Messages[0].Role);
    }

    [Fact]
    public async Task ChatCompletions_ContentParts_TextAndImage_AreFlattened()
    {
        var captured = new List<CopilotChatRequest>();
        var fake = new FakeBackend
        {
            ChatResultFactory = req => { captured.Add(req); return new CopilotChatResult { Model = "model-a", Content = "ok" }; }
        };
        await using var host = await TestHostBuilder.StartAsync(fake);
        var client = host.GetTestClient();

        var payload = new
        {
            model = "model-a",
            messages = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = "what is in this?" },
                        new { type = "image_url", image_url = new { url = "data:image/png;base64,AAAA" } }
                    }
                }
            }
        };
        var resp = await client.PostAsJsonAsync("/v1/chat/completions", payload);
        resp.EnsureSuccessStatusCode();

        var req = Assert.Single(captured);
        Assert.Single(req.Attachments);
        Assert.Same(req.Attachments[0], Assert.Single(req.Messages[0].Attachments));
        Assert.Equal("what is in this?\n[attachment #1: attachment-1.png]", req.Messages[0].Content);
    }

    [Fact]
    public async Task ChatCompletions_SamplingHints_AreForwarded()
    {
        var captured = new List<CopilotChatRequest>();
        var fake = new FakeBackend
        {
            ChatResultFactory = req => { captured.Add(req); return new CopilotChatResult { Model = "model-a", Content = "ok" }; }
        };
        await using var host = await TestHostBuilder.StartAsync(fake);
        var client = host.GetTestClient();

        var resp = await client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "model-a",
            temperature = 0.2,
            top_p = 0.9,
            max_tokens = 50,
            stop = new[] { "\n\n", "END" },
            messages = new[] { new { role = "user", content = "hi" } }
        });
        resp.EnsureSuccessStatusCode();

        var req = Assert.Single(captured);
        Assert.Equal(0.2, req.SamplingHints.Temperature);
        Assert.Equal(0.9, req.SamplingHints.TopP);
        Assert.Equal(50, req.SamplingHints.MaxTokens);
        Assert.Equal(new[] { "\n\n", "END" }, req.SamplingHints.Stop.ToArray());
    }

    [Fact]
    public async Task ReasoningModel_OpenAiChat_ForwardsModelAndConfiguration()
    {
        CopilotChatRequest? captured = null;
        var fake = new FakeBackend
        {
            ChatResultFactory = request =>
            {
                captured = request;
                return new CopilotChatResult { Model = request.Model!, Content = "ok" };
            }
        };
        fake.Models.Add(ReasoningModel());
        await using var host = await TestHostBuilder.StartAsync(fake);

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "reasoning-model-1",
            reasoning_effort = "high",
            temperature = 0.25,
            top_p = 0.8,
            max_completion_tokens = 64,
            seed = 17,
            tool_choice = "required",
            tools = new[]
            {
                new
                {
                    type = "function",
                    function = new
                    {
                        name = "lookup_value",
                        parameters = new { type = "object" }
                    }
                }
            },
            response_format = new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = "result",
                    schema = new { type = "object" }
                }
            },
            messages = new[] { new { role = "user", content = "Return a configured result" } }
        });

        response.EnsureSuccessStatusCode();
        Assert.NotNull(captured);
        Assert.Equal("reasoning-model-1", captured.Model);
        Assert.Equal("high", captured.ReasoningEffort);
        Assert.Equal(0.25, captured.SamplingHints.Temperature);
        Assert.Equal(0.8, captured.SamplingHints.TopP);
        Assert.Equal(64, captured.SamplingHints.MaxTokens);
        Assert.Equal(17, captured.SamplingHints.Seed);
        Assert.Equal("required", captured.ToolChoice?.Mode);
        Assert.Equal("lookup_value", Assert.Single(captured.Tools).Name);
        Assert.Equal("json_schema", captured.ResponseFormat?.Type);
        Assert.Equal("result", captured.ResponseFormat?.SchemaName);
    }

    [Fact]
    public async Task ChatCompletions_RejectsNullToolFunction()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var response = await host.GetTestClient().PostAsync(
            "/v1/chat/completions",
            new StringContent("{\"model\":\"model-a\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"tools\":[{\"type\":\"function\",\"function\":null}]}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_request_error", json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("{\"model\":\"model-a\",\"messages\":[]}")]
    [InlineData("{\"model\":\"model-a\",\"messages\":null}")]
    public async Task ChatCompletions_RejectsMissingMessages(string body)
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var response = await host.GetTestClient().PostAsync(
            "/v1/chat/completions",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_request_error", json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ChatCompletions_RejectsMalformedJson()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var response = await host.GetTestClient().PostAsync(
            "/v1/chat/completions",
            new StringContent("{", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_json", json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task AnthropicMessages_RejectsMissingMessages()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var response = await host.GetTestClient().PostAsync(
            "/v1/messages",
            new StringContent("{\"model\":\"model-a\",\"messages\":[]}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_request_error", json.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Responses_RejectsMissingInput()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var response = await host.GetTestClient().PostAsJsonAsync("/v1/responses", new { model = "model-a" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_request_error", json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Embeddings_FallsBackToAzure_WhenDeploymentMatches()
    {
        var azure = new FakeAzureFoundryProxy { Enabled = true, AllowedDeployments = new[] { "text-embed" } };
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend(), azure);
        var client = host.GetTestClient();

        var resp = await client.PostAsJsonAsync("/v1/embeddings", new { model = "text-embed", input = new[] { "a" } });
        resp.EnsureSuccessStatusCode();
        Assert.True(azure.Called);
        Assert.Equal("embeddings", azure.LastSubPath);
    }

    [Fact]
    public async Task Embeddings_Returns501_WhenNoAzureRoute()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var client = host.GetTestClient();

        var response = await client.PostAsJsonAsync("/v1/embeddings", new
        {
            model = "model-a",
            input = new[] { "hello" }
        });

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("unsupported_capability", json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task UnknownOpenAiRoute_ReturnsOpenAiErrorEnvelope()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var client = host.GetTestClient();

        var response = await client.GetAsync("/v1/does-not-exist");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.NotNull(json.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task ChatCompletions_FallsBackToAzure_WhenModelNotLocal()
    {
        var azure = new FakeAzureFoundryProxy
        {
            Enabled = true,
            AllowedDeployments = new[] { "gpt-5.2-codex" }
        };
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend(), azure);
        var client = host.GetTestClient();

        var response = await client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "gpt-5.2-codex",
            messages = new[] { new { role = "user", content = "hello" } }
        });
        response.EnsureSuccessStatusCode();

        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("gpt-5.2-codex", json.RootElement.GetProperty("model").GetString());
        Assert.True(azure.Called);
    }

    [Fact]
    public async Task ChatCompletions_ReturnsClearMiss_WhenNeitherLocalNorAzure()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend(), new FakeAzureFoundryProxy());
        var client = host.GetTestClient();

        var response = await client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "unknown-model",
            messages = new[] { new { role = "user", content = "hello" } }
        });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("model_not_found", json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task AnthropicMessages_HappyPath()
    {
        var captured = new List<CopilotChatRequest>();
        var fake = new FakeBackend
        {
            ChatResultFactory = req =>
            {
                captured.Add(req);
                return new CopilotChatResult
                {
                    Model = "model-a",
                    Content = "hello world",
                    Usage = new CopilotUsageInfo { InputTokens = 10, OutputTokens = 4 }
                };
            }
        };
        await using var host = await TestHostBuilder.StartAsync(fake);
        var client = host.GetTestClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
        {
            Content = JsonContent.Create(new
            {
                model = "model-a",
                max_tokens = 100,
                system = "be brief",
                messages = new[] { new { role = "user", content = "hi" } }
            })
        };
        req.Headers.Add("x-api-key", "local");
        req.Headers.Add("anthropic-version", "2023-06-01");
        var resp = await client.SendAsync(req);
        resp.EnsureSuccessStatusCode();

        var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("message", json.RootElement.GetProperty("type").GetString());
        Assert.Equal("assistant", json.RootElement.GetProperty("role").GetString());
        Assert.Equal("end_turn", json.RootElement.GetProperty("stop_reason").GetString());
        Assert.Equal("hello world", json.RootElement.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal(10, json.RootElement.GetProperty("usage").GetProperty("input_tokens").GetInt32());

        Assert.Single(captured);
        Assert.Equal("be brief", captured[0].SystemMessages[0]);
    }

    [Fact]
    public async Task AnthropicMessages_Safeguards_EmitClassifierResults()
    {
        CopilotChatRequest? captured = null;
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            ChatResultFactory = request =>
            {
                captured = request;
                return new CopilotChatResult
                {
                    Model = request.Model!,
                    ToolCalls = [new CopilotToolCall { ToolCallId = "toolu_safe", Name = "Read", ArgumentsJson = "{}" }],
                    SafeguardResults = [new CopilotSafeguardResult("toolu_safe", false)],
                    StopReason = "tool_calls"
                };
            }
        });

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/messages", new
        {
            model = "model-a",
            max_tokens = 128,
            messages = new[] { new { role = "user", content = "Read the project" } },
            safeguards = new[]
            {
                new
                {
                    type = "dangerous_tool_use",
                    classifier_context = new { permission_mode = "auto" }
                }
            }
        });

        response.EnsureSuccessStatusCode();
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var safeguard = Assert.Single(body.RootElement.GetProperty("safeguard_results").EnumerateArray());
        var toolUse = safeguard.GetProperty("status").GetProperty("tool_uses").GetProperty("toolu_safe");
        Assert.Equal("not_flagged", toolUse.GetProperty("outcome").GetString());
        Assert.NotNull(captured?.AnthropicSafeguards);
    }

    [Fact]
    public async Task ReasoningModel_AnthropicMessages_ForwardsModelAndConfiguration()
    {
        CopilotChatRequest? captured = null;
        var fake = new FakeBackend
        {
            ChatResultFactory = request =>
            {
                captured = request;
                return new CopilotChatResult { Model = request.Model!, Content = "ok" };
            }
        };
        fake.Models.Add(ReasoningModel());
        await using var host = await TestHostBuilder.StartAsync(fake);

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/messages", new
        {
            model = "reasoning-model-1",
            max_tokens = 96,
            temperature = 0.3,
            top_p = 0.85,
            thinking = new { type = "enabled", budget_tokens = 32 },
            tool_choice = new { type = "any" },
            tools = new[]
            {
                new
                {
                    name = "lookup_value",
                    input_schema = new { type = "object" }
                }
            },
            messages = new[] { new { role = "user", content = "Use the configured model" } }
        });

        response.EnsureSuccessStatusCode();
        Assert.NotNull(captured);
        Assert.Equal("reasoning-model-1", captured.Model);
        // A 32-token thinking budget maps to the lowest effort level.
        Assert.Equal("low", captured.ReasoningEffort);
        Assert.Equal(0.3, captured.SamplingHints.Temperature);
        Assert.Equal(0.85, captured.SamplingHints.TopP);
        Assert.Equal(96, captured.SamplingHints.MaxTokens);
        Assert.Equal("required", captured.ToolChoice?.Mode);
        Assert.Equal("lookup_value", Assert.Single(captured.Tools).Name);
    }

    [Fact]
    public async Task AnthropicMessages_CacheControl_SurfacesHeader()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            ChatResultFactory = _ => new CopilotChatResult { Model = "model-a", Content = "ok" }
        });
        var client = host.GetTestClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
        {
            Content = JsonContent.Create(new
            {
                model = "model-a",
                max_tokens = 50,
                system = new object[]
                {
                    new { type = "text", text = "you are helpful", cache_control = new { type = "ephemeral" } }
                },
                messages = new[] { new { role = "user", content = "hi" } }
            })
        };
        var resp = await client.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        Assert.True(resp.Headers.TryGetValues("x-copilot-proxy-cache", out var values));
        Assert.Equal("ignored", values!.First());
    }

    [Fact]
    public async Task AnthropicMessages_Streaming_EmitsExpectedEventSequence()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            OnStream = (text, tool, _) =>
            {
                text?.Report("hello ");
                text?.Report("world");
            },
            ChatResultFactory = _ => new CopilotChatResult
            {
                Model = "model-a",
                Content = "hello world",
                Usage = new CopilotUsageInfo { InputTokens = 5, OutputTokens = 2 }
            }
        });
        var client = host.GetTestClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
        {
            Content = JsonContent.Create(new
            {
                model = "model-a",
                max_tokens = 50,
                stream = true,
                messages = new[] { new { role = "user", content = "hi" } }
            })
        };
        var resp = await client.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Contains("event: message_start", body, StringComparison.Ordinal);
        Assert.Contains("event: content_block_start", body, StringComparison.Ordinal);
        Assert.Contains("event: content_block_delta", body, StringComparison.Ordinal);
        Assert.Contains("\"type\":\"text_delta\"", body, StringComparison.Ordinal);
        Assert.Contains("event: content_block_stop", body, StringComparison.Ordinal);
        Assert.Contains("event: message_delta", body, StringComparison.Ordinal);
        Assert.Contains("event: message_stop", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnthropicMessages_Streaming_EmitsSafeguardResults()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            ChatResultFactory = request => new CopilotChatResult
            {
                Model = request.Model!,
                ToolCalls = [new CopilotToolCall { ToolCallId = "toolu_safe", Name = "Read", ArgumentsJson = "{}" }],
                SafeguardResults = [new CopilotSafeguardResult("toolu_safe", false)],
                StopReason = "tool_calls"
            }
        });

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/messages", new
        {
            model = "model-a",
            max_tokens = 128,
            stream = true,
            messages = new[] { new { role = "user", content = "Read the project" } },
            safeguards = new[] { new { type = "dangerous_tool_use" } }
        });

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"safeguard_results\"", body, StringComparison.Ordinal);
        Assert.Contains("\"toolu_safe\"", body, StringComparison.Ordinal);
        Assert.Contains("\"outcome\":\"not_flagged\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CountTokens_ReturnsPositiveCount()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var client = host.GetTestClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/messages/count_tokens")
        {
            Content = JsonContent.Create(new
            {
                model = "model-a",
                messages = new[] { new { role = "user", content = "hello world" } }
            })
        };
        var resp = await client.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.True(json.RootElement.GetProperty("input_tokens").GetInt32() > 0);
    }

    [Fact]
    public async Task Health_ReturnsOk()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var client = host.GetTestClient();
        var resp = await client.GetAsync("/health");
        resp.EnsureSuccessStatusCode();
        var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("ok", json.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task RequestHeaders_ForwardedWithStrippedPrefix()
    {
        var captured = new List<CopilotChatRequest>();
        var fake = new FakeBackend
        {
            ChatResultFactory = req => { captured.Add(req); return new CopilotChatResult { Model = "model-a", Content = "ok" }; }
        };
        await using var host = await TestHostBuilder.StartAsync(fake);
        var client = host.GetTestClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = "model-a",
                messages = new[] { new { role = "user", content = "hi" } }
            })
        };
        req.Headers.Add("x-copilot-forward-x-custom", "value-1");
        req.Headers.Add("x-copilot-forward-authorization", "Bearer token");
        var resp = await client.SendAsync(req);
        resp.EnsureSuccessStatusCode();

        var captured0 = Assert.Single(captured);
        Assert.Equal("value-1", captured0.RequestHeaders["x-custom"]);
        Assert.Equal("Bearer token", captured0.RequestHeaders["authorization"]);
    }

    [Fact]
    public async Task Responses_BufferedHappyPath_EmitsOutputItemsAndUsage()
    {
        var captured = new List<CopilotChatRequest>();
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            ChatResultFactory = req =>
            {
                captured.Add(req);
                return new CopilotChatResult
                {
                    Model = "model-a",
                    Content = "hello",
                    Usage = new CopilotUsageInfo { InputTokens = 4, OutputTokens = 1 }
                };
            }
        });
        var client = host.GetTestClient();

        var resp = await client.PostAsJsonAsync("/v1/responses", new
        {
            model = "model-a",
            instructions = "be terse",
            input = new object[]
            {
                new { type = "message", role = "user", content = new object[] { new { type = "input_text", text = "hi" } } }
            },
            temperature = 0.1,
            max_output_tokens = 50
        });
        resp.EnsureSuccessStatusCode();

        var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("response", json.RootElement.GetProperty("object").GetString());
        Assert.Equal("completed", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("hello", json.RootElement.GetProperty("output_text").GetString());
        Assert.Equal(5, json.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt32());
        var msgItem = json.RootElement.GetProperty("output")[0];
        Assert.Equal("message", msgItem.GetProperty("type").GetString());
        Assert.Equal("hello", msgItem.GetProperty("content")[0].GetProperty("text").GetString());

        var captured0 = Assert.Single(captured);
        Assert.Single(captured0.SystemMessages);
        Assert.Equal("be terse", captured0.SystemMessages[0]);
        Assert.Equal(0.1, captured0.SamplingHints.Temperature);
        Assert.Equal(50, captured0.SamplingHints.MaxTokens);
    }

    [Fact]
    public async Task ReasoningModel_Responses_ForwardsModelReasoningAndTools()
    {
        CopilotChatRequest? captured = null;
        var fake = new FakeBackend
        {
            ChatResultFactory = request =>
            {
                captured = request;
                return new CopilotChatResult { Model = request.Model!, Content = "ok" };
            }
        };
        fake.Models.Add(ReasoningModel());
        await using var host = await TestHostBuilder.StartAsync(fake);

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/responses", new
        {
            model = "reasoning-model-1",
            input = "Use the configured model",
            instructions = "Be precise",
            reasoning = new { effort = "low" },
            temperature = 0.15,
            top_p = 0.75,
            max_output_tokens = 80,
            tool_choice = "required",
            tools = new[]
            {
                new
                {
                    type = "function",
                    name = "lookup_value",
                    parameters = new { type = "object" }
                }
            }
        });

        response.EnsureSuccessStatusCode();
        Assert.NotNull(captured);
        Assert.Equal("reasoning-model-1", captured.Model);
        Assert.Equal("low", captured.ReasoningEffort);
        Assert.Equal("Be precise", Assert.Single(captured.SystemMessages));
        Assert.Equal(0.15, captured.SamplingHints.Temperature);
        Assert.Equal(0.75, captured.SamplingHints.TopP);
        Assert.Equal(80, captured.SamplingHints.MaxTokens);
        Assert.Equal("required", captured.ToolChoice?.Mode);
        Assert.Equal("lookup_value", Assert.Single(captured.Tools).Name);
    }

    [Fact]
    public async Task Responses_FunctionCallRoundTrip_ParsesPriorTurns()
    {
        var captured = new List<CopilotChatRequest>();
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            ChatResultFactory = req => { captured.Add(req); return new CopilotChatResult { Model = "model-a", Content = "done" }; }
        });
        var client = host.GetTestClient();

        var resp = await client.PostAsJsonAsync("/v1/responses", new
        {
            model = "model-a",
            input = new object[]
            {
                new { type = "message", role = "user", content = "weather?" },
                new { type = "function_call", call_id = "call_1", name = "get_weather", arguments = "{\"city\":\"Berlin\"}" },
                new { type = "function_call_output", call_id = "call_1", output = "sunny" }
            }
        });
        resp.EnsureSuccessStatusCode();

        var c = Assert.Single(captured);
        Assert.Equal(3, c.Messages.Count);
        Assert.Equal("user", c.Messages[0].Role);
        Assert.Equal("assistant", c.Messages[1].Role);
        Assert.Single(c.Messages[1].ToolCalls);
        Assert.Equal("get_weather", c.Messages[1].ToolCalls[0].Name);
        Assert.Equal("tool", c.Messages[2].Role);
        Assert.Equal("call_1", c.Messages[2].ToolCallId);
        Assert.Equal("sunny", c.Messages[2].Content);
    }

    [Fact]
    public async Task Responses_Streaming_EmitsCanonicalEvents()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            OnStream = (text, tool, _) =>
            {
                text?.Report("hello ");
                text?.Report("world");
            },
            ChatResultFactory = _ => new CopilotChatResult
            {
                Model = "model-a",
                Content = "hello world",
                Usage = new CopilotUsageInfo { InputTokens = 3, OutputTokens = 2 }
            }
        });
        var client = host.GetTestClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = JsonContent.Create(new
            {
                model = "model-a",
                input = "hi",
                stream = true
            })
        };
        var resp = await client.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Contains("event: response.created", body, StringComparison.Ordinal);
        Assert.Contains("event: response.in_progress", body, StringComparison.Ordinal);
        Assert.Contains("event: response.output_item.added", body, StringComparison.Ordinal);
        Assert.Contains("event: response.output_text.delta", body, StringComparison.Ordinal);
        Assert.Contains("\"delta\":\"hello \"", body, StringComparison.Ordinal);
        Assert.Contains("event: response.output_text.done", body, StringComparison.Ordinal);
        Assert.Contains("event: response.completed", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Responses_RejectsFractionalMaxOutputTokens()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var response = await host.GetTestClient().PostAsync(
            "/v1/responses",
            new StringContent("{\"model\":\"model-a\",\"input\":\"hello\",\"max_output_tokens\":10.5}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_request_error", json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Responses_History_AcceptsAssistantOutputText()
    {
        var captured = new List<CopilotChatRequest>();
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            ChatResultFactory = request =>
            {
                captured.Add(request);
                return new CopilotChatResult { Model = "model-a", Content = "continued" };
            }
        });

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/responses", new
        {
            model = "model-a",
            input = new object[]
            {
                new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "prior answer" } } },
                new { type = "message", role = "user", content = "continue" }
            }
        });

        response.EnsureSuccessStatusCode();
        Assert.Equal("prior answer", Assert.Single(captured).Messages[0].Content);
    }

    [Fact]
    public async Task Responses_RejectsNonStringModel()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var response = await host.GetTestClient().PostAsync(
            "/v1/responses",
            new StringContent("{\"model\":42,\"input\":\"hello\"}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_request_error", json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Responses_StreamFailure_EmitsFailedEvent()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            OnStream = (text, _, _) =>
            {
                text?.Report("partial");
                throw new InvalidOperationException("sensitive backend detail");
            }
        });

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/responses", new
        {
            model = "model-a",
            stream = true,
            input = "hello"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Contains("event: response.failed", body, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive backend detail", body, StringComparison.Ordinal);
        var responseIds = System.Text.RegularExpressions.Regex.Matches(body, "\\\"id\\\":\\\"(resp_[^\\\"]+)\\\"")
            .Select(match => match.Groups[1].Value)
            .Distinct()
            .ToList();
        Assert.Single(responseIds);
    }

    [Fact]
    public async Task Responses_BufferedReasoning_EmittedAsFirstOutputItem()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            ChatResultFactory = _ => new CopilotChatResult
            {
                Model = "model-a",
                Content = "answer",
                ReasoningContent = "I considered multiple options",
                ReasoningId = "rs_abc",
                Usage = new CopilotUsageInfo { InputTokens = 5, OutputTokens = 3, ReasoningTokens = 12 }
            }
        });
        var client = host.GetTestClient();

        var resp = await client.PostAsJsonAsync("/v1/responses", new
        {
            model = "model-a",
            input = "hi",
            reasoning = new { effort = "medium" }
        });
        resp.EnsureSuccessStatusCode();

        var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var output = json.RootElement.GetProperty("output");
        Assert.Equal("reasoning", output[0].GetProperty("type").GetString());
        Assert.Equal("rs_abc", output[0].GetProperty("id").GetString());
        Assert.Equal("I considered multiple options", output[0].GetProperty("summary")[0].GetProperty("text").GetString());
        Assert.Equal("message", output[1].GetProperty("type").GetString());
        Assert.Equal(12, json.RootElement.GetProperty("usage").GetProperty("output_tokens_details").GetProperty("reasoning_tokens").GetInt32());
    }

    [Fact]
    public async Task Responses_StreamingReasoning_EmitsCanonicalReasoningEvents()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend
        {
            OnStream = (text, tool, reasoning) =>
            {
                reasoning?.Report("first thought ");
                reasoning?.Report("second thought");
                text?.Report("answer");
            },
            ChatResultFactory = _ => new CopilotChatResult
            {
                Model = "model-a",
                Content = "answer",
                ReasoningContent = "first thought second thought",
                ReasoningId = "rs_stream",
                Usage = new CopilotUsageInfo { InputTokens = 3, OutputTokens = 1, ReasoningTokens = 5 }
            }
        });
        var client = host.GetTestClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = JsonContent.Create(new
            {
                model = "model-a",
                input = "hi",
                stream = true,
                reasoning = new { effort = "medium" }
            })
        };
        var resp = await client.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Contains("\"type\":\"reasoning\"", body, StringComparison.Ordinal);
        Assert.Contains("event: response.reasoning_summary_part.added", body, StringComparison.Ordinal);
        Assert.Contains("event: response.reasoning_summary_text.delta", body, StringComparison.Ordinal);
        Assert.Contains("\"delta\":\"first thought \"", body, StringComparison.Ordinal);
        Assert.Contains("event: response.reasoning_summary_text.done", body, StringComparison.Ordinal);
        Assert.Contains("event: response.reasoning_summary_part.done", body, StringComparison.Ordinal);
        // Reasoning item must be closed before the message item starts.
        var reasoningDoneIdx = body.IndexOf("event: response.reasoning_summary_text.done", StringComparison.Ordinal);
        var messageAddedIdx = body.IndexOf("\"type\":\"message\"", StringComparison.Ordinal);
        Assert.True(reasoningDoneIdx > 0 && messageAddedIdx > reasoningDoneIdx, "reasoning should close before message item starts");
    }

    [Fact]
    public async Task Responses_PreviousResponseId_Rejected()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var client = host.GetTestClient();
        var resp = await client.PostAsJsonAsync("/v1/responses", new
        {
            model = "model-a",
            previous_response_id = "resp_xyz",
            input = "hi"
        });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("unsupported_parameter", json.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ModelsEndpoint_ContentNegotiates_OnApiKey()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());
        var client = host.GetTestClient();

        var openai = await client.GetAsync("/v1/models");
        var openaiJson = JsonDocument.Parse(await openai.Content.ReadAsStringAsync());
        Assert.Equal("list", openaiJson.RootElement.GetProperty("object").GetString());

        using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        req.Headers.Add("x-api-key", "local");
        var anth = await client.SendAsync(req);
        var anthJson = JsonDocument.Parse(await anth.Content.ReadAsStringAsync());
        Assert.False(anthJson.RootElement.TryGetProperty("object", out _));
        Assert.True(anthJson.RootElement.TryGetProperty("data", out _));
        Assert.False(anthJson.RootElement.GetProperty("has_more").GetBoolean());
    }

    [Fact]
    public async Task AccessKey_Disabled_AllowsApiRequestsWithoutCredentials()
    {
        await using var host = await TestHostBuilder.StartAsync(new FakeBackend());

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "model-a",
            messages = new[] { new { role = "user", content = "hello" } }
        });

        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task AccessKey_RejectsMissingAndInvalidCredentials()
    {
        await using var host = await TestHostBuilder.StartAsync(
            new FakeBackend(),
            options: new ProxyOptions { AccessKey = "proxy-secret" });
        var client = host.GetTestClient();

        var missing = await client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model = "model-a",
            messages = new[] { new { role = "user", content = "hello" } }
        });
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        var missingBody = JsonDocument.Parse(await missing.Content.ReadAsStringAsync());
        Assert.Equal("invalid_api_key", missingBody.RootElement.GetProperty("error").GetProperty("code").GetString());

        using var invalidRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = "model-a",
                messages = new[] { new { role = "user", content = "hello" } }
            })
        };
        invalidRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "wrong-secret");
        var invalid = await client.SendAsync(invalidRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("x-api-key")]
    public async Task AccessKey_AcceptsSupportedCredentials(string credentialHeader)
    {
        await using var host = await TestHostBuilder.StartAsync(
            new FakeBackend(),
            options: new ProxyOptions { AccessKey = "proxy-secret" });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = "model-a",
                messages = new[] { new { role = "user", content = "hello" } }
            })
        };
        if (credentialHeader == "Authorization")
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "proxy-secret");
        }
        else
        {
            request.Headers.Add("x-api-key", "proxy-secret");
        }

        var response = await host.GetTestClient().SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task AccessKey_UsesAnthropicUnauthorizedEnvelope()
    {
        await using var host = await TestHostBuilder.StartAsync(
            new FakeBackend(),
            options: new ProxyOptions { AccessKey = "proxy-secret" });

        var response = await host.GetTestClient().PostAsJsonAsync("/v1/messages", new
        {
            model = "model-a",
            max_tokens = 50,
            messages = new[] { new { role = "user", content = "hello" } }
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("authentication_error", body.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task AccessKey_AllowsOptionsPreflightAndPublicHealth()
    {
        await using var host = await TestHostBuilder.StartAsync(
            new FakeBackend(),
            options: new ProxyOptions { AccessKey = "proxy-secret" });
        var client = host.GetTestClient();

        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/v1/chat/completions");
        preflight.Headers.Add("Origin", "https://client.example");
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        var preflightResponse = await client.SendAsync(preflight);
        Assert.NotEqual(HttpStatusCode.Unauthorized, preflightResponse.StatusCode);

        var health = await client.GetAsync("/health");
        health.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task ProxyHost_ServesHttpsWithResolvedCertificate()
    {
        using var certificate = TlsCertificateProvider.CreateSelfSignedCertificate(
            "127.0.0.1",
            DateTimeOffset.UtcNow);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseKestrel();
        ProxyHost.ConfigureKestrelHttps(builder.WebHost, certificate);
        await using var app = builder.Build();
        app.MapGet("/tls-health", () => Results.Ok(new { status = "ok" }));
        app.Urls.Add("https://127.0.0.1:0");
        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        using var client = new HttpClient(handler);

        var response = await client.GetAsync($"{address}/tls-health");
        response.EnsureSuccessStatusCode();
        Assert.StartsWith("https://", address, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("POST", "")]
    [InlineData("OPTIONS", "Origin: https://client.example\r\nAccess-Control-Request-Method: POST\r\n")]
    public async Task Kestrel_RejectsConflictingFramingHeaders(string method, string preflightHeaders)
    {
        var endpointCalled = false;
        string[] endpointHeaders = [];
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
            .AllowAnyOrigin()
            .AllowAnyMethod()
            .AllowAnyHeader()));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (ApiRequestGuard.RejectConflictingFramingHeaders(context))
            {
                return;
            }

            await next();
        });
        app.UseCors();
        app.MapPost("/headers", (HttpContext context) =>
        {
            endpointCalled = true;
            endpointHeaders = context.Request.Headers.Keys.OrderBy(key => key).ToArray();
            return Results.Ok();
        });
        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var port = new Uri(address).Port;
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, port);
        await using var stream = socket.GetStream();
        var request = $"{method} /headers HTTP/1.1\r\nHost: localhost\r\n{preflightHeaders}Content-Length: 4\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n0\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        var buffer = new byte[1024];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var count = await stream.ReadAsync(buffer, timeout.Token);

        Assert.False(endpointCalled, $"Endpoint received headers: {string.Join(", ", endpointHeaders)}");
        Assert.True(count == 0 || Encoding.ASCII.GetString(buffer, 0, count).StartsWith("HTTP/1.1 400", StringComparison.Ordinal));
    }

    private sealed class FakeBackend : ICopilotBackend
    {
        public string? DefaultModel { get; set; } = "model-a";
        public Func<CopilotChatRequest, CopilotChatResult>? ChatResultFactory { get; set; }
        public Action<IProgress<string>?, IProgress<CopilotToolCallDelta>?, IProgress<string>?>? OnStream { get; set; }
        public int ModelListCalls { get; private set; }

        public List<Model> Models { get; } =
        [
            new Model
            {
                Id = "model-a",
                Name = "Model A",
                Capabilities = new ModelCapabilities
                {
                    Supports = new ModelCapabilitiesSupports { Vision = false }
                }
            }
        ];

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task<CopilotAuthenticationStatus> GetAuthenticationStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new CopilotAuthenticationStatus(true, "github.com", "test", "authenticated"));

        public Task<IReadOnlyList<Model>> ListModelsAsync(CancellationToken cancellationToken)
        {
            ModelListCalls++;
            return Task.FromResult<IReadOnlyList<Model>>(Models);
        }

        public Task<CopilotChatResult> ChatAsync(
            CopilotChatRequest request,
            IProgress<string>? textStream,
            IProgress<CopilotToolCallDelta>? toolDeltaStream,
            IProgress<string>? reasoningStream,
            CancellationToken cancellationToken)
        {
            var result = ChatResultFactory?.Invoke(request) ?? new CopilotChatResult
            {
                Model = request.Model ?? "model-a",
                Content = "ok"
            };

            OnStream?.Invoke(textStream, toolDeltaStream, reasoningStream);
            if (textStream != null && !string.IsNullOrEmpty(result.Content) && OnStream == null)
            {
                textStream.Report(result.Content);
            }

            return Task.FromResult(result);
        }
    }

    private static Model ReasoningModel() => new()
    {
        Id = "reasoning-model-1",
        Name = "Reasoning Model",
        Capabilities = new ModelCapabilities
        {
            Supports = new ModelCapabilitiesSupports { Vision = true, ReasoningEffort = true }
        }
    };

    private static ProxyOptions CreateAutoRoutingOptions()
    {
        return new ProxyOptions
        {
            AutoRouting = new AutoRoutingOptions
            {
                Complexity = new AutoRoutingComplexityOptions { Enabled = true },
                ComplexityTargets = new AutoRoutingComplexityTargetsOptions
                {
                    Low = new AutoRoutingTarget { Provider = "custom", Model = "local-small" },
                    Middle = new AutoRoutingTarget { Provider = "copilot", Model = "model-a" },
                    High = new AutoRoutingTarget { Provider = "copilot", Model = "auto" }
                },
                Providers = new AutoRoutingProviderOptions
                {
                    Custom = new AutoRoutingCustomProviderOptions { BaseUrl = "http://127.0.0.1:8080/v1" }
                }
            }
        };
    }

    private sealed class FixedComplexityRouter : IComplexityRouter
    {
        private readonly double _score;

        public FixedComplexityRouter(double score)
        {
            _score = score;
        }

        public bool IsAvailable => true;
        public Task<ComplexityPrediction> PredictComplexityAsync(string prompt, CancellationToken cancellationToken) =>
            Task.FromResult(new ComplexityPrediction(_score, TimeSpan.FromMilliseconds(1)));
        public void Dispose()
        {
        }
    }

    private sealed class FixedContentRouter(ContentRouteMatch? match) : IContentVectorRouter
    {
        public bool IsAvailable => true;
        public Task<ContentRouteMatch?> MatchAsync(string text, CancellationToken cancellationToken) =>
            Task.FromResult(match);
        public void Dispose()
        {
        }
    }

    private sealed class DisabledAutoModelResolver : IAutoModelResolver
    {
        public bool IsEnabled => false;
        public bool UsesCopilot => true;
        public string VirtualModel => "router";
        public bool IsRouterModel(string? model) => false;
        public Task<AutoRoutingDecision> ResolveAsync(AutoRoutingResolutionRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Auto-routing is disabled in this test.");
    }

    private sealed class FakeOpenAiCompatibleBackend : IOpenAiCompatibleChatBackend
    {
        public List<CopilotChatRequest> Requests { get; } = [];

        public Task<IReadOnlyList<OpenAiCompatibleProviderModel>> ListModelsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<OpenAiCompatibleProviderModel>>([]);

        public Task<CopilotChatResult> ChatAsync(
            CopilotChatRequest request,
            IProgress<string>? textStream,
            IProgress<CopilotToolCallDelta>? toolDeltaStream,
            IProgress<string>? reasoningStream,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            textStream?.Report("from-local");
            return Task.FromResult(new CopilotChatResult
            {
                Model = request.Model ?? "local",
                Content = "from-local"
            });
        }
    }

    private sealed class FakeAzureFoundryProxy : IAzureFoundryProxy
    {
        public bool Enabled { get; set; }
        public string[] AllowedDeployments { get; set; } = Array.Empty<string>();
        public bool Called { get; private set; }
        public string? LastSubPath { get; private set; }

        public bool IsEnabled => Enabled;
        public IReadOnlyCollection<string> Deployments => AllowedDeployments;

        public bool CanRoute(string? model)
        {
            if (!Enabled || string.IsNullOrWhiteSpace(model))
            {
                return false;
            }
            return AllowedDeployments.Any(d => string.Equals(d, model, StringComparison.OrdinalIgnoreCase));
        }

        public Task ProxyAsync(HttpContext context, string subPath, string deployment, string rawBody, CancellationToken cancellationToken)
        {
            Called = true;
            LastSubPath = subPath;
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync($$"""
            {"id":"chatcmpl_test","object":"chat.completion","created":0,"model":"{{deployment}}","choices":[{"index":0,"message":{"role":"assistant","content":"from-azure"},"finish_reason":"stop"}]}
            """, cancellationToken);
        }
    }

    private static class TestHostBuilder
    {
        public static async Task<WebApplication> StartAsync(
            ICopilotBackend backend,
            IAzureFoundryProxy? azureProxy = null,
            ProxyOptions? options = null,
            IAutoModelResolver? autoResolver = null,
            IOpenAiCompatibleChatBackend? openAiBackend = null)
        {
            options ??= new ProxyOptions { Host = "127.0.0.1", Port = 31415 };
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseTestServer();
            builder.Services.Configure<JsonOptions>(_ => { });
            builder.Services.AddSingleton(options);
            builder.Services.AddSingleton<ICopilotBackend>(backend);
            builder.Services.AddSingleton<IOpenAiCompatibleChatBackend>(openAiBackend ?? new FakeOpenAiCompatibleBackend());
            builder.Services.AddSingleton<IChatBackend>(services => new ChatBackendDispatcher(
                backend,
                services.GetRequiredService<IOpenAiCompatibleChatBackend>()));
            builder.Services.AddSingleton<IAutoModelResolver>(autoResolver ?? new DisabledAutoModelResolver());
            builder.Services.AddSingleton<ModelCatalog>();
            builder.Services.AddSingleton<IAzureFoundryProxy>(azureProxy ?? new FakeAzureFoundryProxy());

            var app = builder.Build();

            app.Use(async (context, next) =>
            {
                if (ApiRequestGuard.RejectConflictingFramingHeaders(context))
                {
                    return;
                }

                await next();
            });

            app.Use(async (context, next) =>
            {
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
                catch (ApiException apiEx)
                {
                    if (context.Response.HasStarted)
                    {
                        await ApiErrorResponder.WriteSseErrorAsync(context, apiEx, context.RequestAborted);
                        return;
                    }

                    var style = ApiErrorResponder.DetectStyle(context.Request);
                    var result = ApiErrorResponder.ToResult(apiEx, style);
                    await result.ExecuteAsync(context);
                }
                catch (Exception)
                {
                    var generic = new ApiException(500, "internal_error", "An unexpected proxy error occurred.", "api_error");
                    if (context.Response.HasStarted)
                    {
                        await ApiErrorResponder.WriteSseErrorAsync(context, generic, context.RequestAborted);
                        return;
                    }

                    var style = ApiErrorResponder.DetectStyle(context.Request);
                    var result = ApiErrorResponder.ToResult(generic, style);
                    await result.ExecuteAsync(context);
                }
            });

            app.UseStatusCodePages(async statusCodeContext =>
            {
                var http = statusCodeContext.HttpContext;
                if (http.Response.HasStarted)
                {
                    return;
                }

                if (!http.Request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var style = ApiErrorResponder.DetectStyle(http.Request);
                if (http.Response.StatusCode == StatusCodes.Status404NotFound)
                {
                    var ex = new ApiException(404, "not_found", $"Route '{http.Request.Path}' was not found.");
                    var result = ApiErrorResponder.ToResult(ex, style);
                    await result.ExecuteAsync(http);
                }
            });

            app.MapGet("/health", (ICopilotBackend b) => Results.Json(new { status = "ok", default_model = b.DefaultModel }));
            OpenAiEndpoints.Map(app);
            OpenAiResponsesEndpoint.Map(app);
            AnthropicEndpoints.Map(app);
            await app.StartAsync();
            return app;
        }
    }
}
