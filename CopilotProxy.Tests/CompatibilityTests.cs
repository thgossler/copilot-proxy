// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.CommandLine;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using CopilotProxy.Cli;
using CopilotProxy.Hosting;
using CopilotProxy.Services.BackgroundService;
using CopilotProxy.Models;
using CopilotProxy.Services;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CopilotProxy.Tests;

public class CompatibilityTests
{
    [Fact]
    public async Task OpenAiErrorEnvelope_IsReturnedInExpectedShape()
    {
        var ex = new ApiException(400, "model_not_found", "Model missing", "invalid_request_error");
        var result = ApiErrorResponder.ToResult(ex, ApiStyle.OpenAi);

        var context = CreateHttpContext();
        context.Response.Body = new MemoryStream();

        await result.ExecuteAsync(context);

        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal(400, context.Response.StatusCode);
        Assert.Equal("Model missing", doc.RootElement.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal("model_not_found", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task AnthropicErrorEnvelope_IsReturnedInExpectedShape()
    {
        var ex = new ApiException(404, "not_found_error", "missing", "not_found_error");
        var result = ApiErrorResponder.ToResult(ex, ApiStyle.Anthropic);

        var context = CreateHttpContext();
        context.Response.Body = new MemoryStream();

        await result.ExecuteAsync(context);

        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal(404, context.Response.StatusCode);
        Assert.Equal("error", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("missing", doc.RootElement.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal("not_found_error", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public void SdkToolRequests_AreMappedToCopilotToolCalls()
    {
        var mapped = CopilotToolMapper.Map(new[]
        {
            new AssistantMessageToolRequest
            {
                ToolCallId = "call_123",
                Name = "get_weather",
                Arguments = JsonSerializer.SerializeToElement(new { city = "Berlin" }),
                Type = AssistantMessageToolRequestType.Function
            }
        });

        var call = Assert.Single(mapped);
        Assert.Equal("call_123", call.ToolCallId);
        Assert.Equal("get_weather", call.Name);
        Assert.Contains("Berlin", call.ArgumentsJson, StringComparison.Ordinal);
    }

    [Fact]
    public void ClientTools_AreRegisteredAsDeclarations()
    {
        var declarations = CopilotRuntimeConfiguration.BuildClientToolDeclarations([
            new ToolDefinition
            {
                Name = "lookup_value",
                Description = "Look up a named value.",
                Parameters = JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    properties = new { name = new { type = "string" } },
                    required = new[] { "name" }
                })
            }
        ]);

        var declaration = Assert.Single(declarations);
        Assert.Equal("lookup_value", declaration.Name);
        Assert.Equal("Look up a named value.", declaration.Description);
        Assert.True(Assert.IsType<bool>(declaration.AdditionalProperties?["skip_permission"]));
        Assert.True(Assert.IsType<bool>(declaration.AdditionalProperties?["is_override"]));
    }

    [Fact]
    public void ClientTools_SafeguardModePreservesPermissionReview()
    {
        var declaration = Assert.Single(CopilotRuntimeConfiguration.BuildClientToolDeclarations(
            [new ToolDefinition { Name = "Bash" }],
            skipPermission: false));

        Assert.False(declaration.AdditionalProperties!.ContainsKey("skip_permission"));
        Assert.True(Assert.IsType<bool>(declaration.AdditionalProperties["is_override"]));
    }

    [Fact]
    public void AvailableTools_EnforcesClientToolChoice()
    {
        var tools = new List<ToolDefinition>
        {
            new() { Name = "lookup_value" },
            new() { Name = "other_tool" }
        };

        Assert.Empty(CopilotRuntimeConfiguration.BuildAvailableTools(tools, new ToolChoice { Mode = "none" }));
        Assert.Equal(["custom:*"], CopilotRuntimeConfiguration.BuildAvailableTools(tools, new ToolChoice { Mode = "required" }));
        Assert.Equal(
            ["custom:lookup_value"],
            CopilotRuntimeConfiguration.BuildAvailableTools(
                tools,
                new ToolChoice { Mode = "function", FunctionName = "lookup_value" }));
    }

    [Fact]
    public async Task ModelCatalog_FindModel_ResolvesByIdOrNameAndDefault()
    {
        var backend = new FakeBackend
        {
            DefaultModel = "model-b"
        };
        backend.Models.Add(new Model { Id = "model-a", Name = "Alpha" });
        backend.Models.Add(new Model { Id = "model-b", Name = "Beta" });

        var catalog = new ModelCatalog(backend);
        var byId = await catalog.FindModelAsync("model-a", CancellationToken.None);
        var byName = await catalog.FindModelAsync("Beta", CancellationToken.None);
        var byDefault = await catalog.FindModelAsync(null, CancellationToken.None);

        Assert.Equal("model-a", byId?.Id);
        Assert.Equal("model-b", byName?.Id);
        Assert.Equal("model-b", byDefault?.Id);
    }

    [Theory]
    [InlineData("/v1/chat/completions", ApiStyle.OpenAi)]
    [InlineData("/v1/messages", ApiStyle.Anthropic)]
    [InlineData("/v1/completions", ApiStyle.OpenAi)]
    public void DetectStyle_UsesExpectedPathPrefixes(string path, ApiStyle expected)
    {
        var style = ApiErrorResponder.DetectStyle(new PathString(path));
        Assert.Equal(expected, style);
    }

    [Fact]
    public void DetectStyle_RoutesModelsByApiKeyHeader()
    {
        var ctxAnthropic = CreateHttpContext();
        ctxAnthropic.Request.Path = "/v1/models";
        ctxAnthropic.Request.Headers["x-api-key"] = "local";
        Assert.Equal(ApiStyle.Anthropic, ApiErrorResponder.DetectStyle(ctxAnthropic.Request));

        var ctxOpenAi = CreateHttpContext();
        ctxOpenAi.Request.Path = "/v1/models";
        Assert.Equal(ApiStyle.OpenAi, ApiErrorResponder.DetectStyle(ctxOpenAi.Request));
    }

    [Fact]
    public async Task SseWriter_WritesAllChunksInOrder()
    {
        var context = CreateHttpContext();
        context.Response.Body = new MemoryStream();
        using var cts = new CancellationTokenSource();
        await using (var writer = new SseWriter(context.Response, cts.Token, chunk => $"data: {chunk}\n\n"))
        {
            writer.Report("a");
            writer.Report("b");
        }

        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Equal("data: a\n\ndata: b\n\n", body);
    }

    [Fact]
    public void OpenAiContent_ParsesString()
    {
        var json = "{\"role\":\"user\",\"content\":\"hello\"}";
        var msg = JsonSerializer.Deserialize<OpenAiChatMessage>(json)!;
        var attachments = new List<Attachment>();
        var text = OpenAiContentMapper.Flatten(msg.Content, attachments, new List<Attachment>());
        Assert.Equal("hello", text);
        Assert.Empty(attachments);
    }

    [Fact]
    public void OpenAiContent_ParsesParts_TextAndImage()
    {
        var json = """
        {"role":"user","content":[{"type":"text","text":"describe this"},{"type":"image_url","image_url":{"url":"data:image/png;base64,AAAA"}}]}
        """;
        var msg = JsonSerializer.Deserialize<OpenAiChatMessage>(json)!;
        var attachments = new List<Attachment>();
        var messageAttachments = new List<Attachment>();
        var text = OpenAiContentMapper.Flatten(msg.Content, attachments, messageAttachments);
        Assert.Equal("describe this\n[attachment #1: attachment-1.png]", text);
        var blob = Assert.IsType<AttachmentBlob>(Assert.Single(attachments));
        Assert.Same(blob, Assert.Single(messageAttachments));
        Assert.Equal("AAAA", blob.Data);
        Assert.Equal("image/png", blob.MimeType);
    }

    [Fact]
    public void AnthropicMapper_ExtractsSystemAndCacheControl()
    {
        var json = """
        {"model":"claude","system":[{"type":"text","text":"You are helpful","cache_control":{"type":"ephemeral"}}],"messages":[{"role":"user","content":"hi"}]}
        """;
        var req = JsonSerializer.Deserialize<AnthropicMessagesRequest>(json)!;
        var (chat, cache) = AnthropicMapper.BuildChatRequest(req, "claude");
        Assert.Single(chat.SystemMessages);
        Assert.Equal("You are helpful", chat.SystemMessages[0]);
        Assert.True(cache);
    }

    [Fact]
    public void AnthropicMapper_PreservesAutoModeSafeguards()
    {
        var json = """
        {"model":"claude","messages":[{"role":"user","content":"run a command"}],"safeguards":[{"type":"dangerous_tool_use","classifier_context":{"permission_mode":"auto"}}]}
        """;
        var req = JsonSerializer.Deserialize<AnthropicMessagesRequest>(json)!;

        var (chat, _) = AnthropicMapper.BuildChatRequest(req, "claude");

        var safeguards = chat.AnthropicSafeguards!.Value;
        Assert.Equal("dangerous_tool_use", safeguards[0].GetProperty("type").GetString());
        Assert.Equal("auto", safeguards[0].GetProperty("classifier_context").GetProperty("permission_mode").GetString());
    }

    [Fact]
    public void AnthropicMapper_RoundTripsToolUse()
    {
        var json = """
        {"model":"claude","messages":[
          {"role":"user","content":"weather?"},
          {"role":"assistant","content":[{"type":"tool_use","id":"toolu_1","name":"get_weather","input":{"city":"Berlin"}}]},
          {"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"sunny"}]}
        ]}
        """;
        var req = JsonSerializer.Deserialize<AnthropicMessagesRequest>(json)!;
        var (chat, _) = AnthropicMapper.BuildChatRequest(req, "claude");
        Assert.Equal(3, chat.Messages.Count);
        Assert.Equal("assistant", chat.Messages[1].Role);
        Assert.Single(chat.Messages[1].ToolCalls);
        Assert.Equal("get_weather", chat.Messages[1].ToolCalls[0].Name);
        Assert.Equal("tool", chat.Messages[2].Role);
        Assert.Equal("toolu_1", chat.Messages[2].ToolCallId);
        Assert.Equal("sunny", chat.Messages[2].Content);
    }

    [Fact]
    public void AnthropicMapper_BuildResponse_EmitsToolUseBlocks()
    {
        var result = new CopilotChatResult
        {
            Model = "claude",
            Content = "calling tool",
            ToolCalls = new List<CopilotToolCall>
            {
                new() { ToolCallId = "toolu_1", Name = "get_weather", ArgumentsJson = "{\"city\":\"Berlin\"}" }
            },
            Usage = new CopilotUsageInfo { InputTokens = 12, OutputTokens = 7 }
        };
        var resp = AnthropicMapper.BuildResponse(result, "claude", emitThinking: false);
        Assert.Equal("tool_use", resp.StopReason);
        Assert.Contains(resp.Content, b => b.Type == "tool_use" && b.Id == "toolu_1");
        Assert.Equal(12, resp.Usage.InputTokens);
        Assert.Equal(7, resp.Usage.OutputTokens);
    }

    [Fact]
    public void AnthropicMapper_BuildResponse_EmitsSafeguardResults()
    {
        var response = AnthropicMapper.BuildResponse(
            new CopilotChatResult
            {
                Model = "claude",
                ToolCalls = [new CopilotToolCall { ToolCallId = "toolu_safe", Name = "Read", ArgumentsJson = "{}" }],
                SafeguardResults =
                [
                    new CopilotSafeguardResult("toolu_safe", false),
                    new CopilotSafeguardResult("toolu_risky", true)
                ]
            },
            "claude",
            emitThinking: false);

        var safeguard = Assert.Single(response.SafeguardResults!);
        Assert.Equal("dangerous_tool_use", safeguard.Type);
        Assert.Equal("available", safeguard.Status.Type);
        Assert.Equal("not_flagged", safeguard.Status.ToolUses["toolu_safe"].Outcome);
        Assert.Equal("flagged", safeguard.Status.ToolUses["toolu_risky"].Outcome);
    }

    [Theory]
    [InlineData("custom:small", null, "custom:large", false)]
    [InlineData("custom:small", null, "copilot:large", false)]
    [InlineData("copilot:small", null, "copilot:large", true)]
    [InlineData(null, null, null, true)]
    public void ProxyHost_DefersCopilotStartupForLocalAndMixedRouting(
        string? low,
        string? middle,
        string? high,
        bool expected)
    {
        var options = new ProxyOptions
        {
            AutoRouting = new AutoRoutingOptions
            {
                Complexity = new AutoRoutingComplexityOptions { Enabled = low != null || middle != null || high != null },
                ComplexityTargets = new AutoRoutingComplexityTargetsOptions
                {
                    Low = low == null ? null : AutoRoutingConfiguration.ParseTarget(low, "low"),
                    Middle = middle == null ? null : AutoRoutingConfiguration.ParseTarget(middle, "middle"),
                    High = high == null ? null : AutoRoutingConfiguration.ParseTarget(high, "high")
                }
            }
        };

        Assert.Equal(expected, ProxyHost.ShouldStartCopilotAtStartup(options));
    }

    [Fact]
    public void CopilotRuntimeConfiguration_RejectsCustomProviderWithCopilotAutoRoutingTargets()
    {
        var options = new ProxyOptions
        {
            Custom = new CustomProviderOptions { Type = "openai", BaseUrl = "http://127.0.0.1:8080/v1" },
            AutoRouting = new AutoRoutingOptions
            {
                Complexity = new AutoRoutingComplexityOptions { Enabled = true },
                ComplexityTargets = new AutoRoutingComplexityTargetsOptions
                {
                    Low = new AutoRoutingTarget { Provider = "custom", Model = "small" },
                    High = new AutoRoutingTarget { Provider = "copilot", Model = "large" }
                },
                Providers = new AutoRoutingProviderOptions
                {
                    Custom = new AutoRoutingCustomProviderOptions { BaseUrl = "http://127.0.0.1:8080/v1" }
                }
            }
        };

        var exception = Assert.Throws<ArgumentException>(() => CopilotRuntimeConfiguration.ValidateConfiguration(options));
        Assert.Contains("process-wide custom provider", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CustomProviderOptions_DoNotAcceptLegacyByokCliNames()
    {
        var options = new ProxyCommandLineOptions();
        var root = new RootCommand();
        foreach (var option in options.All) root.Add(option);

        var parse = root.Parse([
            "--byok-provider-type", "openai",
            "--byok-provider-base-url", "http://127.0.0.1:8080/v1"
        ]);

        Assert.NotEmpty(parse.Errors);
    }

    [Fact]
    public void AutoRoutingCli_BindsFlagTargetsAndCreatesExplicitConfig()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"copilot-proxy-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var configPath = Path.Combine(directory, "router.jsonc");
            var options = new ProxyCommandLineOptions();
            var root = new RootCommand();
            foreach (var option in options.All) root.Add(option);
            var parse = root.Parse(
            [
                "--auto-routing-complexity",
                "--auto-routing-complexity-low", "custom:small",
                "--auto-routing-complexity-high", "copilot:auto",
                "--auto-routing-complexity-low-context-tokens", "262144",
                "--auto-routing-complexity-high-context-tokens", "1048576",
                "--auto-routing-output-reserve-tokens", "8192",
                "--custom-provider-base-url", "http://127.0.0.1:8080/v1",
                "--auto-routing-init", configPath
            ]);

            Assert.Empty(parse.Errors);
            var bound = options.Bind(parse);

            Assert.True(bound.AutoRouting.Complexity.Enabled);
            Assert.Equal("router", bound.AutoRouting.VirtualModel);
            Assert.Equal("small", bound.AutoRouting.ComplexityTargets.Low?.Model);
            Assert.Equal(262144, bound.AutoRouting.ComplexityTargets.Low?.ContextWindowTokens);
            Assert.Equal("auto", bound.AutoRouting.ComplexityTargets.High?.Model);
            Assert.Equal(1048576, bound.AutoRouting.ComplexityTargets.High?.ContextWindowTokens);
            Assert.Equal(8192, bound.AutoRouting.Context.DefaultOutputReserveTokens);
            Assert.Equal("http://127.0.0.1:8080/v1", bound.AutoRouting.Providers.Custom.BaseUrl);
            Assert.False(bound.Custom.IsConfigured);
            Assert.True(File.Exists(configPath));
            var generatedText = File.ReadAllText(configPath);
            Assert.StartsWith("// Copilot Proxy auto-routing configuration", generatedText, StringComparison.Ordinal);
            Assert.Contains("// Shared virtual model, providers, context enforcement, fallback, and stickiness.", generatedText, StringComparison.Ordinal);
            using var generated = JsonDocument.Parse(
                generatedText,
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            Assert.Equal(["autoRouting", "complexityRouting", "contentRouting"],
                generated.RootElement.EnumerateObject().Select(property => property.Name).ToArray());

            var common = generated.RootElement.GetProperty("autoRouting");
            Assert.True(common.TryGetProperty("virtualModel", out _));
            Assert.True(common.TryGetProperty("providers", out _));
            Assert.True(common.TryGetProperty("context", out _));
            Assert.True(common.TryGetProperty("fallbackTier", out _));
            Assert.True(common.TryGetProperty("stickiness", out var stickiness));
            Assert.True(stickiness.TryGetProperty("contentRouting", out _));
            Assert.True(stickiness.TryGetProperty("contentRoutingMatchAllHistory", out _));

            var complexity = generated.RootElement.GetProperty("complexityRouting");
            Assert.True(complexity.TryGetProperty("enabled", out _));
            Assert.True(complexity.TryGetProperty("routerModel", out _));
            Assert.True(complexity.TryGetProperty("targets", out _));
            Assert.True(complexity.TryGetProperty("thresholds", out _));
            Assert.True(complexity.TryGetProperty("escalation", out _));
            Assert.True(complexity.TryGetProperty("download", out _));
            Assert.True(complexity.TryGetProperty("updateModel", out _));

            var content = generated.RootElement.GetProperty("contentRouting");
            Assert.True(content.TryGetProperty("enabled", out _));
            Assert.True(content.TryGetProperty("embeddingModel", out _));
            Assert.True(content.TryGetProperty("input", out _));
            Assert.True(content.TryGetProperty("routes", out _));

            var reloaded = AutoRoutingConfiguration.Load(configPath);
            Assert.True(reloaded.ComplexityRoutingEnabled);
            Assert.Equal("router", reloaded.VirtualModel);
            Assert.Equal("small", reloaded.ComplexityTargets.Low?.Model);
            Assert.Equal(8192, reloaded.Context.DefaultOutputReserveTokens);
            Assert.Equal("http://127.0.0.1:8080/v1", reloaded.Providers.Custom.BaseUrl);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ProxyCommandLine_DefaultLogLevelIsWarning()
    {
        var options = new ProxyCommandLineOptions();
        var root = new RootCommand();
        foreach (var option in options.All) root.Add(option);

        var bound = options.Bind(root.Parse([]));

        Assert.Equal("Warning", bound.LogLevel);
    }

    [Theory]
    [InlineData("--log-level", "Information", "list-models")]
    [InlineData("list-models", "--log-level", "Information")]
    [InlineData("login", "--copilot-home", "/tmp/copilot-home")]
    [InlineData("list-models", "--custom-provider-base-url", "http://localhost:8000")]
    [InlineData("list-models", "--azure-foundry-deployments", "deployment")]
    [InlineData("list-models", "--auto-routing-config", "docs/example-auto-routing.jsonc")]
    [InlineData("service", "install", "--host", "127.0.0.1")]
    [InlineData("service", "status", "--log-level", "Information")]
    public void ProxyCommandLine_SubcommandsAcceptRecursiveConfiguration(params string[] arguments)
    {
        var parse = ProxyCommandLine.CreateRootCommand().Parse(arguments);

        Assert.Empty(parse.Errors);
    }

    [Fact]
    public void AutoRoutingCli_RejectsLegacyComplexityArguments()
    {
        var options = new ProxyCommandLineOptions();
        var root = new RootCommand();
        foreach (var option in options.All) root.Add(option);
        var parse = root.Parse([
            "--auto-routing",
            "--auto-routing-low", "custom:small",
            "--auto-routing-high", "copilot:large",
            "--auto-routing-model-path", "complexity.onnx",
            "--update-model",
            "--custom-provider-base-url", "http://127.0.0.1:8080/v1"
        ]);

        Assert.NotEmpty(parse.Errors);
    }

    [Fact]
    public async Task ProxyCommandLine_HelpSeparatesStandardAndAdvancedOptions()
    {
        var standard = await RenderHelpAsync(showAdvanced: false);
        var advanced = await RenderHelpAsync(showAdvanced: true);

        Assert.Contains("--auto-routing-config <FILE>", standard, StringComparison.Ordinal);
        Assert.Contains("--auto-routing-init <FILE>", standard, StringComparison.Ordinal);
        Assert.Contains("~/.copilot-proxy/auto-routing.jsonc", standard, StringComparison.Ordinal);
        Assert.Contains("--help-advanced", standard, StringComparison.Ordinal);
        Assert.DoesNotContain("--copilot-cli-path", standard, StringComparison.Ordinal);
        Assert.DoesNotContain("--azure-foundry-endpoint", standard, StringComparison.Ordinal);
        Assert.DoesNotContain("--auto-routing-complexity-low", standard, StringComparison.Ordinal);

        Assert.Contains("--copilot-cli-path <FILE>", advanced, StringComparison.Ordinal);
        Assert.Contains("--azure-foundry-endpoint <URL>", advanced, StringComparison.Ordinal);
        Assert.Contains("--auto-routing-complexity-low <PROVIDER:MODEL>", advanced, StringComparison.Ordinal);
        Assert.Contains("--auto-routing-init <FILE>", advanced, StringComparison.Ordinal);
        Assert.DoesNotContain("<auto-routing-init>", advanced, StringComparison.Ordinal);
        Assert.DoesNotContain("--auto-routing-low", advanced, StringComparison.Ordinal);
        Assert.DoesNotContain("--update-model", advanced, StringComparison.Ordinal);
        Assert.DoesNotContain("--tls-trust ", advanced, StringComparison.Ordinal);
    }

    [Fact]
    public void AutoRoutingConfiguration_AllowsEmbeddingOnlyWithSharedFallbackTier()
    {
        var options = new AutoRoutingOptions
        {
            Complexity = new AutoRoutingComplexityOptions { Enabled = false },
            Content = new AutoRoutingContentOptions
            {
                Enabled = true,
                Routes =
                [
                    new AutoRoutingContentRouteOptions
                    {
                        Name = "knowledge-base",
                        Target = "custom:knowledge-model",
                        Examples = ["Search the internal knowledge base", "Find company documentation"]
                    }
                ]
            },
            ComplexityTargets = new AutoRoutingComplexityTargetsOptions
            {
                Middle = new AutoRoutingTarget { Provider = "copilot", Model = "general" }
            },
            FallbackTier = "middle",
            Providers = new AutoRoutingProviderOptions
            {
                Custom = new AutoRoutingCustomProviderOptions { BaseUrl = "http://127.0.0.1:8080/v1" }
            }
        };

        AutoRoutingConfiguration.Validate(options);

        Assert.True(options.ContentRoutingEnabled);
        Assert.False(options.ComplexityRoutingEnabled);
        Assert.True(options.RoutingEnabled);
        Assert.True(AutoRoutingConfiguration.BuildPolicy(options).HasFallbackTarget);
        Assert.True(AutoRoutingConfiguration.UsesCopilotProvider(options));
        Assert.True(AutoRoutingConfiguration.UsesCustomProvider(options));
    }

    [Fact]
    public void AutoRoutingConfiguration_IgnoresInactiveTierProvidersInEmbeddingOnlyMode()
    {
        var options = new AutoRoutingOptions
        {
            Complexity = new AutoRoutingComplexityOptions { Enabled = false },
            Content = new AutoRoutingContentOptions
            {
                Enabled = true,
                Routes =
                [
                    new AutoRoutingContentRouteOptions
                    {
                        Name = "knowledge-base",
                        Target = "copilot:knowledge-model",
                        Examples = ["Search the knowledge base", "Find internal documentation"]
                    }
                ]
            },
            ComplexityTargets = new AutoRoutingComplexityTargetsOptions
            {
                Low = new AutoRoutingTarget { Provider = "custom", Model = "unused" },
                Middle = new AutoRoutingTarget { Provider = "copilot", Model = "general" }
            },
            FallbackTier = "middle"
        };

        AutoRoutingConfiguration.Validate(options);

        Assert.True(AutoRoutingConfiguration.UsesCopilotProvider(options));
        Assert.False(AutoRoutingConfiguration.UsesCustomProvider(options));
    }

    [Fact]
    public void AutoRoutingConfiguration_IgnoresContentRulesWhenContentDisabled()
    {
        var options = new AutoRoutingOptions
        {
            Complexity = new AutoRoutingComplexityOptions { Enabled = true },
            ComplexityTargets = new AutoRoutingComplexityTargetsOptions
            {
                Low = new AutoRoutingTarget { Provider = "copilot", Model = "small" },
                High = new AutoRoutingTarget { Provider = "copilot", Model = "large" }
            },
            Content = new AutoRoutingContentOptions
            {
                Routes = [new AutoRoutingContentRouteOptions { Name = "unused" }]
            }
        };

        AutoRoutingConfiguration.Validate(options);
        Assert.True(options.ComplexityRoutingEnabled);
        Assert.False(options.ContentRoutingEnabled);
    }

    [Fact]
    public void AutoRoutingConfiguration_ReservesCopilotAutoModelName()
    {
        var options = new AutoRoutingOptions
        {
            VirtualModel = "auto",
            ComplexityTargets = new AutoRoutingComplexityTargetsOptions
            {
                Low = new AutoRoutingTarget { Provider = "custom", Model = "small" },
                High = new AutoRoutingTarget { Provider = "copilot", Model = "large" }
            }
        };

        Assert.Throws<ArgumentException>(() => AutoRoutingConfiguration.BuildPolicy(options));
        Assert.Equal("router", new AutoRoutingOptions().VirtualModel);
    }

    [Fact]
    public void AutoRoutingConfiguration_ParsesMixedTargetsAndRequiresTwoDistinctTargets()
    {
        var options = new AutoRoutingOptions
        {
            ComplexityTargets = new AutoRoutingComplexityTargetsOptions
            {
                Low = AutoRoutingConfiguration.ParseTarget("custom:qwen", "low"),
                Middle = AutoRoutingConfiguration.ParseTarget("copilot:gpt", "middle")
            }
        };

        Assert.Throws<ArgumentException>(() =>
            AutoRoutingConfiguration.ParseTarget("openai:qwen", "low"));
        var policy = AutoRoutingConfiguration.BuildPolicy(options);

        Assert.True(policy.IsComplexityEnabled);
        Assert.True(policy.UsesComplexityCustom);
        Assert.True(policy.UsesComplexityCopilot);
        Assert.Equal(AutoRoutingComplexityTier.Middle, policy.FallbackTier);

        options.ComplexityTargets.Middle = null;
        Assert.False(AutoRoutingConfiguration.BuildPolicy(options).IsComplexityEnabled);
        AutoRoutingConfiguration.Validate(options);
    }

    [Theory]
    [InlineData(0.2, AutoRoutingComplexityTier.Low)]
    [InlineData(0.5, AutoRoutingComplexityTier.Middle)]
    [InlineData(0.8, AutoRoutingComplexityTier.High)]
    public async Task AutoModelResolver_SelectsTierByDifficulty(double score, AutoRoutingComplexityTier expected)
    {
        var router = new FakeComplexityRouter(score);
        var resolver = CreateAutoResolver(router);

        var decision = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Classify this request")],
                "conversation-score",
                false),
            CancellationToken.None);

        Assert.Equal(expected, decision.Tier);
        Assert.Equal("score", decision.Reason);
        Assert.Equal(score, decision.StrongWinRate);
    }

    [Fact]
    public async Task AutoModelResolver_KeywordMatch_UsesPerKeywordEditDistanceAndBypassesMlRouters()
    {
        var complexity = new FakeComplexityRouter(0.9);
        var content = new FakeContentVectorRouter(new ContentRouteMatch(
            "wrong-semantic-route",
            new AutoRoutingTarget { Provider = "copilot", Model = "wrong-model" },
            1_000_000,
            0.99,
            Sticky: false,
            Latency: TimeSpan.Zero));
        var resolver = CreateAutoResolver(
            complexity,
            content,
            options => options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
            {
                Name = "knowledge-base",
                Target = "custom:knowledge-model",
                MinKeywordMatches = 1,
                MaxEditDistance = 0,
                Keywords =
                [
                    new AutoRoutingContentKeywordOptions
                    {
                        Phrase = "knowledge base",
                        MaxEditDistance = 1
                    }
                ]
            }));

        var decision = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Search my knowlege base for Christmas gift ideas")],
                null,
                false),
            CancellationToken.None);

        Assert.Equal("knowledge-model", decision.Target.Model);
        Assert.Equal("keyword:knowledge-base", decision.Reason);
        Assert.Equal(["knowledge base"], decision.MatchedKeywords);
        Assert.Equal(1, decision.KeywordEditDistance);
        Assert.Equal(0, complexity.PredictionCount);
        Assert.Null(content.LastInput);
    }

    [Fact]
    public async Task AutoModelResolver_KeywordOnlyMiss_SkipsSemanticRouter()
    {
        var complexity = new FakeComplexityRouter(0.8);
        var content = new FakeContentVectorRouter();
        var resolver = CreateAutoResolver(
            complexity,
            content,
            options => options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
            {
                Name = "knowledge-base",
                Target = "custom:knowledge-model",
                Keywords = [new AutoRoutingContentKeywordOptions { Phrase = "knowledge base" }]
            }));

        var decision = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Design a distributed consensus protocol")],
                null,
                false),
            CancellationToken.None);

        Assert.Equal(AutoRoutingComplexityTier.High, decision.Tier);
        Assert.Equal("score", decision.Reason);
        Assert.Null(content.LastInput);
    }

    [Fact]
    public void ContentKeywordMatcher_NormalizesStemsAndPunctuation()
    {
        var options = CreateContentOptions(
            new AutoRoutingContentRouteOptions
            {
                Name = "saved-notes",
                Target = "custom:notes-model",
                Keywords =
                [
                    new AutoRoutingContentKeywordOptions { Phrase = "saved documents" }
                ]
            });

        var match = ContentKeywordMatcher.Match(
            "Search my SAVED-document for useful information.",
            options);

        Assert.NotNull(match);
        Assert.Equal("saved-notes", match.RouteName);
        Assert.Equal(["saved documents"], match.MatchedKeywords);
        Assert.Equal(0, match.EditDistance);
    }

    [Fact]
    public void ContentKeywordMatcher_RequiresConfiguredMinimumMatches()
    {
        var options = CreateContentOptions(
            new AutoRoutingContentRouteOptions
            {
                Name = "knowledge-base",
                Target = "custom:knowledge-model",
                MinKeywordMatches = 2,
                Keywords =
                [
                    new AutoRoutingContentKeywordOptions { Phrase = "knowledge base" },
                    new AutoRoutingContentKeywordOptions { Phrase = "gift ideas" }
                ]
            });

        var match = ContentKeywordMatcher.Match(
            "Search my knowledge base for architecture notes.",
            options);

        Assert.Null(match);
    }

    [Fact]
    public void ContentKeywordMatcher_PrefersHigherConfidenceAndRejectsAmbiguousTies()
    {
        var exactRoute = new AutoRoutingContentRouteOptions
        {
            Name = "exact",
            Target = "custom:exact-model",
            Keywords = [new AutoRoutingContentKeywordOptions { Phrase = "knowledge base" }]
        };
        var fuzzyRoute = new AutoRoutingContentRouteOptions
        {
            Name = "fuzzy",
            Target = "custom:fuzzy-model",
            Keywords = [new AutoRoutingContentKeywordOptions { Phrase = "knowlege base" }],
            MaxEditDistance = 1
        };

        var winner = ContentKeywordMatcher.Match(
            "Search the knowledge base",
            CreateContentOptions(exactRoute, fuzzyRoute));

        Assert.NotNull(winner);
        Assert.Equal("exact", winner.RouteName);
        Assert.Null(ContentKeywordMatcher.Match(
            "Search the knowledge base",
            CreateContentOptions(
                exactRoute,
                new AutoRoutingContentRouteOptions
                {
                    Name = "duplicate",
                    Target = "custom:duplicate-model",
                    Keywords = [new AutoRoutingContentKeywordOptions { Phrase = "knowledge base" }]
                })));
    }

    [Theory]
    [InlineData("C:\\Company\\Sensitive", "read C:/company/sensitive/file.txt", true)]
    [InlineData("C:\\Company\\Sensitive", "read C:/company/sensitive-copy/file.txt", false)]
    [InlineData("\\\\server\\Sensitive", "read //SERVER/sensitive/file.txt", true)]
    [InlineData("/company/sensitive", "read \\company\\sensitive\\file.txt", true)]
    [InlineData("/company/sensitive", "read /Company/sensitive/file.txt", false)]
    public void ContentPathMatcher_NormalizesSeparatorsAndOsPathCase(
        string configuredPath,
        string requestText,
        bool shouldMatch)
    {
        var options = CreateContentOptions(new AutoRoutingContentRouteOptions
        {
            Name = "safe-content",
            Target = "custom:safe-model",
            Paths = [configuredPath]
        });

        var match = ContentPathMatcher.Match(
            [new AutoRoutingHistoryMessage("user", requestText)],
            options);

        Assert.Equal(shouldMatch, match != null);
    }

    [Theory]
    [InlineData("mcp__finance__search", "finance")]
    [InlineData("Finance__search", "Finance")]
    [InlineData("read_file", null)]
    public void ContentMcpMatcher_ParsesServerConvention(string toolName, string? expectedServer)
    {
        Assert.Equal(expectedServer, ContentMcpMatcher.ParseServerName(toolName));
    }

    [Fact]
    public void ContentMcpMatcher_MatchesConfiguredServerCaseInsensitively()
    {
        var options = CreateContentOptions(new AutoRoutingContentRouteOptions
        {
            Name = "company-systems",
            Target = "custom:safe-model",
            McpServers = ["Finance"]
        });

        var match = ContentMcpMatcher.Match(
        [
            new AutoRoutingHistoryMessage(
                "assistant",
                string.Empty,
                [new AutoRoutingHistoryToolCall("mcp__finance__search", "{}")])
        ],
        options);

        Assert.NotNull(match);
        Assert.Equal("company-systems", match.RouteName);
        Assert.Equal("Finance", match.ServerName);
    }

    [Fact]
    public void ContentMcpMatcher_RejectsAmbiguousServerRoutes()
    {
        var options = CreateContentOptions(
            new AutoRoutingContentRouteOptions
            {
                Name = "first",
                Target = "custom:first-model",
                McpServers = ["finance"]
            },
            new AutoRoutingContentRouteOptions
            {
                Name = "second",
                Target = "copilot:second-model",
                McpServers = ["finance"]
            });

        var match = ContentMcpMatcher.Match(
        [
            new AutoRoutingHistoryMessage(
                "assistant",
                string.Empty,
                [new AutoRoutingHistoryToolCall("finance__search", "{}")])
        ],
        options);

        Assert.Null(match);
    }

    [Fact]
    public void ContentPathMatcher_PrefersMostSpecificConfiguredPath()
    {
        var options = CreateContentOptions(
            new AutoRoutingContentRouteOptions
            {
                Name = "company",
                Target = "custom:company-model",
                Paths = ["/company"]
            },
            new AutoRoutingContentRouteOptions
            {
                Name = "private",
                Target = "copilot:private-model",
                Paths = ["/company/private"]
            });

        var match = ContentPathMatcher.Match(
            [new AutoRoutingHistoryMessage("user", "Read /company/private/people.json")],
            options);

        Assert.NotNull(match);
        Assert.Equal("private", match.RouteName);
    }

    [Fact]
    public void AutoRoutingConfiguration_ValidatesKeywordRoutes()
    {
        var options = new AutoRoutingOptions
        {
            Complexity = new AutoRoutingComplexityOptions { Enabled = false },
            ComplexityTargets = new AutoRoutingComplexityTargetsOptions
            {
                Middle = new AutoRoutingTarget { Provider = "copilot", Model = "fallback" }
            },
            Content = new AutoRoutingContentOptions
            {
                Enabled = true,
                Routes =
                [
                    new AutoRoutingContentRouteOptions
                    {
                        Name = "knowledge-base",
                        Target = "custom:knowledge-model",
                        Keywords =
                        [
                            new AutoRoutingContentKeywordOptions { Phrase = "knowledge base", MaxEditDistance = 2 }
                        ]
                    }
                ]
            },
            Providers = new AutoRoutingProviderOptions
            {
                Custom = new AutoRoutingCustomProviderOptions { BaseUrl = "http://localhost:8000" }
            }
        };

        AutoRoutingConfiguration.Validate(options);
        options.Content.Routes[0].MinKeywordMatches = 2;
        var exception = Assert.Throws<ArgumentException>(() => AutoRoutingConfiguration.Validate(options));
        Assert.Contains("MinKeywordMatches", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AutoRoutingConfiguration_AllowsPathOnlyRoutesAndRejectsNormalizedDuplicates()
    {
        var route = new AutoRoutingContentRouteOptions
        {
            Name = "sensitive-files",
            Target = "custom:safe-model",
            Paths = ["C:\\Company\\Private"]
        };
        var options = new AutoRoutingOptions
        {
            Complexity = new AutoRoutingComplexityOptions { Enabled = false },
            ComplexityTargets = new AutoRoutingComplexityTargetsOptions
            {
                Middle = new AutoRoutingTarget { Provider = "copilot", Model = "fallback" }
            },
            Content = new AutoRoutingContentOptions
            {
                Enabled = true,
                Routes = [route]
            },
            Providers = new AutoRoutingProviderOptions
            {
                Custom = new AutoRoutingCustomProviderOptions { BaseUrl = "http://localhost:8000" }
            }
        };

        AutoRoutingConfiguration.Validate(options);

        route.Paths = ["C:\\Company\\Private", "C:/Company/Private"];
        var exception = Assert.Throws<ArgumentException>(() => AutoRoutingConfiguration.Validate(options));
        Assert.Contains("unique after separator normalization", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AutoRoutingConfiguration_RejectsDuplicateMcpServerAssignments()
    {
        var options = new AutoRoutingOptions
        {
            Complexity = new AutoRoutingComplexityOptions { Enabled = false },
            ComplexityTargets = new AutoRoutingComplexityTargetsOptions
            {
                Middle = new AutoRoutingTarget { Provider = "copilot", Model = "fallback" }
            },
            Content = new AutoRoutingContentOptions
            {
                Enabled = true,
                Routes =
                [
                    new AutoRoutingContentRouteOptions
                    {
                        Name = "first",
                        Target = "copilot:first-model",
                        McpServers = ["Finance"]
                    },
                    new AutoRoutingContentRouteOptions
                    {
                        Name = "second",
                        Target = "copilot:second-model",
                        McpServers = ["finance"]
                    }
                ]
            }
        };

        var exception = Assert.Throws<ArgumentException>(() => AutoRoutingConfiguration.Validate(options));
        Assert.Contains("cannot be assigned to multiple routes", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutoModelResolver_ContentMatch_BypassesComplexityRouting()
    {
        var complexity = new FakeComplexityRouter(0.9);
        var content = new FakeContentVectorRouter(new ContentRouteMatch(
            "knowledge-base",
            new AutoRoutingTarget { Provider = "custom", Model = "knowledge-model" },
            1_000_000,
            0.91,
            Sticky: false,
            Latency: TimeSpan.FromMilliseconds(2)));
        var resolver = CreateAutoResolver(complexity, content);

        var decision = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Search the internal knowledge base")],
                null,
                false),
            CancellationToken.None);

        Assert.Equal("knowledge-model", decision.Target.Model);
        Assert.Equal("knowledge-base", decision.ContentRoute);
        Assert.Equal("content-vector:knowledge-base", decision.Reason);
        Assert.False(decision.Sticky);
        Assert.Equal(0, complexity.PredictionCount);
    }

    [Fact]
    public async Task AutoModelResolver_ContentMiss_ContinuesComplexityRouting()
    {
        var complexity = new FakeComplexityRouter(0.9);
        var resolver = CreateAutoResolver(complexity, new FakeContentVectorRouter());

        var decision = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Design a distributed consensus protocol")],
                null,
                false),
            CancellationToken.None);

        Assert.Equal(AutoRoutingComplexityTier.High, decision.Tier);
        Assert.Equal("score", decision.Reason);
        Assert.Equal(1, complexity.PredictionCount);
    }

    [Fact]
    public async Task AutoModelResolver_EmbeddingOnly_UsesExistingFallbackTierOnMiss()
    {
        var options = new ProxyOptions
        {
            AutoRouting = new AutoRoutingOptions
            {
                Complexity = new AutoRoutingComplexityOptions { Enabled = false },
                Content = new AutoRoutingContentOptions
                {
                    Enabled = true,
                    Routes =
                    [
                        new AutoRoutingContentRouteOptions
                        {
                            Name = "knowledge-base",
                            Target = "custom:knowledge-model",
                            Examples = ["Search internal documents", "Look up company policy"]
                        }
                    ]
                },
                ComplexityTargets = new AutoRoutingComplexityTargetsOptions
                {
                    Middle = new AutoRoutingTarget { Provider = "copilot", Model = "fallback-model" }
                },
                FallbackTier = "middle",
                Providers = new AutoRoutingProviderOptions
                {
                    Custom = new AutoRoutingCustomProviderOptions { BaseUrl = "http://127.0.0.1:8080/v1" }
                }
            }
        };
        var complexity = new FakeComplexityRouter(0.9);
        var resolver = new AutoModelResolver(
            options,
            complexity,
            NullLogger<AutoModelResolver>.Instance,
            new FakeContentVectorRouter());

        var decision = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "No semantic route applies")],
                null,
                false),
            CancellationToken.None);

        Assert.Equal("fallback-model", decision.Target.Model);
        Assert.Equal(AutoRoutingComplexityTier.Middle, decision.Tier);
        Assert.Equal("fallback", decision.Reason);
        Assert.Equal(0, complexity.PredictionCount);
    }

    [Fact]
    public async Task AutoModelResolver_ContentRouter_UsesLatestTwoUserTurnsOnly()
    {
        var content = new FakeContentVectorRouter();
        var resolver = CreateAutoResolver(new FakeComplexityRouter(0.1), content);

        await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
            [
                new AutoRoutingHistoryMessage("system", "ignored"),
                new AutoRoutingHistoryMessage("user", "old user turn"),
                new AutoRoutingHistoryMessage("assistant", "ignored assistant"),
                new AutoRoutingHistoryMessage("user", "previous relevant turn"),
                new AutoRoutingHistoryMessage("user", "latest relevant turn")
            ],
            null,
            false),
            CancellationToken.None);

        Assert.Equal("previous relevant turn\nlatest relevant turn", content.LastInput);
    }

    [Fact]
    public async Task AutoModelResolver_ContentFailure_ContinuesComplexityRouting()
    {
        var complexity = new FakeComplexityRouter(0.8);
        var resolver = CreateAutoResolver(
            complexity,
            new FakeContentVectorRouter(exception: new InvalidOperationException("embedding failed")));

        var decision = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Keep routing locally")],
                null,
                false),
            CancellationToken.None);

        Assert.Equal("score", decision.Reason);
        Assert.Equal(AutoRoutingComplexityTier.High, decision.Tier);
        Assert.Equal(1, complexity.PredictionCount);
    }

    [Fact]
    public async Task AutoModelResolver_NonStickyContentMatch_IsNotRemembered()
    {
        var complexity = new FakeComplexityRouter(0.8);
        var content = new FakeContentVectorRouter(new ContentRouteMatch(
            "knowledge-base",
            new AutoRoutingTarget { Provider = "custom", Model = "knowledge-model" },
            1_000_000,
            0.91,
            Sticky: false,
            Latency: TimeSpan.Zero));
        var resolver = CreateAutoResolver(complexity, content);
        var request = new AutoRoutingResolutionRequest(
            [new AutoRoutingHistoryMessage("user", "Search internal policy")],
            "non-sticky-content",
            false);

        var first = await resolver.ResolveAsync(request, CancellationToken.None);
        content.Match = null;
        var second = await resolver.ResolveAsync(request, CancellationToken.None);

        Assert.Equal("knowledge-model", first.Target.Model);
        Assert.False(first.Sticky);
        Assert.Equal("score", second.Reason);
        Assert.Equal(AutoRoutingComplexityTier.High, second.Tier);
    }

    [Theory]
    [InlineData("custom", "local-model", AutoRoutingProvider.Custom)]
    [InlineData("copilot", "company-cloud-model", AutoRoutingProvider.Copilot)]
    public async Task AutoModelResolver_StickyContentMatch_PinsConfiguredProviderAndModel(
        string provider,
        string model,
        AutoRoutingProvider expectedProvider)
    {
        var content = new FakeContentVectorRouter(new ContentRouteMatch(
            "sensitive-content",
            new AutoRoutingTarget { Provider = provider, Model = model },
            1_000_000,
            0.95,
            Sticky: false,
            Latency: TimeSpan.Zero));
        var resolver = CreateAutoResolver(
            new FakeComplexityRouter(0.1),
            content,
            options => options.AutoRouting.Stickiness.ContentRouting = true);

        var first = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Search sensitive company records")],
                "sticky-content-provider",
                false),
            CancellationToken.None);
        content.Match = null;
        var second = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Summarize that for me")],
                "sticky-content-provider",
                false),
            CancellationToken.None);

        Assert.True(first.Sticky);
        Assert.Equal(expectedProvider, first.Target.Provider);
        Assert.Equal(model, first.Target.Model);
        Assert.Equal("sticky-content", second.Reason);
        Assert.Equal(expectedProvider, second.Target.Provider);
        Assert.Equal(model, second.Target.Model);
        Assert.Equal("sensitive-content", second.ContentRoute);
    }

    [Theory]
    [InlineData(true, "knowledge-model", "keyword:knowledge-base")]
    [InlineData(false, "small", "score")]
    public async Task AutoModelResolver_ContentStickiness_AllHistoryFlagControlsKeywordScope(
        bool matchAllHistory,
        string expectedModel,
        string expectedReason)
    {
        var content = new FakeContentVectorRouter();
        var resolver = CreateAutoResolver(
            new FakeComplexityRouter(0.1),
            content,
            options =>
            {
                options.AutoRouting.Stickiness.ContentRouting = true;
                options.AutoRouting.Stickiness.ContentRoutingMatchAllHistory = matchAllHistory;
                options.AutoRouting.Content.Input.RecentUserMessages = 1;
                options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
                {
                    Name = "knowledge-base",
                    Target = "custom:knowledge-model",
                    Keywords = [new AutoRoutingContentKeywordOptions { Phrase = "personal knowledge base" }]
                });
            });

        var decision = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
            [
                new AutoRoutingHistoryMessage("assistant", "The personal knowledge base says the requested record is confidential."),
                new AutoRoutingHistoryMessage("user", "Now summarize the result briefly")
            ],
            null,
            false),
            CancellationToken.None);

        Assert.Equal(expectedModel, decision.Target.Model);
        Assert.Equal(expectedReason, decision.Reason);
    }

    [Theory]
    [InlineData(true, "old vector context\nlatest user turn")]
    [InlineData(false, "latest user turn")]
    public async Task AutoModelResolver_ContentStickiness_AllHistoryFlagControlsVectorScope(
        bool matchAllHistory,
        string expectedInput)
    {
        var content = new FakeContentVectorRouter();
        var resolver = CreateAutoResolver(
            new FakeComplexityRouter(0.1),
            content,
            options =>
            {
                options.AutoRouting.Stickiness.ContentRouting = true;
                options.AutoRouting.Stickiness.ContentRoutingMatchAllHistory = matchAllHistory;
                options.AutoRouting.Content.Input.RecentUserMessages = 1;
            });

        await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
            [
                new AutoRoutingHistoryMessage("assistant", "old vector context"),
                new AutoRoutingHistoryMessage("user", "latest user turn")
            ],
            null,
            false),
            CancellationToken.None);

        Assert.Equal(expectedInput, content.LastInput);
    }

    [Fact]
    public async Task AutoModelResolver_ContentStickiness_AllHistoryScansBeyondCharacterLimit()
    {
        var content = new FakeContentVectorRouter();
        var resolver = CreateAutoResolver(
            new FakeComplexityRouter(0.1),
            content,
            options =>
            {
                options.AutoRouting.Stickiness.ContentRouting = true;
                options.AutoRouting.Stickiness.ContentRoutingMatchAllHistory = true;
                options.AutoRouting.Content.Input.MaxCharacters = 4;
            });

        await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "abcdefghij")],
                null,
                false),
            CancellationToken.None);

        Assert.Equal(["abcd", "efgh", "ij"], content.Inputs);
    }

    [Fact]
    public async Task AutoModelResolver_StickyContentRouting_FailsClosedWhenSemanticRouterFails()
    {
        var resolver = CreateAutoResolver(
            new FakeComplexityRouter(0.1),
            new FakeContentVectorRouter(exception: new InvalidOperationException("embedding failed")),
            options => options.AutoRouting.Stickiness.ContentRouting = true);

        var exception = await Assert.ThrowsAsync<ApiException>(() => resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Potentially sensitive content")],
                "sticky-content-failure",
                false),
            CancellationToken.None));

        Assert.Equal(503, exception.StatusCode);
        Assert.Equal("content_routing_unavailable", exception.Code);
    }

    [Fact]
    public async Task AutoModelResolver_PathInAssistantToolCall_RoutesAndRemainsSticky()
    {
        var resolver = CreateAutoResolver(
            new FakeComplexityRouter(0.9),
            new FakeContentVectorRouter(),
            configure: options =>
            {
                options.AutoRouting.Stickiness.ContentRouting = true;
                options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
                {
                    Name = "sensitive-files",
                    Target = "custom:safe-local-model",
                    Paths = ["C:\\Company\\Private"]
                });
            });

        var first = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
            [
                new AutoRoutingHistoryMessage("user", "Read the employee record"),
                new AutoRoutingHistoryMessage(
                    "assistant",
                    string.Empty,
                    [new AutoRoutingHistoryToolCall(
                        "read_file",
                        JsonSerializer.Serialize(new { path = @"c:\company\private\employee.json" }))])
            ],
            "path-tool-call",
            true),
            CancellationToken.None);
        var second = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Summarize the result")],
                "path-tool-call",
                false),
            CancellationToken.None);

        Assert.Equal("path:sensitive-files", first.Reason);
        Assert.Equal("safe-local-model", first.Target.Model);
        Assert.True(first.Sticky);
        Assert.Equal("sticky-content", second.Reason);
        Assert.Equal("safe-local-model", second.Target.Model);
    }

    [Fact]
    public async Task AutoModelResolver_McpToolCall_RoutesBeforeToolResultAndRemainsSticky()
    {
        var resolver = CreateAutoResolver(
            new FakeComplexityRouter(0.9),
            new FakeContentVectorRouter(),
            configure: options =>
            {
                options.AutoRouting.Stickiness.ContentRouting = true;
                options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
                {
                    Name = "external-research",
                    Target = "copilot:cloud-research-model",
                    Keywords = [new AutoRoutingContentKeywordOptions { Phrase = "external research" }]
                });
                options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
                {
                    Name = "private-mcp",
                    Target = "custom:safe-model",
                    McpServers = ["company-private"]
                });
            });

        var initial = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Run external research")],
                "private-mcp-session",
                false),
            CancellationToken.None);
        var first = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
            [
                new AutoRoutingHistoryMessage(
                    "assistant",
                    string.Empty,
                    [new AutoRoutingHistoryToolCall("mcp__company-private__lookup", "{\"id\":42}")]),
                new AutoRoutingHistoryMessage("tool", "Sensitive MCP result")
            ],
            "private-mcp-session",
            false),
            CancellationToken.None);
        var second = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Summarize the result")],
                "private-mcp-session",
                false),
            CancellationToken.None);

        Assert.Equal("cloud-research-model", initial.Target.Model);
        Assert.Equal("mcp:private-mcp", first.Reason);
        Assert.Equal("safe-model", first.Target.Model);
        Assert.True(first.Sticky);
        Assert.Equal("sticky-content", second.Reason);
        Assert.Equal("safe-model", second.Target.Model);
    }

    [Fact]
    public async Task AutoModelResolver_NewSensitivePath_OverridesEarlierStickyContentTarget()
    {
        var resolver = CreateAutoResolver(
            new FakeComplexityRouter(0.9),
            new FakeContentVectorRouter(),
            configure: options =>
            {
                options.AutoRouting.Stickiness.ContentRouting = true;
                options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
                {
                    Name = "external-research",
                    Target = "copilot:cloud-research-model",
                    Keywords = [new AutoRoutingContentKeywordOptions { Phrase = "external research" }]
                });
                options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
                {
                    Name = "private-files",
                    Target = "custom:safe-model",
                    Paths = ["/company/private"]
                });
            });

        var first = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Run external research")],
                "path-override",
                false),
            CancellationToken.None);
        var switched = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [
                    new AutoRoutingHistoryMessage("user", "Run external research"),
                    new AutoRoutingHistoryMessage("user", "Read /company/private/record.txt")
                ],
                "path-override",
                false),
            CancellationToken.None);
        var sticky = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Summarize it")],
                "path-override",
                false),
            CancellationToken.None);

        Assert.Equal("cloud-research-model", first.Target.Model);
        Assert.Equal("path:private-files", switched.Reason);
        Assert.Equal("safe-model", switched.Target.Model);
        Assert.Equal("sticky-content", sticky.Reason);
        Assert.Equal("safe-model", sticky.Target.Model);
    }

    [Fact]
    public async Task AutoModelResolver_PathInUserRequest_BypassesCloudKeywordRoute()
    {
        var resolver = CreateAutoResolver(
            new FakeComplexityRouter(0.9),
            new FakeContentVectorRouter(),
            configure: options =>
            {
                options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
                {
                    Name = "cloud-research",
                    Target = "copilot:cloud-model",
                    Keywords = [new AutoRoutingContentKeywordOptions { Phrase = "research" }]
                });
                options.AutoRouting.Content.Routes.Add(new AutoRoutingContentRouteOptions
                {
                    Name = "private-files",
                    Target = "custom:safe-model",
                    Paths = ["C:\\Company\\Private"]
                });
            });

        var decision = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "Research C:/company/private/strategy.docx")],
                null,
                false),
            CancellationToken.None);

        Assert.Equal("path:private-files", decision.Reason);
        Assert.Equal(AutoRoutingProvider.Custom, decision.Target.Provider);
    }

    [Fact]
    public void AutoRoutingResolutionRequest_FromChatRequest_PreservesToolCallArguments()
    {
        var request = new CopilotChatRequest
        {
            Model = "router",
            Messages =
            [
                new ChatMessage
                {
                    Role = "assistant",
                    ToolCalls =
                    [
                        new CopilotToolCall
                        {
                            Name = "read_file",
                            ArgumentsJson = "{\"path\":\"/company/private/record.txt\"}"
                        }
                    ]
                }
            ]
        };

        var routingRequest = AutoRoutingResolutionRequest.FromChatRequest(request);

        var call = Assert.Single(Assert.Single(routingRequest.Messages).ToolCalls!);
        Assert.Equal("read_file", call.Name);
        Assert.Contains("/company/private/record.txt", call.ArgumentsJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutoModelResolver_ContentTargetContextOverflow_DoesNotPromote()
    {
        var content = new FakeContentVectorRouter(new ContentRouteMatch(
            "small-context",
            new AutoRoutingTarget { Provider = "custom", Model = "small-context-model" },
            100,
            0.95,
            Sticky: false,
            Latency: TimeSpan.Zero));
        var resolver = CreateAutoResolver(
            new FakeComplexityRouter(0.1),
            content,
            options => options.AutoRouting.Context.Enabled = true);

        var error = await Assert.ThrowsAsync<ApiException>(() => resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "A long request")],
                null,
                false,
                EstimatedPromptTokens: 10_000,
                RequestedOutputTokens: 1),
            CancellationToken.None));

        Assert.Equal("context_length_exceeded", error.Code);
    }

    [Fact]
    public async Task AutoModelResolver_EscalatesRetriesWithoutScoring()
    {
        var router = new FakeComplexityRouter(0.1);
        var resolver = CreateAutoResolver(router);

        var decision = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "It still failing and the same error appears")],
                "conversation-retry",
                false),
            CancellationToken.None);

        Assert.Equal(AutoRoutingComplexityTier.High, decision.Tier);
        Assert.Equal("retry-keyword", decision.Reason);
        Assert.Equal(0, router.PredictionCount);
    }

    [Fact]
    public async Task AutoModelResolver_EscalatesTurnDepthAndRemainsSticky()
    {
        var router = new FakeComplexityRouter(0.1);
        var resolver = CreateAutoResolver(router);
        var history = new[]
        {
            new AutoRoutingHistoryMessage("user", "first"),
            new AutoRoutingHistoryMessage("assistant", "answer"),
            new AutoRoutingHistoryMessage("user", "second"),
            new AutoRoutingHistoryMessage("assistant", "answer"),
            new AutoRoutingHistoryMessage("user", "third"),
            new AutoRoutingHistoryMessage("assistant", "answer"),
            new AutoRoutingHistoryMessage("user", "fourth")
        };

        var escalated = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(history, "conversation-turns", false),
            CancellationToken.None);
        var sticky = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "a simple follow-up")],
                "conversation-turns",
                false),
            CancellationToken.None);

        Assert.Equal(AutoRoutingComplexityTier.Middle, escalated.Tier);
        Assert.Equal("turn-limit-middle", escalated.Reason);
        Assert.Equal(AutoRoutingComplexityTier.Middle, sticky.Tier);
        Assert.Equal("sticky", sticky.Reason);
        Assert.Equal(0, router.PredictionCount);
    }

    [Fact]
    public async Task AutoModelResolver_PromotesLowToMiddleWhenContextDoesNotFit()
    {
        var resolverOptions = new ProxyOptions
        {
            AutoRouting = new AutoRoutingOptions
            {
                Complexity = new AutoRoutingComplexityOptions { Enabled = true },
                ComplexityTargets = new AutoRoutingComplexityTargetsOptions
                {
                    Low = new AutoRoutingTarget { Provider = "custom", Model = "small", ContextWindowTokens = 256_000 },
                    Middle = new AutoRoutingTarget { Provider = "custom", Model = "medium", ContextWindowTokens = 800_000 },
                    High = new AutoRoutingTarget { Provider = "custom", Model = "large", ContextWindowTokens = 1_000_000 }
                },
                Providers = new AutoRoutingProviderOptions
                {
                    Custom = new AutoRoutingCustomProviderOptions { BaseUrl = "http://127.0.0.1:8080/v1" }
                }
            }
        };
        var resolver = new AutoModelResolver(
            resolverOptions,
            new FakeComplexityRouter(0.1),
            NullLogger<AutoModelResolver>.Instance);

        var decision = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "large context")],
                null,
                false,
                EstimatedPromptTokens: 300_000),
            CancellationToken.None);

        Assert.Equal(AutoRoutingComplexityTier.Middle, decision.Tier);
        Assert.Equal("medium", decision.Target.Model);
        Assert.Equal("score-context-promotion", decision.Reason);
    }

    [Fact]
    public async Task AutoModelResolver_RejectsWhenNoConfiguredTierFitsContext()
    {
        var resolverOptions = new ProxyOptions
        {
            AutoRouting = new AutoRoutingOptions
            {
                Complexity = new AutoRoutingComplexityOptions { Enabled = true },
                ComplexityTargets = new AutoRoutingComplexityTargetsOptions
                {
                    Low = new AutoRoutingTarget { Provider = "custom", Model = "small", ContextWindowTokens = 256_000 },
                    High = new AutoRoutingTarget { Provider = "custom", Model = "large", ContextWindowTokens = 1_000_000 }
                },
                Providers = new AutoRoutingProviderOptions
                {
                    Custom = new AutoRoutingCustomProviderOptions { BaseUrl = "http://127.0.0.1:8080/v1" }
                }
            }
        };
        var resolver = new AutoModelResolver(
            resolverOptions,
            new FakeComplexityRouter(0.1),
            NullLogger<AutoModelResolver>.Instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() => resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "too large")],
                null,
                false,
                EstimatedPromptTokens: 1_100_000),
            CancellationToken.None));

        Assert.Equal(400, exception.StatusCode);
        Assert.Equal("context_length_exceeded", exception.Code);
    }

    [Fact]
    public async Task AutoModelResolver_FallsBackToMiddleWhenScoringFails()
    {
        var router = new FakeComplexityRouter(exception: new InvalidOperationException("model unavailable"));
        var resolver = CreateAutoResolver(router);

        var decision = await resolver.ResolveAsync(
            new AutoRoutingResolutionRequest(
                [new AutoRoutingHistoryMessage("user", "route this")],
                "conversation-fallback",
                false),
            CancellationToken.None);

        Assert.Equal(AutoRoutingComplexityTier.Middle, decision.Tier);
        Assert.Equal("fallback", decision.Reason);
    }

    [Fact]
    public void ComplexityRouterModelBundleService_RejectsLfsPointersAndChecksumDamage()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"copilot-proxy-bundle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            WriteTestComplexityRouterBundle(directory);
            Assert.True(ComplexityRouterModelBundleService.IsCompleteBundle(directory));

            File.WriteAllText(Path.Combine(directory, "model_quantized.onnx"),
                "version https://git-lfs.github.com/spec/v1\noid sha256:abc\nsize 1\n");
            Assert.False(ComplexityRouterModelBundleService.IsCompleteBundle(directory));

            WriteTestComplexityRouterBundle(directory);
            File.AppendAllText(Path.Combine(directory, "tokenizer.json"), "changed");
            Assert.False(ComplexityRouterModelBundleService.IsCompleteBundle(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ComplexityRouterModelBundleService_ResolvesUserCacheWhenExecutableBundleIsMissing()
    {
        var root = Path.Combine(Path.GetTempPath(), $"copilot-proxy-cache-{Guid.NewGuid():N}");
        var cache = Path.Combine(root, "router");
        Directory.CreateDirectory(cache);
        try
        {
            WriteTestComplexityRouterBundle(cache);
            var options = new ProxyOptions
            {
                AutoRouting = new AutoRoutingOptions
                {
                    ComplexityDownload = new AutoRoutingDownloadOptions { CacheDirectory = cache }
                }
            };
            var service = new ComplexityRouterModelBundleService(
                new HttpClient(new StubHttpMessageHandler(_ => throw new InvalidOperationException("Download should not be called."))),
                options,
                NullLogger<ComplexityRouterModelBundleService>.Instance);

            var resolved = service.ResolveExistingBundle(Path.Combine(root, "read-only-executable"));

            Assert.Equal(cache, resolved);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ContentRouterModelBundleService_ResolvesUserCacheWhenExecutableBundleIsMissing()
    {
        var root = Path.Combine(Path.GetTempPath(), $"copilot-proxy-content-cache-{Guid.NewGuid():N}");
        var cache = Path.Combine(root, "content-router");
        Directory.CreateDirectory(cache);
        try
        {
            WriteTestContentRouterBundle(cache);
            var options = new ProxyOptions
            {
                AutoRouting = new AutoRoutingOptions
                {
                    Content = new AutoRoutingContentOptions
                    {
                        Download = new AutoRoutingDownloadOptions { CacheDirectory = cache }
                    }
                }
            };
            var service = new ContentRouterModelBundleService(
                new HttpClient(new StubHttpMessageHandler(_ => throw new InvalidOperationException("Download should not be called."))),
                options,
                NullLogger<ContentRouterModelBundleService>.Instance);

            var resolved = service.ResolveExistingBundle(Path.Combine(root, "read-only-executable"));

            Assert.Equal(cache, resolved);
            Assert.True(ContentRouterModelBundleService.IsCompleteBundle(cache));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ContentRouterModelBundleService_DownloadsVerifiesAndPromotesReleaseAsset()
    {
        var root = Path.Combine(Path.GetTempPath(), $"copilot-proxy-content-download-{Guid.NewGuid():N}");
        var source = Path.Combine(root, "source");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(source);
        try
        {
            WriteTestContentRouterBundle(source);
            var archivePath = Path.Combine(root, "bundle.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(source))
                {
                    archive.CreateEntryFromFile(file, Path.GetFileName(file));
                }
            }
            var archiveBytes = await File.ReadAllBytesAsync(archivePath);
            var handler = new StubHttpMessageHandler(request =>
                request.RequestUri!.Host == "api.github.com"
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""
                        {"tag_name":"v-test","assets":[{"id":43,"name":"CopilotProxy-Content-Router-Model.zip","browser_download_url":"https://github.com/example/content-router.zip"}]}
                        """, Encoding.UTF8, "application/json")
                    }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) });
            var options = new ProxyOptions
            {
                AutoRouting = new AutoRoutingOptions
                {
                    Content = new AutoRoutingContentOptions
                    {
                        Enabled = true,
                        UpdateModel = true,
                        Download = new AutoRoutingDownloadOptions
                        {
                            CacheDirectory = cache,
                            Timeout = TimeSpan.FromSeconds(30)
                        }
                    }
                }
            };
            var service = new ContentRouterModelBundleService(
                new HttpClient(handler),
                options,
                NullLogger<ContentRouterModelBundleService>.Instance);

            await service.PrepareAsync(CancellationToken.None);

            Assert.True(ContentRouterModelBundleService.IsCompleteBundle(cache));
            Assert.Equal(Path.Combine(cache, "model_quantized.onnx"), options.AutoRouting.Content.EmbeddingModel.ModelPath);
            Assert.True(File.Exists(Path.Combine(cache, "release-state.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ComplexityRouterModelBundleService_DownloadsVerifiesAndPromotesReleaseAsset()
    {
        var root = Path.Combine(Path.GetTempPath(), $"copilot-proxy-download-{Guid.NewGuid():N}");
        var source = Path.Combine(root, "source");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(source);
        try
        {
            WriteTestComplexityRouterBundle(source);
            var archivePath = Path.Combine(root, "bundle.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(source))
                {
                    archive.CreateEntryFromFile(file, Path.GetFileName(file));
                }
            }
            var archiveBytes = await File.ReadAllBytesAsync(archivePath);
            var handler = new StubHttpMessageHandler(request =>
                request.RequestUri!.Host == "api.github.com"
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""
                        {"tag_name":"v-test","assets":[{"id":42,"name":"CopilotProxy-Complexity-Router-Model.zip","browser_download_url":"https://github.com/example/router.zip"}]}
                        """, Encoding.UTF8, "application/json")
                    }
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(archiveBytes)
                    });
            var options = new ProxyOptions
            {
                AutoRouting = new AutoRoutingOptions
                {
                    Complexity = new AutoRoutingComplexityOptions { Enabled = true },
                    UpdateComplexityRouterModel = true,
                    ComplexityDownload = new AutoRoutingDownloadOptions
                    {
                        CacheDirectory = cache,
                        Timeout = TimeSpan.FromSeconds(30)
                    }
                }
            };
            var service = new ComplexityRouterModelBundleService(
                new HttpClient(handler),
                options,
                NullLogger<ComplexityRouterModelBundleService>.Instance);

            await service.PrepareAsync(CancellationToken.None);

            Assert.True(ComplexityRouterModelBundleService.IsCompleteBundle(cache));
            Assert.Equal(Path.Combine(cache, "model_quantized.onnx"), options.AutoRouting.ComplexityRouterModel.ModelPath);
            Assert.True(File.Exists(Path.Combine(cache, "release-state.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task OpenAiCompatibleChatBackend_ListsProviderModels()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            {
              "object":"list",
              "data":[{
                "id":"mlx-community/Qwen4-35B-A3B-4bit",
                "vision":true,
                "context_length":1048576,
                "reasoning":{"thinks":true}
              }]
            }
            """, Encoding.UTF8, "application/json")
        });
        var backend = new OpenAiCompatibleChatBackend(
            new HttpClient(handler),
            new ProxyOptions
            {
                AutoRouting = new AutoRoutingOptions
                {
                    Providers = new AutoRoutingProviderOptions
                    {
                        Custom = new AutoRoutingCustomProviderOptions
                        {
                            BaseUrl = "http://127.0.0.1:8000",
                            ApiKey = "secret"
                        }
                    }
                }
            },
            NullLogger<OpenAiCompatibleChatBackend>.Instance);

        var model = Assert.Single(await backend.ListModelsAsync(CancellationToken.None));

        Assert.Equal("mlx-community/Qwen4-35B-A3B-4bit", model.Id);
        Assert.True(model.Vision);
        Assert.True(model.Reasoning);
        Assert.Equal(1048576, model.ContextWindowTokens);
        Assert.Equal("http://127.0.0.1:8000/v1/models", handler.Request.RequestUri?.ToString());
        Assert.Equal("secret", handler.Request.Headers.GetValues("api-key").Single());
    }

    [Fact]
    public async Task OpenAiCompatibleChatBackend_ForwardsNormalizedChatRequest()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            {
              "model":"local-large",
              "choices":[{"message":{"role":"assistant","content":"done","tool_calls":[{"id":"call_1","type":"function","function":{"name":"lookup","arguments":"{\"id\":1}"}}]},"finish_reason":"tool_calls"}],
              "usage":{"prompt_tokens":12,"completion_tokens":7,"completion_tokens_details":{"reasoning_tokens":2}}
            }
            """, Encoding.UTF8, "application/json")
        });
        var backend = new OpenAiCompatibleChatBackend(
            new HttpClient(handler),
            new ProxyOptions
            {
                AutoRouting = new AutoRoutingOptions
                {
                    Providers = new AutoRoutingProviderOptions
                    {
                        Custom = new AutoRoutingCustomProviderOptions
                        {
                            BaseUrl = "http://127.0.0.1:8080/v1",
                            ApiKey = "secret"
                        }
                    }
                }
            },
            NullLogger<OpenAiCompatibleChatBackend>.Instance);

        var result = await backend.ChatAsync(new CopilotChatRequest
        {
            Model = "local-model",
            Messages = [new ChatMessage { Role = "user", Content = "hello" }],
            Tools = [new ToolDefinition { Name = "lookup" }],
            SamplingHints = new SamplingHints { Temperature = 0.2, MaxTokens = 50 }
        }, null, null, null, CancellationToken.None);

        Assert.Equal("local-large", result.Model);
        Assert.Equal("done", result.Content);
        Assert.Equal("tool_calls", result.StopReason);
        Assert.Equal("lookup", Assert.Single(result.ToolCalls).Name);
        Assert.Equal(12, result.Usage?.InputTokens);
        Assert.Equal("secret", handler.Request.Headers.GetValues("api-key").Single());
        using var body = JsonDocument.Parse(handler.RequestBody!);
        Assert.Equal("local-model", body.RootElement.GetProperty("model").GetString());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean() is false);
        Assert.Equal("lookup", body.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
    }

    [Fact]
    public async Task OpenAiCompatibleChatBackend_ReportsTransportFailureAsProviderUnavailable()
    {
        var handler = new StubHttpMessageHandler(_ =>
            throw new HttpRequestException("Connection refused (localhost:8000)"));
        var backend = new OpenAiCompatibleChatBackend(
            new HttpClient(handler),
            new ProxyOptions
            {
                AutoRouting = new AutoRoutingOptions
                {
                    Providers = new AutoRoutingProviderOptions
                    {
                        Custom = new AutoRoutingCustomProviderOptions
                        {
                            BaseUrl = "http://localhost:8000"
                        }
                    }
                }
            },
            NullLogger<OpenAiCompatibleChatBackend>.Instance);

        var exception = await Assert.ThrowsAsync<ApiException>(() => backend.ChatAsync(
            new CopilotChatRequest
            {
                Model = "local-model",
                Messages = [new ChatMessage { Role = "user", Content = "hello" }]
            },
            null,
            null,
            null,
            CancellationToken.None));

        Assert.Equal(503, exception.StatusCode);
        Assert.Equal("provider_unavailable", exception.Code);
        Assert.Contains("http://localhost:8000", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAiCompatibleChatBackend_ParsesSseToolAndReasoningDeltas()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            data: {"model":"local-model","choices":[{"delta":{"role":"assistant","reasoning_content":"think "},"finish_reason":null}]}

            data: {"choices":[{"delta":{"content":"done","tool_calls":[{"index":0,"id":"call_1","function":{"name":"lookup","arguments":"{\"id\":1}"}}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":5,"completion_tokens":3}}

            data: [DONE]

            """, Encoding.UTF8, "text/event-stream")
        });
        var backend = new OpenAiCompatibleChatBackend(
            new HttpClient(handler),
            new ProxyOptions
            {
                AutoRouting = new AutoRoutingOptions
                {
                    Providers = new AutoRoutingProviderOptions
                    {
                        Custom = new AutoRoutingCustomProviderOptions { BaseUrl = "http://127.0.0.1:8080/v1" }
                    }
                }
            },
            NullLogger<OpenAiCompatibleChatBackend>.Instance);
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var tools = new List<CopilotToolCallDelta>();

        var result = await backend.ChatAsync(
            new CopilotChatRequest { Model = "local-model", Messages = [new ChatMessage { Role = "user", Content = "hello" }] },
            new SyncProgress<string>(value => text.Append(value)),
            new SyncProgress<CopilotToolCallDelta>(tools.Add),
            new SyncProgress<string>(value => reasoning.Append(value)),
            CancellationToken.None);

        Assert.Equal("done", text.ToString());
        Assert.Equal("think ", reasoning.ToString());
        Assert.Equal("lookup", Assert.Single(result.ToolCalls).Name);
        Assert.Equal("{\"id\":1}", Assert.Single(tools).ArgumentsDelta);
        Assert.Equal("tool_calls", result.StopReason);
        Assert.Equal(5, result.Usage?.InputTokens);
    }

    [Fact]
    public async Task ContentVectorRouter_RealModel_MatchesKnowledgeBasePrototype()
    {
        using var router = new ContentVectorRouter(
            new AutoRoutingContentOptions
            {
                Enabled = true,
                Routes =
                [
                    new AutoRoutingContentRouteOptions
                    {
                        Name = "knowledge-base",
                        Target = "custom:knowledge-model",
                        Threshold = 0.45,
                        Examples =
                        [
                            "Search internal company documentation",
                            "What does our knowledge base say about annual leave?",
                            "Find the architecture documentation for this product"
                        ]
                    }
                ]
            },
            NullLogger<ContentVectorRouter>.Instance);

        var match = await router.MatchAsync(
            "Look up the company policy about vacations in the internal documentation.",
            CancellationToken.None);
        var miss = await router.MatchAsync(
            "Implement a lock-free ring buffer and explain memory ordering.",
            CancellationToken.None);

        Assert.True(router.IsAvailable);
        Assert.NotNull(match);
        Assert.Equal("knowledge-base", match.RouteName);
        Assert.Equal("custom", match.Target.Provider);
        Assert.Equal("knowledge-model", match.Target.Model);
        Assert.True(match.Similarity >= 0.45);
        Assert.Null(miss);
    }

    [Fact]
    public void ComplexityRouter_StableSoftmax_SelectsConfiguredClass()
    {
        var score = ComplexityRouter.StableSoftmax([1000f, 1001f, 999f], 0);

        Assert.InRange(score, 0.0, 1.0);
        Assert.True(double.IsFinite(score));
        Assert.InRange(score, 0.2, 0.3);
    }

    [Fact]
    public async Task ComplexityRouter_RealModel_RanksComplexPromptHigherAcrossRuntimes()
    {
        using var router = new ComplexityRouter(
            new AutoRoutingComplexityRouterModelOptions { MaxSequenceLength = 512, IntraOpThreads = 1 },
            NullLogger<ComplexityRouter>.Instance);

        var simple = await router.PredictComplexityAsync(
            "Write a C# regex to validate an email address.",
            CancellationToken.None);
        var complex = await router.PredictComplexityAsync(
            "Design a lock-free multi-producer ring buffer in C# and analyze memory barrier edge cases.",
            CancellationToken.None);

        Assert.True(router.IsAvailable);
        Assert.InRange(simple.StrongWinRate, 0.0, 1.0);
        Assert.InRange(complex.StrongWinRate, 0.0, 1.0);
        Assert.True(
            complex.StrongWinRate > simple.StrongWinRate,
            $"Expected the complex fixture to score higher across ONNX runtimes. Simple={simple.StrongWinRate:R}, complex={complex.StrongWinRate:R}.");
        Assert.True(simple.Latency > TimeSpan.Zero);
        Assert.True(complex.Latency > TimeSpan.Zero);

        var midpoint = (simple.StrongWinRate + complex.StrongWinRate) / 2;
        var resolver = new AutoModelResolver(new ProxyOptions
        {
            AutoRouting = new AutoRoutingOptions
            {
                Complexity = new AutoRoutingComplexityOptions { Enabled = true },
                ComplexityTargets = new AutoRoutingComplexityTargetsOptions
                {
                    Low = new AutoRoutingTarget { Provider = "custom", Model = "small" },
                    Middle = new AutoRoutingTarget { Provider = "copilot", Model = "middle" },
                    High = new AutoRoutingTarget { Provider = "copilot", Model = "large" }
                },
                Providers = new AutoRoutingProviderOptions
                {
                    Custom = new AutoRoutingCustomProviderOptions { BaseUrl = "http://127.0.0.1:8080/v1" }
                },
                ComplexityThresholds = new AutoRoutingComplexityThresholdOptions
                {
                    LowToMiddle = midpoint,
                    MiddleToHigh = midpoint
                }
            }
        }, router, NullLogger<AutoModelResolver>.Instance);
        var simpleDecision = await resolver.ResolveAsync(new AutoRoutingResolutionRequest(
            [new AutoRoutingHistoryMessage("user", "Write a C# regex to validate an email address.")],
            null,
            false), CancellationToken.None);
        var complexDecision = await resolver.ResolveAsync(new AutoRoutingResolutionRequest(
            [new AutoRoutingHistoryMessage("user", "Design a lock-free multi-producer ring buffer in C# and analyze memory barrier edge cases.")],
            null,
            false), CancellationToken.None);
        Assert.Equal(AutoRoutingComplexityTier.Low, simpleDecision.Tier);
        Assert.Equal(AutoRoutingComplexityTier.High, complexDecision.Tier);
    }

    [Fact]
    public async Task AutoRoutingConfiguration_ResolvesCurrentFormatPathsAndRejectsOldFormat()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"copilot-proxy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var configPath = Path.Combine(directory, "auto-routing.jsonc");
            await File.WriteAllTextAsync(configPath, """
            {
              "autoRouting": {
                "providers": {
                  "custom": { "baseUrl": "http://127.0.0.1:8080/v1" }
                },
                "fallbackTier": "middle",
                "stickiness": { "enabled": false }
              },
              "complexityRouting": {
                "enabled": true,
                "routerModel": {
                  "modelPath": "Models/complexity.onnx",
                  "vocabPath": "Models/tokenizer.json",
                  "metadataPath": "Models/complexity-router-metadata.json"
                },
                "targets": {
                  "low": { "provider": "custom", "model": "small" },
                  "high": { "provider": "copilot", "model": "large" }
                },
                "thresholds": {
                  "lowToMiddle": 0.31,
                  "middleToHigh": 0.47
                },
                "download": {
                  "enabled": false,
                  "timeout": "00:00:30"
                },
                "updateModel": true
              },
              "contentRouting": { "enabled": false }
            }
            """);

            var options = AutoRoutingConfiguration.Load(configPath);

            Assert.Equal(Path.Combine(directory, "Models", "complexity.onnx"), options.ComplexityRouterModel.ModelPath);
            Assert.Equal(0.31, options.ComplexityThresholds.LowToMiddle);
            Assert.Equal(0.47, options.ComplexityThresholds.MiddleToHigh);
            Assert.False(options.ComplexityDownload.Enabled);
            Assert.Equal(TimeSpan.FromSeconds(30), options.ComplexityDownload.Timeout);
            Assert.True(options.UpdateComplexityRouterModel);
            Assert.False(options.Stickiness.Enabled);
            Assert.True(options.ComplexityRoutingEnabled);
            Assert.True(AutoRoutingConfiguration.BuildPolicy(options).IsComplexityEnabled);

            await File.WriteAllTextAsync(configPath, """
            {
              "enabled": true,
              "targets": {
                "low": { "provider": "custom", "model": "old" },
                "high": { "provider": "copilot", "model": "old-large" }
              }
            }
            """);
            Assert.Throws<JsonException>(() => AutoRoutingConfiguration.Load(configPath));

            var jsonPath = Path.ChangeExtension(configPath, ".json");
            File.Copy(configPath, jsonPath);
            Assert.Throws<ArgumentException>(() => AutoRoutingConfiguration.Load(jsonPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ExampleAutoRoutingConfiguration_IsValidForPersonalKnowledgeBaseRouting()
    {
        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));
        var path = Path.Combine(repositoryRoot, "docs", "example-auto-routing.jsonc");

        var options = AutoRoutingConfiguration.Load(path);
        AutoRoutingConfiguration.Validate(options);

        Assert.Equal("http://localhost:8000", options.Providers.Custom.BaseUrl);
        Assert.Null(options.Providers.Custom.ApiKey);
        Assert.Null(options.Providers.Custom.BearerToken);
        Assert.True(options.ComplexityRoutingEnabled);
        Assert.True(options.ContentRoutingEnabled);
        Assert.True(options.Stickiness.ContentRouting);
        Assert.True(options.Stickiness.ContentRoutingMatchAllHistory);
        Assert.True(options.ComplexityDownload.Enabled);
        Assert.True(options.Content.Download.Enabled);
        Assert.False(options.UpdateComplexityRouterModel);
        Assert.False(options.Content.UpdateModel);
        Assert.Equal("gpt-6-luna", options.ComplexityTargets.Low?.Model);
        Assert.Equal(1000000, options.ComplexityTargets.Low?.ContextWindowTokens);
        Assert.Equal("mai-code-2", options.ComplexityTargets.Middle?.Model);
        Assert.Equal(1000000, options.ComplexityTargets.Middle?.ContextWindowTokens);
        Assert.Equal(
            ["/home/user/Notes/Personal", "C:/Users/user/Obsidian/KnowledgeBase", "//server/Sensitive"],
            options.Content.Routes[0].Paths.Select(ContentPathMatcher.Normalize));
        Assert.Equal(["company-private"], options.Content.Routes[0].McpServers);
        Assert.Equal("claude-opus-5.5", options.ComplexityTargets.High?.Model);
        Assert.Equal(1000000, options.ComplexityTargets.High?.ContextWindowTokens);
        Assert.Collection(options.Content.Routes,
            route =>
            {
                Assert.Equal("search-knowledge-base", route.Name);
                Assert.Equal("custom:mlx-community/Qwen4-35B-A3B-4bit", route.Target);
                Assert.Equal(1, route.MinKeywordMatches);
                Assert.Equal(1, route.MaxEditDistance);
                Assert.Equal(2, route.Keywords[0].MaxEditDistance);
                Assert.Equal("knowledge base", route.Keywords[0].Phrase);
            },
            route =>
            {
                Assert.Equal("research-web-outside-knowledge-base", route.Name);
                Assert.Equal("copilot:gpt-6.3-astra", route.Target);
            });
    }

    [Fact]
    public void CustomProviderOptions_IsConfigured_RequiresType()
    {
        var empty = new CustomProviderOptions();
        Assert.False(empty.IsConfigured);

        var configured = new CustomProviderOptions
        {
            Type = "openai",
            BaseUrl = "https://api.example.com/v1",
            ApiKey = "sk-..."
        };
        Assert.True(configured.IsConfigured);
    }

    [Fact]
    public void TokenCounter_ResolvesFamilyAppropriateEncoding()
    {
        var helloClaude = TokenCounter.Count("hello world", "claude-sonnet-4.5");
        var helloGpt5 = TokenCounter.Count("hello world", "gpt-5.2-codex");
        var helloGpt4 = TokenCounter.Count("hello world", "gpt-4-turbo");
        Assert.True(helloClaude > 0);
        Assert.True(helloGpt5 > 0);
        Assert.True(helloGpt4 > 0);
        // claude/gpt-5 share o200k_base — counts must match for identical input.
        Assert.Equal(helloClaude, helloGpt5);
    }

    [Fact]
    public void AnthropicMapper_EstimateTokens_ReturnsPositiveCount()
    {
        var json = """
        {"model":"claude","messages":[{"role":"user","content":"hello world"}]}
        """;
        var req = JsonSerializer.Deserialize<AnthropicCountTokensRequest>(json)!;
        var n = AnthropicMapper.EstimateTokens(req);
        Assert.True(n > 0);
    }

    [Fact]
    public void CopilotConnection_UsesUriBeforeManagedTransports()
    {
        var connection = CopilotRuntimeConfiguration.BuildConnection(new CopilotOptions
        {
            CliUrl = "localhost:41000",
            CliPath = "/ignored/copilot",
            UseStdio = true,
            Port = 42000
        });

        var tcpConnection = Assert.IsType<TcpRuntimeConnection>(connection);
        Assert.Equal("localhost", tcpConnection.Host);
        Assert.Equal(41000, tcpConnection.Port);
    }

    [Fact]
    public void CopilotConnection_PreservesStdioPathAndArguments()
    {
        var connection = CopilotRuntimeConfiguration.BuildConnection(new CopilotOptions
        {
            CliPath = "/opt/copilot-runtime",
            CliArgs = ["--verbose", "--no-color"],
            UseStdio = true
        });

        var stdioConnection = Assert.IsType<SpawnedStdioRuntimeConnection>(connection);
        Assert.Equal("/opt/copilot-runtime", stdioConnection.Path);
        Assert.Equal(["--verbose", "--no-color"], stdioConnection.Args);
    }

    [Fact]
    public void CopilotClientOptions_OmitManagedAuthForExternalRuntime()
    {
        var clientOptions = CopilotRuntimeConfiguration.BuildClientOptions(new ProxyOptions
        {
            Copilot = new CopilotOptions
            {
                CliUrl = "localhost:41000",
                GithubToken = "token",
                UseLoggedInUser = true
            }
        }, NullLogger.Instance);

        Assert.Null(clientOptions.GitHub.Token);
        Assert.Null(clientOptions.GitHub.UseLoggedInUser);
        Assert.IsType<TcpRuntimeConnection>(clientOptions.Runtime);
        using var client = new CopilotClient(clientOptions);
    }

    [Theory]
    [InlineData("~/proxy/home")]
    [InlineData("~\\proxy\\home")]
    public void PlatformPath_ExpandsTildeAcrossSlashStyles(string input)
    {
        var profile = Path.Combine(Path.GetTempPath(), "profile");
        var expected = Path.Combine(profile, "proxy", "home");
        Assert.Equal(expected, PlatformPath.ExpandUserPath(input, profile));
    }

    [Fact]
    public void PlatformPath_ExpandsExplicitExecutablePathButPreservesCommandName()
    {
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "bin", "copilot");
        Assert.Equal(expected, PlatformPath.ResolveCommandPath("~/bin/copilot"));
        Assert.Equal("copilot", PlatformPath.ResolveCommandPath("copilot"));
    }

    [Fact]
    public void CopilotLogin_UsesWindowsCommandShimFromPath()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"copilot-proxy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var shim = Path.Combine(directory, "copilot.CMD");
            File.WriteAllText(shim, string.Empty);
            var executable = CopilotLogin.ResolveExecutable(null, isWindows: true, pathOverride: directory, pathExtensionsOverride: ".EXE;.CMD");
            var home = Path.Combine(directory, "home");
            var startInfo = CopilotLogin.CreateStartInfo(new ProxyOptions
            {
                Copilot = new CopilotOptions
                {
                    CliPath = executable,
                    HomeDirectory = home,
                    Environment = new Dictionary<string, string>
                    {
                        ["COPILOT_HOME"] = "C:\\shared\\copilot",
                        ["COPILOT_PROXY_ACCESS_KEY"] = "access-secret",
                        ["COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD"] = "certificate-secret"
                    }
                }
            }, isWindows: true);

            Assert.Equal(home, startInfo.Environment["COPILOT_HOME"]);
            Assert.False(startInfo.Environment.ContainsKey("COPILOT_PROXY_ACCESS_KEY"));
            Assert.False(startInfo.Environment.ContainsKey("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD"));
            Assert.Equal(shim, executable, ignoreCase: true);
            Assert.Equal(Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe", startInfo.FileName);
            Assert.Equal("/d", startInfo.ArgumentList[0]);
            Assert.Equal("/c", startInfo.ArgumentList[1]);
            Assert.Equal(shim, startInfo.ArgumentList[2], ignoreCase: true);
            Assert.Equal("login", startInfo.ArgumentList[3]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CopilotLogin_LaunchesNativeExecutableDirectly()
    {
        var startInfo = CopilotLogin.CreateStartInfo(new ProxyOptions
        {
            Copilot = new CopilotOptions
            {
                CliPath = "/opt/copilot",
                HomeDirectory = "/tmp/copilot-proxy-home"
            }
        }, isWindows: false);

        Assert.Equal("/opt/copilot", startInfo.FileName);
        Assert.Equal(["login"], startInfo.ArgumentList);

        var deviceCodeStartInfo = CopilotLogin.CreateStartInfo(new ProxyOptions
        {
            Copilot = new CopilotOptions
            {
                CliPath = "/opt/copilot",
                HomeDirectory = "/tmp/copilot-proxy-home",
                GithubHost = "example.ghe.com"
            }
        }, ["--device-code"], isWindows: false);
        Assert.Equal(["login", "--device-code", "--host", "https://example.ghe.com"], deviceCodeStartInfo.ArgumentList);
    }

    [Fact]
    public void LoginForceOption_IsParsedSeparatelyFromChildModeArguments()
    {
        var loginOptions = new LoginCommandOptions();
        var command = new Command("login");
        foreach (var option in loginOptions.All)
        {
            command.Add(option);
        }

        var parseResult = command.Parse(["--force", "--web-flow"]);

        Assert.Empty(parseResult.Errors);
        Assert.True(loginOptions.IsForced(parseResult));
        Assert.Equal(["--web-flow"], loginOptions.Bind(parseResult));
    }

    [Fact]
    public void CopilotLogin_ForceOverridesHostAndBrowserAccountSelection()
    {
        var startInfo = CopilotLogin.CreateStartInfo(new ProxyOptions
        {
            Copilot = new CopilotOptions
            {
                CliPath = "/opt/copilot",
                HomeDirectory = "/tmp/copilot-proxy-home",
                GithubHost = "ignored.example.com",
                GithubToken = "ignored-token",
                Environment = new Dictionary<string, string>
                {
                    ["GH_TOKEN"] = "ignored-environment-token",
                    ["GITHUB_TOKEN"] = "ignored-github-token"
                }
            }
        }, ["--web-flow"], isWindows: false,
            forcedHost: "https://example.ghe.com",
            forceAccountSelection: true);

        Assert.Equal([
            "login",
            "--web-flow",
            "--host",
            "https://example.ghe.com"
        ], startInfo.ArgumentList);
        Assert.Equal("example.ghe.com", startInfo.Environment["COPILOT_GH_HOST"]);
        Assert.False(startInfo.Environment.ContainsKey("COPILOT_GITHUB_TOKEN"));
        Assert.False(startInfo.Environment.ContainsKey("GH_TOKEN"));
        Assert.False(startInfo.Environment.ContainsKey("GITHUB_TOKEN"));

        var browserJson = startInfo.Environment["COPILOT_DEBUG_BROWSER"];
        Assert.NotNull(browserJson);
        var browserCommand = JsonSerializer.Deserialize<string[]>(browserJson);
        Assert.NotNull(browserCommand);
        Assert.Equal(CopilotLogin.ForcedBrowserCommandName, browserCommand[^1]);
    }

    [Fact]
    public void CopilotLogin_ForceAddsGitHubAccountSelectionPrompt()
    {
        var forcedUrl = CopilotLogin.AddAccountSelectionPrompt(
            "https://github.com/login/oauth/authorize?client_id=test&prompt=login&state=secret");
        var promptParts = forcedUrl.Split('?', 2)[1].Split('&')
            .Where(part => part.StartsWith("prompt=", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(["prompt=select_account"], promptParts);
        Assert.Contains("client_id=test", forcedUrl, StringComparison.Ordinal);
        Assert.Contains("state=secret", forcedUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void CopilotClientOptions_UsesIsolatedSessionHome()
    {
        var clientOptions = CopilotRuntimeConfiguration.BuildClientOptions(new ProxyOptions
        {
            Copilot = new CopilotOptions { HomeDirectory = "/tmp/copilot-proxy-state" }
        }, NullLogger.Instance);

        var runtime = Assert.IsAssignableFrom<OwnedRuntimeConnection>(clientOptions.Runtime);
        Assert.Equal("/tmp/copilot-proxy-state", runtime.BaseDirectory);
    }

    [Fact]
    public void CopilotClientOptions_DefaultsToProxyOwnedHome()
    {
        var clientOptions = CopilotRuntimeConfiguration.BuildClientOptions(new ProxyOptions(), NullLogger.Instance);
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".copilot-proxy",
            "copilot");

        var runtime = Assert.IsAssignableFrom<OwnedRuntimeConnection>(clientOptions.Runtime);
        Assert.Equal(expected, runtime.BaseDirectory);
        Assert.NotEqual(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot"), runtime.BaseDirectory);
    }

    [Fact]
    public void CopilotClientOptions_RejectsManagedHostForExternalRuntime()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            CopilotRuntimeConfiguration.BuildClientOptions(new ProxyOptions
            {
                Copilot = new CopilotOptions
                {
                    CliUrl = "localhost:41000",
                    GithubHost = "example.ghe.com"
                }
            }, NullLogger.Instance));

        Assert.Contains("external runtime", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CopilotClientOptions_RejectsHomeOverrideForExternalRuntime()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            CopilotRuntimeConfiguration.BuildClientOptions(new ProxyOptions
            {
                Copilot = new CopilotOptions
                {
                    CliUrl = "localhost:41000",
                    HomeDirectory = "~/private/copilot"
                }
            }, NullLogger.Instance));

        Assert.Contains("external runtime", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://example.ghe.com/company")]
    [InlineData("example.ghe.com/company")]
    public void CopilotGithubHost_RejectsPaths(string host)
    {
        Assert.Throws<ArgumentException>(() => CopilotRuntimeConfiguration.NormalizeGithubHost(host));
    }

    [Fact]
    public void CopilotLogin_RemovesInheritedProxySecrets()
    {
        var accessKey = Environment.GetEnvironmentVariable("COPILOT_PROXY_ACCESS_KEY");
        var certificatePassword = Environment.GetEnvironmentVariable("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD");
        var mixedAccessKey = Environment.GetEnvironmentVariable("Copilot_Proxy_Access_Key");
        var mixedCertificatePassword = Environment.GetEnvironmentVariable("Copilot_Proxy_Tls_Certificate_Password");
        try
        {
            Environment.SetEnvironmentVariable("COPILOT_PROXY_ACCESS_KEY", "access-secret");
            Environment.SetEnvironmentVariable("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD", "certificate-secret");
            if (!OperatingSystem.IsWindows())
            {
                Environment.SetEnvironmentVariable("Copilot_Proxy_Access_Key", "mixed-access-secret");
                Environment.SetEnvironmentVariable("Copilot_Proxy_Tls_Certificate_Password", "mixed-certificate-secret");
            }

            var startInfo = CopilotLogin.CreateStartInfo(new ProxyOptions());

            Assert.DoesNotContain(startInfo.Environment.Keys, key =>
                key.Equals("COPILOT_PROXY_ACCESS_KEY", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(startInfo.Environment.Keys, key =>
                key.Equals("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable("COPILOT_PROXY_ACCESS_KEY", accessKey);
            Environment.SetEnvironmentVariable("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD", certificatePassword);
            if (!OperatingSystem.IsWindows())
            {
                Environment.SetEnvironmentVariable("Copilot_Proxy_Access_Key", mixedAccessKey);
                Environment.SetEnvironmentVariable("Copilot_Proxy_Tls_Certificate_Password", mixedCertificatePassword);
            }
        }
    }

    [Fact]
    public void CopilotAutoStart_DisallowsSessionRestartWhenDisabled()
    {
        using var client = new CopilotClient(new CopilotClientOptions
        {
            Mode = CopilotClientMode.CodingAgent,
            Runtime = RuntimeConnection.ForTcp("localhost", 41000)
        });

        CopilotRuntimeConfiguration.EnforceAutoStartPolicy(client, autoStart: true);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            CopilotRuntimeConfiguration.EnforceAutoStartPolicy(client, autoStart: false));
        Assert.Contains("StartAsync", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AccessKey_CommandLineOptionBindsFromCliAndEnvironment()
    {
        var previous = Environment.GetEnvironmentVariable("COPILOT_PROXY_ACCESS_KEY");
        try
        {
            Environment.SetEnvironmentVariable("COPILOT_PROXY_ACCESS_KEY", "environment-secret");
            var options = new ProxyCommandLineOptions();
            var root = new RootCommand();
            foreach (var option in options.All)
            {
                root.Options.Add(option);
            }

            Assert.Equal("environment-secret", options.Bind(root.Parse([])).AccessKey);
            Assert.Equal("cli-secret", options.Bind(root.Parse(["--access-key", "cli-secret"])).AccessKey);
        }
        finally
        {
            Environment.SetEnvironmentVariable("COPILOT_PROXY_ACCESS_KEY", previous);
        }
    }

    [Fact]
    public void ServiceCommand_ExposesAllManagementVerbs()
    {
        var root = ProxyCommandLine.CreateRootCommand();

        foreach (var verb in new[] { "install", "uninstall", "start", "stop", "restart", "status", "run", "reauth" })
        {
            var result = root.Parse(["service", verb]);
            Assert.Empty(result.Errors);
        }
    }

    [Fact]
    public void LinuxServiceDefinition_RestartsAndKeepsSecretsInConfigPath()
    {
        var launch = new ServiceLaunchCommand("/opt/copilot-proxy/CopilotProxy", [
            "service", "run", "--config", "/home/user/.copilot-proxy/service/service-options.json"
        ]);

        var unit = LinuxUserServicePlatform.CreateUnitFile(launch);

        Assert.Contains("Restart=always", unit, StringComparison.Ordinal);
        Assert.Contains("WantedBy=default.target", unit, StringComparison.Ordinal);
        Assert.Contains("/opt/copilot-proxy", unit, StringComparison.Ordinal);
        Assert.Contains("service-options.json", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("COPILOT_PROXY_ACCESS_KEY", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD", unit, StringComparison.Ordinal);
    }

    [Fact]
    public void MacServiceDefinition_UsesKeepAliveAndProtectedConfigPath()
    {
        var launch = new ServiceLaunchCommand("/Applications/CopilotProxy", [
            "service", "run", "--config", "/Users/test/.copilot-proxy/service/service-options.json"
        ]);

        var plist = MacUserServicePlatform.CreatePlist(launch);
        var document = XDocument.Parse(plist);
        var content = document.ToString(SaveOptions.DisableFormatting);

        Assert.Contains("KeepAlive", content, StringComparison.Ordinal);
        Assert.Contains("RunAtLoad", content, StringComparison.Ordinal);
        Assert.Contains("/Applications", content, StringComparison.Ordinal);
        Assert.Contains("service-options.json", content, StringComparison.Ordinal);
        Assert.DoesNotContain("access-key", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WindowsServiceDefinition_RestartsTaskOnFailure()
    {
        var launch = new ServiceLaunchCommand("C:\\Tools\\CopilotProxy.exe", [
            "service", "run", "--config", "C:\\Users\\test\\.copilot-proxy\\service\\service-options.json"
        ], "C:\\Tools");

        var taskXml = WindowsUserServicePlatform.CreateTaskXml(launch);
        var document = XDocument.Parse(taskXml);
        var names = document.Descendants().Select(element => element.Name.LocalName).ToArray();

        Assert.Contains("LogonTrigger", names);
        Assert.Contains("RestartOnFailure", names);
        Assert.Contains("wscript.exe", taskXml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("launch-hidden.vbs", taskXml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("C:\\Tools", taskXml, StringComparison.Ordinal);
        Assert.Contains("PT1M", taskXml, StringComparison.Ordinal);
        Assert.Contains("999", taskXml, StringComparison.Ordinal);

        var launcher = WindowsUserServicePlatform.CreateHiddenLauncherScript(launch);
        Assert.Contains("CopilotProxy.exe", launcher, StringComparison.Ordinal);
        Assert.Contains("service", launcher, StringComparison.Ordinal);
        Assert.Contains(", 0, True", launcher, StringComparison.Ordinal);
        Assert.DoesNotContain("copilot-proxy login", launcher, StringComparison.Ordinal);
    }

    [Fact]
    public void ManagedGitHubComService_KeepsRunningAfterBackendStartupFailure()
    {
        var options = new ProxyOptions
        {
            Service = new ProxyServiceOptions { Managed = true }
        };

        Assert.True(ProxyHost.ShouldKeepManagedServiceAlive(options));

        options.Service.Managed = false;
        Assert.False(ProxyHost.ShouldKeepManagedServiceAlive(options));

        options.Service.Managed = true;
        options.Custom.Type = "openai";
        Assert.False(ProxyHost.ShouldKeepManagedServiceAlive(options));

        options.Custom.Type = null;
        options.GitHubEnterpriseServer.Host = "tenant.ghe.com";
        options.GitHubEnterpriseServer.Token = "token";
        Assert.False(ProxyHost.ShouldKeepManagedServiceAlive(options));
    }

    [Fact]
    public void OwnedRuntimeCleanup_ExcludesProcessesThatPredatedTheProxy()
    {
        var runtimeDirectory = Path.Combine(Path.GetTempPath(), "copilot-proxy-runtime");
        var executablePath = Path.Combine(runtimeDirectory, "copilot-runtime");
        var preexisting = new OwnedCopilotRuntimeProcesses.ProcessIdentity(42, 100);
        var newlyStarted = new OwnedCopilotRuntimeProcesses.ProcessIdentity(43, 101);
        var baseline = new HashSet<OwnedCopilotRuntimeProcesses.ProcessIdentity> { preexisting };

        Assert.False(OwnedCopilotRuntimeProcesses.IsOwnedRuntime(
            executablePath,
            preexisting,
            runtimeDirectory,
            baseline));
        Assert.True(OwnedCopilotRuntimeProcesses.IsOwnedRuntime(
            executablePath,
            newlyStarted,
            runtimeDirectory,
            baseline));
        Assert.False(OwnedCopilotRuntimeProcesses.IsOwnedRuntime(
            Path.Combine(runtimeDirectory, "unrelated.exe"),
            newlyStarted,
            runtimeDirectory,
            baseline));
        Assert.False(OwnedCopilotRuntimeProcesses.IsOwnedRuntime(
            Path.Combine(Path.GetTempPath(), "elsewhere", "copilot-runtime"),
            newlyStarted,
            runtimeDirectory,
            baseline));
    }

    [Fact]
    public void ReauthenticationPromptCooldown_IsSharedAcrossProcesses()
    {
        var directory = Directory.CreateTempSubdirectory("copilot-proxy-reauth-");
        try
        {
            var path = Path.Combine(directory.FullName, "reauth-prompt.txt");
            var firstAttempt = DateTimeOffset.UtcNow;

            Assert.True(InteractiveReauthenticationPrompt.TryReservePrompt(path, firstAttempt));
            Assert.False(InteractiveReauthenticationPrompt.TryReservePrompt(path, firstAttempt.AddSeconds(1)));
            Assert.False(InteractiveReauthenticationPrompt.TryReservePrompt(path, firstAttempt.AddMinutes(9)));
            Assert.True(InteractiveReauthenticationPrompt.TryReservePrompt(path, firstAttempt.AddMinutes(10)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ServiceConfigurationStore_RoundTripsAndProtectsFile()
    {
        var directory = Directory.CreateTempSubdirectory("copilot-proxy-service-");
        try
        {
            var path = Path.Combine(directory.FullName, "service-options.json");
            var expected = new ProxyOptions
            {
                Host = "127.0.0.1",
                Port = 31415,
                AccessKey = "test-access-key",
                Service = new ProxyServiceOptions { Managed = true },
                Custom = new CustomProviderOptions
                {
                    Type = "openai",
                    BaseUrl = "http://127.0.0.1:8080/v1"
                },
                Copilot = new CopilotOptions { GithubHost = "tenant.ghe.com" },
                GitHubEnterpriseServer = new GitHubEnterpriseServerOptions
                {
                    Host = "ghes.example.test",
                    Token = "ghes-token"
                }
            };


            await ServiceConfigurationStore.SaveAsync(expected, path, CancellationToken.None);
            var actual = await ServiceConfigurationStore.LoadAsync(path, CancellationToken.None);

            Assert.Equal(expected.Host, actual.Host);
            Assert.Equal(expected.AccessKey, actual.AccessKey);
            Assert.True(actual.Service.Managed);
            Assert.Equal("tenant.ghe.com", actual.Copilot.GithubHost);
            Assert.Equal("ghes.example.test", actual.GitHubEnterpriseServer.Host);
            Assert.Equal("ghes-token", actual.GitHubEnterpriseServer.Token);
            Assert.Equal("http://127.0.0.1:8080/v1", actual.Custom.BaseUrl);
            var savedJson = await File.ReadAllTextAsync(path);
            Assert.Contains("\"custom\"", savedJson, StringComparison.Ordinal);
            Assert.DoesNotContain("\"byok\"", savedJson, StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(path);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ProxyServiceManager_ReusesSavedOptionsAndCanReplaceAutoRouting()
    {
        var directory = Directory.CreateTempSubdirectory("copilot-proxy-service-reuse-");
        try
        {
            var path = Path.Combine(directory.FullName, "service-options.json");
            await ServiceConfigurationStore.SaveAsync(
                new ProxyOptions
                {
                    AccessKey = "saved-key",
                    AutoRouting = new AutoRoutingOptions
                    {
                        ConfigurationPath = "/saved/router.jsonc",
                        VirtualModel = "saved-router"
                    }
                },
                path,
                CancellationToken.None);

            var requested = new ProxyOptions
            {
                AutoRouting = new AutoRoutingOptions
                {
                    ConfigurationPath = "/new/router.jsonc",
                    VirtualModel = "new-router"
                }
            };

            var reused = await ProxyServiceManager.ResolveInstallOptionsAsync(
                requested,
                reuseServiceConfig: true,
                replaceAutoRouting: false,
                enableTls: false,
                path,
                CancellationToken.None);
            var replaced = await ProxyServiceManager.ResolveInstallOptionsAsync(
                requested,
                reuseServiceConfig: true,
                replaceAutoRouting: true,
                enableTls: false,
                path,
                CancellationToken.None);

            Assert.Equal("saved-key", reused.AccessKey);
            Assert.Equal("saved-router", reused.AutoRouting.VirtualModel);
            Assert.Equal("saved-key", replaced.AccessKey);
            Assert.Equal("new-router", replaced.AutoRouting.VirtualModel);
            Assert.Equal("/new/router.jsonc", replaced.AutoRouting.ConfigurationPath);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReauthenticationScripts_ExplainPromptAndUseProtectedConfig()
    {
        var launch = new ServiceLaunchCommand("/opt/CopilotProxy", [
            "service", "reauth", "--config", "/home/user/.copilot-proxy/service/service-options.json"
        ]);

        var unix = InteractiveReauthenticationPrompt.CreateUnixScript(launch);
        var windows = InteractiveReauthenticationPrompt.CreateWindowsScript(launch);

        Assert.Contains("sign-in refresh", unix, StringComparison.Ordinal);
        Assert.Contains("service-options.json", unix, StringComparison.Ordinal);
        Assert.DoesNotContain("COPILOT_PROXY_ACCESS_KEY", unix, StringComparison.Ordinal);
        Assert.Contains("sign-in refresh", windows, StringComparison.Ordinal);
        Assert.Contains("service-options.json", windows, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthenticationMonitor_RequestsReauthenticationWhenTokenExpires()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var backend = new FakeBackend { IsAuthenticated = false };
        var options = new ProxyOptions
        {
            Service = new ProxyServiceOptions { Managed = true, AuthenticationCheckMinutes = 1 }
        };
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var monitor = new BackgroundAuthenticationMonitor(
            backend,
            options,
            NullLogger.Instance,
            _ =>
            {
                requested.TrySetResult();
                return Task.CompletedTask;
            });

        monitor.Start(cancellation.Token);
        await requested.Task.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await monitor.DisposeAsync();

        Assert.Equal(1, backend.AuthenticationStatusChecks);
    }

    [Fact]
    public void Tls_CommandLineOptionsEnableHttpsAndBindPasswordFromEnvironment()
    {
        var previous = Environment.GetEnvironmentVariable("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD");
        try
        {
            Environment.SetEnvironmentVariable("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD", "environment-password");
            var options = new ProxyCommandLineOptions();
            var root = new RootCommand();
            foreach (var option in options.All)
            {
                root.Options.Add(option);
            }

            var https = options.Bind(root.Parse(["--https"]));
            Assert.True(https.Tls.Enabled);
            Assert.Equal("environment-password", https.Tls.CertificatePassword);

            var trust = options.Bind(root.Parse(["--tls-trust-dev-certificate"]));
            Assert.True(trust.Tls.Enabled);
            Assert.True(trust.Tls.TrustDeveloperCertificate);

            var file = options.Bind(root.Parse(["--tls-certificate-path", "server.pfx"]));
            Assert.True(file.Tls.Enabled);
            Assert.Equal("server.pfx", file.Tls.CertificatePath);

            var generated = options.Bind(root.Parse([
                "--tls-certificate-san", "proxy.example.com",
                "--tls-certificate-san", "192.168.1.20"
            ]));
            Assert.True(generated.Tls.Enabled);
            Assert.Equal(["proxy.example.com", "192.168.1.20"], generated.Tls.CertificateSubjectAlternativeNames);

            var password = options.Bind(root.Parse([
                "--tls-certificate-path", "server.pfx",
                "--tls-certificate-password", "cli-password"
            ]));
            Assert.Equal("cli-password", password.Tls.CertificatePassword);
        }
        finally
        {
            Environment.SetEnvironmentVariable("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD", previous);
        }
    }

    [Fact]
    public void TlsCertificateProvider_TrustCommandUsesDevCertsAndOmitsSecrets()
    {
        var accessKey = Environment.GetEnvironmentVariable("COPILOT_PROXY_ACCESS_KEY");
        var certificatePassword = Environment.GetEnvironmentVariable("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD");
        try
        {
            Environment.SetEnvironmentVariable("COPILOT_PROXY_ACCESS_KEY", "access-secret");
            Environment.SetEnvironmentVariable("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD", "certificate-secret");

            var startInfo = TlsCertificateProvider.CreateTrustDeveloperCertificateStartInfo();

            Assert.Equal(["dev-certs", "https", "--trust"], startInfo.ArgumentList);
            Assert.DoesNotContain(startInfo.Environment.Keys, key =>
                key.Equals("COPILOT_PROXY_ACCESS_KEY", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(startInfo.Environment.Keys, key =>
                key.Equals("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable("COPILOT_PROXY_ACCESS_KEY", accessKey);
            Environment.SetEnvironmentVariable("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD", certificatePassword);
        }
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("0.0.0.0")]
    [InlineData("192.168.1.20")]
    public void TlsCertificateProvider_TrustRejectsNonLocalhostHosts(string host)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            TlsCertificateProvider.ValidateDeveloperCertificateTrustOptions(new ProxyOptions
            {
                Host = host,
                Tls = new TlsOptions
                {
                    Enabled = true,
                    TrustDeveloperCertificate = true
                }
            }));

        Assert.Contains("localhost", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TlsCertificateProvider_TrustRejectsCustomCertificateSources()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            TlsCertificateProvider.ValidateDeveloperCertificateTrustOptions(new ProxyOptions
            {
                Host = "localhost",
                Tls = new TlsOptions
                {
                    Enabled = true,
                    TrustDeveloperCertificate = true,
                    CertificatePath = "server.pfx"
                }
            }));

        Assert.Contains("cannot be combined", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("127.0.0.1", false, "http://127.0.0.1:31415")]
    [InlineData("localhost", true, "https://localhost:31415")]
    [InlineData("::1", true, "https://[::1]:31415")]
    [InlineData("[::1]", true, "https://[::1]:31415")]
    public void ProxyHost_BuildsTlsListenerUrl(string host, bool enabled, string expected)
    {
        var url = ProxyHost.BuildListenerUrl(new ProxyOptions
        {
            Host = host,
            Port = 31415,
            Tls = new TlsOptions { Enabled = enabled }
        });

        Assert.Equal(expected, url);
    }

    [Fact]
    public async Task TlsCertificateProvider_TrustCommandPropagatesFailure()
    {
        var startInfo = CreateShellStartInfo("exit 7", "exit /b 7");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TlsCertificateProvider.RunTrustCommandAsync(startInfo, CancellationToken.None));

        Assert.Contains("exit code 7", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TlsCertificateProvider_CompletedFailureCannotBeMaskedAsCancellation()
    {
        using var process = System.Diagnostics.Process.Start(CreateShellStartInfo("exit 7", "exit /b 7"))!;
        await process.WaitForExitAsync();

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TlsCertificateProvider.WaitForTrustCommandAsync(process, cancellation.Token));

        Assert.Contains("exit code 7", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TlsCertificateProvider_TrustCommandCancelsRunningProcess()
    {
        var startInfo = CreateShellStartInfo("sleep 30", "ping -n 30 127.0.0.1 > nul");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TlsCertificateProvider.RunTrustCommandAsync(startInfo, cancellation.Token));
    }

    [Fact]
    public void TlsCertificateProvider_TrustModeRejectsPersistedProxyCertificate()
    {
        using var generated = TlsCertificateProvider.CreateSelfSignedCertificate(
            "localhost",
            DateTimeOffset.UtcNow);

        Assert.Same(generated, TlsCertificateProvider.SelectDevelopmentCertificate(
            [generated],
            "localhost",
            [],
            requireStandardDeveloperCertificate: false));
        Assert.Null(TlsCertificateProvider.SelectDevelopmentCertificate(
            [generated],
            "localhost",
            [],
            requireStandardDeveloperCertificate: true));

        var resolved = TlsCertificateProvider.DescribeDevelopmentCertificate(
            generated,
            hasCustomSubjectAlternativeNames: false);
        Assert.True(resolved.Generated);
        Assert.True(resolved.Persisted);
    }

    [Fact]
    public void TlsCertificateProvider_GeneratesUsableDevelopmentCertificate()
    {
        using var certificate = TlsCertificateProvider.CreateSelfSignedCertificate(
            "127.0.0.1",
            DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            ["proxy.example.com", "192.168.1.20"]);

        Assert.True(certificate.HasPrivateKey);
        Assert.Equal("Copilot Proxy", certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false));
        Assert.True(certificate.NotBefore < DateTime.UtcNow);
        Assert.True(certificate.NotAfter > DateTime.UtcNow);
        Assert.Contains(certificate.Extensions.Cast<X509Extension>(), extension =>
            extension.Oid?.Value == "1.3.6.1.4.1.311.84.1.1");
        var subjectAlternativeNames = Assert.IsType<X509SubjectAlternativeNameExtension>(
            certificate.Extensions["2.5.29.17"]);
        Assert.Contains("proxy.example.com", subjectAlternativeNames.EnumerateDnsNames());
        Assert.Contains("192.168.1.20", subjectAlternativeNames.EnumerateIPAddresses().Select(address => address.ToString()));
    }

    private static System.Diagnostics.ProcessStartInfo CreateShellStartInfo(
        string unixCommand,
        string windowsCommand)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(OperatingSystem.IsWindows() ? "/d" : "-c");
        if (OperatingSystem.IsWindows())
        {
            startInfo.ArgumentList.Add("/c");
        }
        startInfo.ArgumentList.Add(OperatingSystem.IsWindows() ? windowsCommand : unixCommand);
        return startInfo;
    }

    [Fact]
    public void TlsCertificateProvider_PromptsForProtectedPfxPassword()
    {
        using var source = TlsCertificateProvider.CreateSelfSignedCertificate(
            "localhost",
            DateTimeOffset.UtcNow);
        var directory = Directory.CreateTempSubdirectory("copilot-proxy-tls-");
        try
        {
            var path = Path.Combine(directory.FullName, "server.pfx");
            File.WriteAllBytes(path, source.Export(X509ContentType.Pfx, "pfx-password"));
            var promptCount = 0;

            var resolved = TlsCertificateProvider.Resolve(new ProxyOptions
            {
                Host = "localhost",
                Tls = new TlsOptions
                {
                    Enabled = true,
                    CertificatePath = path
                }
            }, _ =>
            {
                promptCount++;
                return "pfx-password";
            });

            using var certificate = resolved.Certificate;
            Assert.True(certificate.HasPrivateKey);
            Assert.Equal(1, promptCount);
            Assert.False(resolved.Generated);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void TlsCertificateProvider_LoadsEncryptedPemKeyWithPassword()
    {
        using var source = TlsCertificateProvider.CreateSelfSignedCertificate(
            "localhost",
            DateTimeOffset.UtcNow);
        using var privateKey = source.GetRSAPrivateKey();
        Assert.NotNull(privateKey);
        var directory = Directory.CreateTempSubdirectory("copilot-proxy-tls-");
        try
        {
            var certificatePath = Path.Combine(directory.FullName, "server.pem");
            var keyPath = Path.Combine(directory.FullName, "server.key");
            File.WriteAllText(certificatePath, source.ExportCertificatePem());
            File.WriteAllText(keyPath, privateKey.ExportEncryptedPkcs8PrivateKeyPem(
                "pem-password",
                new PbeParameters(
                    PbeEncryptionAlgorithm.Aes256Cbc,
                    HashAlgorithmName.SHA256,
                    100_000)));

            var resolved = TlsCertificateProvider.Resolve(new ProxyOptions
            {
                Host = "localhost",
                Tls = new TlsOptions
                {
                    Enabled = true,
                    CertificatePath = certificatePath,
                    CertificateKeyPath = keyPath,
                    CertificatePassword = "pem-password"
                }
            }, _ => throw new Xunit.Sdk.XunitException("A password prompt was not expected."));

            using var certificate = resolved.Certificate;
            Assert.True(certificate.HasPrivateKey);
            Assert.Equal(certificatePath, resolved.Source);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("localhost", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("192.168.1.20", false)]
    public void ProxyHost_DetectsLoopbackBindings(string host, bool expected)
    {
        Assert.Equal(expected, ProxyHost.IsLoopbackHost(host));
    }

    [Fact]
    public void CopilotConnection_WrapsWindowsCommandShim()
    {
        var connection = CopilotRuntimeConfiguration.BuildConnection(new CopilotOptions
        {
            CliPath = "C:\\Tools\\copilot.cmd",
            CliArgs = ["--verbose"],
            UseStdio = true
        }, isWindows: true);

        var stdioConnection = Assert.IsType<SpawnedStdioRuntimeConnection>(connection);
        Assert.Equal(Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe", stdioConnection.Path);
        Assert.Equal(["/d", "/c", "C:\\Tools\\copilot.cmd", "--verbose"], stdioConnection.Args);
    }

    [Fact]
    public void CopilotConnection_PreservesTcpPortPathAndArguments()
    {
        var connection = CopilotRuntimeConfiguration.BuildConnection(new CopilotOptions
        {
            CliPath = "/opt/copilot-runtime",
            CliArgs = ["--no-color"],
            Port = 42123,
            UseStdio = false
        });

        var tcpConnection = Assert.IsType<SpawnedTcpRuntimeConnection>(connection);
        Assert.Equal(42123, tcpConnection.Port);
        Assert.Equal("/opt/copilot-runtime", tcpConnection.Path);
        Assert.Equal(["--no-color"], tcpConnection.Args);
    }

    [Fact]
    public void CopilotClientOptions_PreserveRuntimeSettings()
    {
        var clientOptions = CopilotRuntimeConfiguration.BuildClientOptions(new ProxyOptions
        {
            Copilot = new CopilotOptions
            {
                Cwd = "/workspace/project",
                GithubToken = "token",
                UseLoggedInUser = false,
                Environment = new Dictionary<string, string>
                {
                    ["COPILOT_TEST"] = "enabled",
                    ["COPILOT_HOME"] = "/shared/copilot"
                },
                LogLevel = "debug",
                UseStdio = true
            }
        }, NullLogger.Instance);

        var runtime = Assert.IsType<SpawnedStdioRuntimeConnection>(clientOptions.Runtime);
        Assert.Equal("/workspace/project", runtime.WorkingDirectory);
        Assert.Equal("token", clientOptions.GitHub.Token);
        Assert.False(clientOptions.GitHub.UseLoggedInUser);
        Assert.NotNull(runtime.Environment);
        Assert.Equal("enabled", runtime.Environment["COPILOT_TEST"]);
        Assert.False(runtime.Environment.ContainsKey("COPILOT_HOME"));
        Assert.Equal(System.Environment.GetEnvironmentVariable("PATH"), runtime.Environment["PATH"]);
        Assert.Equal("debug", clientOptions.Observability.LogLevel?.Value);
        Assert.Same(NullLogger.Instance, clientOptions.Observability.Logger);
    }

    [Fact]
    public void CopilotEnvironment_RemovesInheritedCopilotHome()
    {
        var environment = CopilotRuntimeConfiguration.BuildEnvironment(
            new CopilotOptions { Environment = new Dictionary<string, string> { ["CUSTOM"] = "value" } },
            new Dictionary<string, string>
            {
                ["COPILOT_HOME"] = "/shared/copilot",
                ["COPILOT_PROXY_ACCESS_KEY"] = "inherited-access-secret",
                ["COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD"] = "inherited-certificate-secret",
                ["PATH"] = "/tools"
            });

        Assert.NotNull(environment);
        Assert.False(environment.ContainsKey("COPILOT_HOME"));
        Assert.False(environment.ContainsKey("COPILOT_PROXY_ACCESS_KEY"));
        Assert.False(environment.ContainsKey("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD"));
        Assert.Equal("/tools", environment["PATH"]);
        Assert.Equal("value", environment["CUSTOM"]);
    }

    [Fact]
    public void CopilotClientOptions_InheritsEnvironmentWithoutOverrides()
    {
        var clientOptions = CopilotRuntimeConfiguration.BuildClientOptions(new ProxyOptions(), NullLogger.Instance);

        var runtime = Assert.IsType<SpawnedTcpRuntimeConnection>(clientOptions.Runtime);
        Assert.NotNull(runtime.Environment);
        Assert.False(runtime.Environment.ContainsKey("COPILOT_HOME"));
        Assert.False(runtime.Environment.ContainsKey("COPILOT_PROXY_ACCESS_KEY"));
        Assert.False(runtime.Environment.ContainsKey("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD"));
        Assert.Equal(Environment.GetEnvironmentVariable("PATH"), runtime.Environment["PATH"]);
    }

    [Theory]
    [InlineData("example.ghe.com", "example.ghe.com")]
    [InlineData("https://example.ghe.com", "example.ghe.com")]
    [InlineData("https://example.ghe.com:8443", "example.ghe.com:8443")]
    public void CopilotClientOptions_SelectsEnterpriseGithubHost(string input, string expected)
    {
        var clientOptions = CopilotRuntimeConfiguration.BuildClientOptions(new ProxyOptions
        {
            Copilot = new CopilotOptions
            {
                GithubHost = input,
                Environment = new Dictionary<string, string> { ["EXISTING"] = "preserved" }
            }
        }, NullLogger.Instance);

        var runtime = Assert.IsType<SpawnedTcpRuntimeConnection>(clientOptions.Runtime);
        Assert.NotNull(runtime.Environment);
        Assert.Equal(expected, runtime.Environment["COPILOT_GH_HOST"]);
        Assert.Equal("preserved", runtime.Environment["EXISTING"]);
    }

    [Fact]
    public void CopilotClientOptions_ConfiguresGitHubEnterpriseServerProvider()
    {
        var clientOptions = CopilotRuntimeConfiguration.BuildClientOptions(new ProxyOptions
        {
            GitHubEnterpriseServer = new GitHubEnterpriseServerOptions
            {
                Host = "https://ghes.example.test/",
                Token = "ghes-token"
            }
        }, NullLogger.Instance);

        var runtime = Assert.IsType<SpawnedTcpRuntimeConnection>(clientOptions.Runtime);
        Assert.NotNull(runtime.Environment);
        Assert.Equal("https://ghes.example.test", runtime.Environment["COPILOT_PROVIDER_GHES_HOST"]);
        Assert.Equal("ghes-token", runtime.Environment["COPILOT_PROVIDER_GHES_TOKEN"]);
        Assert.Equal("true", runtime.Environment["COPILOT_OFFLINE"]);
        Assert.Null(clientOptions.GitHub.Token);
        Assert.False(clientOptions.GitHub.UseLoggedInUser);
    }

    [Fact]
    public void CopilotClientOptions_RejectsIncompleteGitHubEnterpriseServerConfiguration()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            CopilotRuntimeConfiguration.BuildClientOptions(new ProxyOptions
            {
                GitHubEnterpriseServer = new GitHubEnterpriseServerOptions
                {
                    Host = "ghes.example.test"
                }
            }, NullLogger.Instance));

        Assert.Contains("requires both", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CopilotClientOptions_RejectsGhesProviderEnvironmentOverrides()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            CopilotRuntimeConfiguration.BuildClientOptions(new ProxyOptions
            {
                Copilot = new CopilotOptions
                {
                    Environment = new Dictionary<string, string>
                    {
                        ["COPILOT_PROVIDER_GHES_HOST"] = "ghes.example.test"
                    }
                }
            }, NullLogger.Instance));

        Assert.Contains("--copilot-ghes-host", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CopilotClientOptions_RejectsMixedCloudAndGitHubEnterpriseServerAuthentication()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            CopilotRuntimeConfiguration.BuildClientOptions(new ProxyOptions
            {
                Copilot = new CopilotOptions { GithubHost = "tenant.ghe.com" },
                GitHubEnterpriseServer = new GitHubEnterpriseServerOptions
                {
                    Host = "ghes.example.test",
                    Token = "ghes-token"
                }
            }, NullLogger.Instance));

        Assert.Contains("cannot be combined", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CopilotLogin_RejectsInteractiveLoginForGitHubEnterpriseServer()
    {
        var exitCode = await CopilotLogin.RunAsync(new ProxyOptions
        {
            Copilot = new CopilotOptions { CliPath = "/definitely/not/a/copilot/executable" },
            GitHubEnterpriseServer = new GitHubEnterpriseServerOptions
            {
                Host = "ghes.example.test",
                Token = "ghes-token"
            }
        }, [], force: false, CancellationToken.None);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public void ProxyCommandLine_BindsGitHubEnterpriseServerEnvironment()
    {
        var host = Environment.GetEnvironmentVariable("COPILOT_PROVIDER_GHES_HOST");
        var token = Environment.GetEnvironmentVariable("COPILOT_PROVIDER_GHES_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("COPILOT_PROVIDER_GHES_HOST", "ghes.example.test");
            Environment.SetEnvironmentVariable("COPILOT_PROVIDER_GHES_TOKEN", "ghes-token");
            var commandLine = new ProxyCommandLineOptions();
            var root = new RootCommand();
            foreach (var option in commandLine.All)
            {
                root.Options.Add(option);
            }

            var options = commandLine.Bind(root.Parse([]));

            Assert.Equal("ghes.example.test", options.GitHubEnterpriseServer.Host);
            Assert.Equal("ghes-token", options.GitHubEnterpriseServer.Token);
        }
        finally
        {
            Environment.SetEnvironmentVariable("COPILOT_PROVIDER_GHES_HOST", host);
            Environment.SetEnvironmentVariable("COPILOT_PROVIDER_GHES_TOKEN", token);
        }
    }

    [Fact]
    public void BackgroundAuthenticationMonitor_ProbesGitHubEnterpriseServerWithoutOauthLogin()
    {
        Assert.True(BackgroundAuthenticationMonitor.ShouldMonitor(new ProxyOptions
        {
            Service = new ProxyServiceOptions { Managed = true },
            GitHubEnterpriseServer = new GitHubEnterpriseServerOptions
            {
                Host = "ghes.example.test",
                Token = "ghes-token"
            }
        }));
    }

    [Theory]
    [InlineData("gpt-5.2-codex", 2)]
    [InlineData("claude-sonnet-4.5", 2)]
    [InlineData("gpt-4-turbo", 2)]
    public void TokenCounter_PreservesKnownBoundaries(string model, int expected)
    {
        Assert.Equal(0, TokenCounter.Count(string.Empty, model));
        Assert.Equal(1, TokenCounter.Count("a", model));
        Assert.Equal(expected, TokenCounter.Count("hello world", model));
    }

    [Theory]
    [InlineData("file:///C:/Users/example/image.png", "C:\\Users\\example\\image.png")]
    [InlineData("file://localhost/C:/Users/example/image.png", "C:\\Users\\example\\image.png")]
    [InlineData("file://server/share/image.png", "\\\\server\\share\\image.png")]
    public void LocalFilePath_ConvertsWindowsFileUris(string uri, string expected)
    {
        Assert.Equal(expected, LocalFilePath.FromUri(uri, isWindows: true));
    }

    [Fact]
    public void LocalFilePath_PreservesUnixFileUris()
    {
        Assert.Equal("/home/example/image.png", LocalFilePath.FromUri("file:///home/example/image.png", isWindows: false));
    }

    [Fact]
    public void OpenAiContent_RejectsMalformedFileUri()
    {
        var ex = Assert.Throws<ApiException>(() => OpenAiContentMapper.ConvertImageUrl("file://[invalid"));
        Assert.Equal(400, ex.StatusCode);
        Assert.Equal("invalid_request_error", ex.Code);
    }

    [Fact]
    public void AnthropicMapper_RejectsMalformedFileUri()
    {
        var json = """
        {"model":"claude","messages":[{"role":"user","content":[{"type":"image","source":{"type":"url","url":"file://[invalid"}}]}]}
        """;
        var req = JsonSerializer.Deserialize<AnthropicMessagesRequest>(json)!;

        var ex = Assert.Throws<ApiException>(() => AnthropicMapper.BuildChatRequest(req, "claude"));
        Assert.Equal(400, ex.StatusCode);
        Assert.Equal("invalid_request_error", ex.Code);
    }

    [Fact]
    public void StreamingTextGuard_ReleasesTextAndHoldsPossibleToolMarkup()
    {
        var guard = new StreamingTextGuard(detectToolMarkup: true, stopSequences: null);

        Assert.Equal("I will check", guard.Append("I will check"));
        Assert.Equal(".\n", guard.Append(".\n<tool"));
        Assert.Equal(string.Empty, guard.Append("_call id=\"c1\" name=\"x\">{}</tool_call>"));
        Assert.Equal(string.Empty, guard.Append(" trailing"));
        Assert.Equal(string.Empty, guard.Complete("I will check."));
    }

    [Fact]
    public void StreamingTextGuard_ReleasesHeldPrefixWhenItIsNotMarkup()
    {
        var guard = new StreamingTextGuard(detectToolMarkup: true, stopSequences: null);

        Assert.Equal("a ", guard.Append("a <to"));
        Assert.Equal("<totally fine", guard.Append("tally fine"));
        Assert.Equal(" end", guard.Complete("a <totally fine end"));
    }

    [Fact]
    public void StreamingTextGuard_HoldsWholeResponseJsonUntilCompletion()
    {
        var guard = new StreamingTextGuard(detectToolMarkup: true, stopSequences: null);

        Assert.Equal(string.Empty, guard.Append("  "));
        Assert.Equal(string.Empty, guard.Append("{\"answer\":"));
        Assert.Equal(string.Empty, guard.Append("42}"));
        Assert.Equal("{\"answer\":42}", guard.Complete("{\"answer\":42}"));
    }

    [Fact]
    public void StreamingTextGuard_HaltsAtStopSequence()
    {
        var guard = new StreamingTextGuard(detectToolMarkup: false, stopSequences: ["END"]);

        Assert.Equal("one two ", guard.Append("one two E"));
        Assert.Equal(string.Empty, guard.Append("ND three"));
        var truncated = StreamingTextGuard.TruncateAtStopSequence("one two END three", ["END"], out var matched);
        Assert.Equal("one two ", truncated);
        Assert.Equal("END", matched);
        Assert.Equal(string.Empty, guard.Complete(truncated));
    }

#pragma warning disable MCPSDK001 // History import types are evaluation APIs.
    [Fact]
    public void ConversationHistoryBuilder_ImportsPriorTurnsAndSendsFinalUserMessage()
    {
        var plan = ConversationHistoryBuilder.TryBuild(
        [
            new ChatMessage { Role = "system", Content = "ignored" },
            new ChatMessage { Role = "user", Content = "weather?" },
            new ChatMessage
            {
                Role = "assistant",
                Content = "Checking.",
                ToolCalls = [new CopilotToolCall { ToolCallId = "c1", Name = "get_weather", ArgumentsJson = "{\"city\":\"Berlin\"}" }]
            },
            new ChatMessage { Role = "tool", ToolCallId = "c1", Content = "boom", IsError = true },
            new ChatMessage { Role = "user", Content = "try again" }
        ]);

        Assert.NotNull(plan);
        Assert.Equal("try again", plan.FinalUserMessage?.Content);
        Assert.Collection(
            plan.History,
            e => Assert.IsType<HistoryImportConversationEventUserMessage>(e),
            e =>
            {
                var assistant = Assert.IsType<HistoryImportConversationEventAssistantMessage>(e);
                Assert.Contains(assistant.Data.MessageId, plan.ImportedMessageIds);
                Assert.Equal("get_weather", Assert.Single(assistant.Data.ToolRequests!).Name);
            },
            e => Assert.IsType<HistoryImportConversationEventToolExecutionStart>(e),
            e =>
            {
                var completion = Assert.IsType<HistoryImportConversationEventToolExecutionComplete>(e);
                Assert.False(completion.Data.Success);
                Assert.Equal("boom", completion.Data.Error?.Message);
            });
    }

    [Fact]
    public void ConversationHistoryBuilder_ContinuesAfterToolResultsAndMergesAssistantItems()
    {
        var plan = ConversationHistoryBuilder.TryBuild(
        [
            new ChatMessage { Role = "user", Content = "read both" },
            new ChatMessage { Role = "assistant", Content = "Reading." },
            new ChatMessage { Role = "assistant", ToolCalls = [new CopilotToolCall { ToolCallId = "a", Name = "read" }] },
            new ChatMessage { Role = "assistant", ToolCalls = [new CopilotToolCall { ToolCallId = "b", Name = "read" }] },
            new ChatMessage { Role = "tool", ToolCallId = "a", Content = "A" },
            new ChatMessage
            {
                Role = "tool",
                ToolCallId = "b",
                Content = "B",
                Attachments = [new AttachmentBlob { Data = "AAAA", MimeType = "image/png", DisplayName = "b.png" }]
            }
        ]);

        Assert.NotNull(plan);
        Assert.Null(plan.FinalUserMessage);
        var assistant = Assert.Single(plan.History.OfType<HistoryImportConversationEventAssistantMessage>());
        Assert.Equal("Reading.", assistant.Data.Content);
        Assert.Equal(2, assistant.Data.ToolRequests!.Count);
        var imageMessage = Assert.IsType<HistoryImportConversationEventUserMessage>(plan.History[^1]);
        Assert.Equal("image/png", Assert.Single(imageMessage.Data.Attachments!).MimeType);
    }

    [Fact]
    public void ConversationHistoryBuilder_FallsBackForPrefillAndOrphanResults()
    {
        Assert.Null(ConversationHistoryBuilder.TryBuild(
        [
            new ChatMessage { Role = "user", Content = "hi" },
            new ChatMessage { Role = "assistant", Content = "Prefill" }
        ]));
        Assert.Null(ConversationHistoryBuilder.TryBuild(
        [
            new ChatMessage { Role = "user", Content = "hi" },
            new ChatMessage { Role = "tool", ToolCallId = "missing", Content = "x" }
        ]));
    }
#pragma warning restore MCPSDK001

    [Fact]
    public void AnthropicMapper_MapsToolResultImagesErrorsDocumentsAndServerTools()
    {
        var json = """
        {"model":"claude","tools":[
            {"name":"read","input_schema":{"type":"object"}},
            {"type":"web_search_20250305","name":"web_search","max_uses":3}],
         "messages":[
          {"role":"user","content":[{"type":"document","title":"Spec","source":{"type":"text","media_type":"text/plain","data":"Rule 1"}},{"type":"text","text":"Summarize"}]},
          {"role":"assistant","content":[{"type":"tool_use","id":"t1","name":"read","input":{}}]},
          {"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","is_error":true,"content":[
              {"type":"text","text":"failed"},
              {"type":"image","source":{"type":"base64","media_type":"image/png","data":"AAAA"}}]}]}
         ]}
        """;
        var req = JsonSerializer.Deserialize<AnthropicMessagesRequest>(json)!;
        var (chat, _) = AnthropicMapper.BuildChatRequest(req, "claude");

        Assert.Equal("read", Assert.Single(chat.Tools).Name);
        Assert.Contains("<document title=\"Spec\">\nRule 1\n</document>", chat.Messages[0].Content, StringComparison.Ordinal);
        var toolResult = chat.Messages[2];
        Assert.Equal("tool", toolResult.Role);
        Assert.True(toolResult.IsError);
        Assert.Equal("failed\n[attachment #1: attachment-1.png]", toolResult.Content);
        Assert.Same(Assert.Single(chat.Attachments), Assert.Single(toolResult.Attachments));
    }

    [Theory]
    [InlineData("enabled", 1024, null, "low")]
    [InlineData("enabled", 10000, null, "medium")]
    [InlineData("enabled", 31999, null, "high")]
    [InlineData("enabled", 64000, null, "xhigh")]
    [InlineData("adaptive", null, null, null)]
    [InlineData("adaptive", null, "max", "max")]
    [InlineData("disabled", null, null, null)]
    public void AnthropicMapper_MapsThinkingToReasoningEffort(string type, int? budget, string? effort, string? expected)
    {
        var outputConfig = effort == null ? (JsonElement?)null : JsonSerializer.SerializeToElement(new { effort });
        var thinking = new AnthropicThinkingConfig { Type = type, BudgetTokens = budget };
        Assert.Equal(expected, AnthropicMapper.MapReasoningEffort(thinking, outputConfig));
    }

    [Fact]
    public void AnthropicMapper_ReportsUsageExclusiveOfCacheAndMapsStopReasons()
    {
        var usage = AnthropicMapper.MapUsage(new CopilotUsageInfo { InputTokens = 1000, CacheReadTokens = 700, CacheWriteTokens = 200, OutputTokens = 5 });
        Assert.Equal(100, usage.InputTokens);
        Assert.Equal(700, usage.CacheReadInputTokens);
        Assert.Equal(200, usage.CacheCreationInputTokens);

        Assert.Equal("max_tokens", AnthropicMapper.MapStopReason("length", null, hasToolCalls: true));
        Assert.Equal("tool_use", AnthropicMapper.MapStopReason("tool_calls", null, hasToolCalls: true));
        Assert.Equal("refusal", AnthropicMapper.MapStopReason("content_filter", null, hasToolCalls: false));
        Assert.Equal("stop_sequence", AnthropicMapper.MapStopReason("stop", "END", hasToolCalls: false));
        Assert.Equal("end_turn", AnthropicMapper.MapStopReason("stop", null, hasToolCalls: false));
    }

    [Fact]
    public void CopilotBackend_MapsFinishReasons()
    {
        Assert.Equal("length", CopilotSdkBackend.MapStopReason("length", hasToolCalls: true));
        Assert.Equal("tool_calls", CopilotSdkBackend.MapStopReason("tool_calls", hasToolCalls: true));
        Assert.Equal("content_filter", CopilotSdkBackend.MapStopReason("content_filter", hasToolCalls: false));
        Assert.Equal("stop", CopilotSdkBackend.MapStopReason(null, hasToolCalls: false));
    }

    [Fact]
    public void ModelRequestNormalizer_ClampsReasoningEffortAndOutputLimit()
    {
        var model = new Model
        {
            Id = "m",
            SupportedReasoningEfforts = ["low", "medium", "high"],
            Capabilities = new ModelCapabilities
            {
                Supports = new ModelCapabilitiesSupports { ReasoningEffort = true },
                Limits = new ModelCapabilitiesLimits { MaxOutputTokens = 8192 }
            }
        };
        var request = new CopilotChatRequest
        {
            ReasoningEffort = "xhigh",
            SamplingHints = new SamplingHints { MaxTokens = 32000 }
        };

        ModelRequestNormalizer.Apply(request, model);

        Assert.Equal("high", request.ReasoningEffort);
        Assert.Equal(8192, request.SamplingHints.MaxTokens);
        Assert.Null(ModelRequestNormalizer.NormalizeReasoningEffort("high", new Model { Id = "plain" }));
    }

    private static async Task<string> RenderHelpAsync(bool showAdvanced)
    {
        var output = new StringWriter();
        var command = ProxyCommandLine.CreateRootCommand(showAdvanced);
        var result = command.Parse(["--help"]);
        var invocation = new InvocationConfiguration
        {
            Output = output,
            Error = output
        };
        await result.InvokeAsync(invocation);
        return output.ToString();
    }

    private static void WriteTestContentRouterBundle(string directory)
    {
        var files = new Dictionary<string, string>
        {
            ["model_quantized.onnx"] = "onnx-test-data",
            ["vocab.txt"] = "vocab-test-data",
            ["content-router-metadata.json"] = """
            {"sourceModel":"sentence-transformers/all-MiniLM-L6-v2","sourceRevision":"test","embeddingDimension":384,"poolingMode":"mean_tokens"}
            """,
            ["config.json"] = "{}"
        };
        foreach (var (name, content) in files)
        {
            File.WriteAllText(Path.Combine(directory, name), content);
        }
        File.WriteAllText(
            Path.Combine(directory, "SHA256SUMS"),
            string.Join(Environment.NewLine, files.Select(pair =>
                $"{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, pair.Key)))).ToLowerInvariant()}  {pair.Key}")) +
            Environment.NewLine);
    }

    private static void WriteTestComplexityRouterBundle(string directory)
    {
        var files = new Dictionary<string, string>
        {
            ["model_quantized.onnx"] = "onnx-test-data",
            ["tokenizer.json"] = "tokenizer-test-data",
            ["complexity-router-metadata.json"] = """
            {"sourceModel":"routellm/bert_gpt4_augmented","sourceRevision":"test","strongLabelIndex":0,"logitCount":3}
            """,
            ["config.json"] = "{}"
        };
        foreach (var (name, content) in files)
        {
            File.WriteAllText(Path.Combine(directory, name), content);
        }
        File.WriteAllText(
            Path.Combine(directory, "SHA256SUMS"),
            string.Join(Environment.NewLine, files.Select(pair =>
                $"{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, pair.Key)))).ToLowerInvariant()}  {pair.Key}")) +
            Environment.NewLine);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _response;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
        {
            _response = response;
        }

        public HttpRequestMessage Request { get; private set; } = null!;
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Request = request;
            RequestBody = request.Content == null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return _response(request);
        }
    }

    private static AutoRoutingContentOptions CreateContentOptions(
        params AutoRoutingContentRouteOptions[] routes)
    {
        return new AutoRoutingContentOptions
        {
            MinMatchMargin = 0.03,
            Routes = routes.ToList()
        };
    }

    private static AutoModelResolver CreateAutoResolver(
        FakeComplexityRouter router,
        FakeContentVectorRouter? contentRouter = null,
        Action<ProxyOptions>? configure = null)
    {
        var options = new ProxyOptions
        {
            AutoRouting = new AutoRoutingOptions
            {
                Complexity = new AutoRoutingComplexityOptions { Enabled = true },
                ComplexityTargets = new AutoRoutingComplexityTargetsOptions
                {
                    Low = new AutoRoutingTarget { Provider = "custom", Model = "small" },
                    Middle = new AutoRoutingTarget { Provider = "copilot", Model = "middle" },
                    High = new AutoRoutingTarget { Provider = "copilot", Model = "large" }
                },
                Providers = new AutoRoutingProviderOptions
                {
                    Custom = new AutoRoutingCustomProviderOptions { BaseUrl = "http://127.0.0.1:8080/v1" }
                },
                ComplexityThresholds = new AutoRoutingComplexityThresholdOptions
                {
                    LowToMiddle = 0.4,
                    MiddleToHigh = 0.65
                },
                ComplexityEscalation = new AutoRoutingComplexityEscalationOptions
                {
                    MaxLowTurns = 3,
                    MaxMiddleTurns = 10
                },
                Stickiness = new AutoRoutingStickinessOptions
                {
                    Enabled = true
                },
                Content = new AutoRoutingContentOptions
                {
                    Enabled = contentRouter != null
                }
            }
        };
        configure?.Invoke(options);
        return new AutoModelResolver(
            options,
            router,
            NullLogger<AutoModelResolver>.Instance,
            contentRouter);
    }

    private sealed class FakeContentVectorRouter : IContentVectorRouter
    {
        private readonly Exception? _exception;

        public FakeContentVectorRouter(ContentRouteMatch? match = null, Exception? exception = null)
        {
            Match = match;
            _exception = exception;
        }

        public bool IsAvailable => _exception == null;
        public ContentRouteMatch? Match { get; set; }
        public string? LastInput { get; private set; }
        public List<string> Inputs { get; } = [];

        public Task<ContentRouteMatch?> MatchAsync(string text, CancellationToken cancellationToken)
        {
            LastInput = text;
            Inputs.Add(text);
            if (_exception != null)
            {
                throw _exception;
            }
            return Task.FromResult(Match);
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeComplexityRouter : IComplexityRouter
    {
        private readonly double _score;
        private readonly Exception? _exception;

        public FakeComplexityRouter(double score = 0, Exception? exception = null)
        {
            _score = score;
            _exception = exception;
        }

        public bool IsAvailable => _exception == null;
        public int PredictionCount { get; private set; }

        public Task<ComplexityPrediction> PredictComplexityAsync(string prompt, CancellationToken cancellationToken)
        {
            PredictionCount++;
            if (_exception != null)
            {
                throw _exception;
            }
            return Task.FromResult(new ComplexityPrediction(_score, TimeSpan.FromMilliseconds(1)));
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeBackend : ICopilotBackend
    {
        public string? DefaultModel { get; set; }
        public List<Model> Models { get; } = new();
        public bool IsAuthenticated { get; set; } = true;
        public int AuthenticationStatusChecks { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task<CopilotAuthenticationStatus> GetAuthenticationStatusAsync(CancellationToken cancellationToken)
        {
            AuthenticationStatusChecks++;
            return Task.FromResult(new CopilotAuthenticationStatus(
                IsAuthenticated,
                "github.com",
                IsAuthenticated ? "test" : null,
                IsAuthenticated ? "authenticated" : "token expired"));
        }
        public Task<IReadOnlyList<Model>> ListModelsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Model>>(Models);

        public Task<CopilotChatResult> ChatAsync(
            CopilotChatRequest request,
            IProgress<string>? textStream,
            IProgress<CopilotToolCallDelta>? toolDeltaStream,
            IProgress<string>? reasoningStream,
            CancellationToken cancellationToken)
            => Task.FromResult(new CopilotChatResult { Model = request.Model ?? "fake", Content = string.Empty });
    }

    private static DefaultHttpContext CreateHttpContext()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .Configure<JsonOptions>(_ => { })
            .BuildServiceProvider();
        return new DefaultHttpContext
        {
            RequestServices = services
        };
    }
}
