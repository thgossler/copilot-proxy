using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using CopilotProxy.Services;
using Microsoft.Extensions.Logging.Abstractions;

var arguments = BenchmarkArguments.Parse(args);
var repositoryRoot = FindRepositoryRoot(arguments.RepositoryRoot);
ValidateModelFiles(repositoryRoot);

var defaultPath = Path.Combine(repositoryRoot, "benchmarks", "auto-routing-performance-report.md");
var reportPath = Path.GetFullPath(arguments.OutputPath ?? defaultPath);
Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);

var workload = new[]
{
    new WorkloadRequest(
        "content-hit",
        "Look up the company policy about vacations in the internal documentation."),
    new WorkloadRequest(
        "complex-request",
        "Design a lock-free multi-producer ring buffer in C# and analyze memory barrier edge cases."),
    new WorkloadRequest(
        "simple-request",
        "Write a C# regex to validate an email address.")
};

var results = new List<ModeResult>();
results.Add(await RunModeAsync(
    "No auto-routing",
    repositoryRoot,
    complexityEnabled: false,
    contentEnabled: false,
    arguments,
    workload[2],
    workload));
results.Add(await RunModeAsync(
    "Complexity only",
    repositoryRoot,
    complexityEnabled: true,
    contentEnabled: false,
    arguments,
    workload[1],
    workload));
results.Add(await RunModeAsync(
    "Content only",
    repositoryRoot,
    complexityEnabled: false,
    contentEnabled: true,
    arguments,
    workload[0],
    workload));
results.Add(await RunModeAsync(
    "Both",
    repositoryRoot,
    complexityEnabled: true,
    contentEnabled: true,
    arguments,
    workload[1],
    workload));

var report = BuildReport(repositoryRoot, results, arguments, workload);
await File.WriteAllTextAsync(reportPath, report, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
Console.WriteLine(report);
Console.WriteLine($"Report written to {reportPath}");

static async Task<ModeResult> RunModeAsync(
    string name,
    string repositoryRoot,
    bool complexityEnabled,
    bool contentEnabled,
    BenchmarkArguments arguments,
    WorkloadRequest coldRequest,
    IReadOnlyList<WorkloadRequest> workload)
{
    var options = BuildOptions(repositoryRoot, complexityEnabled, contentEnabled);
    if (options.AutoRouting.RoutingEnabled)
    {
        AutoRoutingConfiguration.Validate(options.AutoRouting);
    }

    var coldSamples = new List<Measurement>(arguments.ColdRuns);
    for (var index = 0; index < arguments.ColdRuns; index++)
    {
        using var coldRuntime = CreateRuntime(options, complexityEnabled, contentEnabled);
        coldSamples.Add(await MeasureAsync(() => RouteAsync(coldRuntime.Resolver, coldRequest)));
    }
    var cold = coldSamples.OrderBy(sample => sample.ElapsedMilliseconds)
        .ElementAt(coldSamples.Count / 2);

    using var warmRuntime = CreateRuntime(options, complexityEnabled, contentEnabled);
    await RouteAsync(warmRuntime.Resolver, coldRequest);
    for (var index = 0; index < arguments.WarmupIterations; index++)
    {
        await RouteAsync(warmRuntime.Resolver, workload[index % workload.Count]);
    }

    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();

    var warm = new List<Measurement>(arguments.Iterations * workload.Count);
    for (var index = 0; index < arguments.Iterations; index++)
    {
        foreach (var request in workload)
        {
            warm.Add(await MeasureAsync(() => RouteAsync(warmRuntime.Resolver, request)));
        }
    }

    var pathResults = new List<PathResult>();
    foreach (var request in workload)
    {
        var samples = new List<Measurement>(Math.Max(3, arguments.Iterations));
        for (var index = 0; index < Math.Max(3, arguments.Iterations); index++)
        {
            samples.Add(await MeasureAsync(() => RouteAsync(warmRuntime.Resolver, request)));
        }
        pathResults.Add(new PathResult(request.Name, Statistics.From(samples)));
    }

    return new ModeResult(
        name,
        complexityEnabled,
        contentEnabled,
        cold,
        Statistics.From(warm),
        pathResults);
}

static RoutingRuntime CreateRuntime(
    ProxyOptions options,
    bool complexityEnabled,
    bool contentEnabled)
{
    IComplexityRouter complexityRouter = complexityEnabled
        ? new ComplexityRouter(
            options.AutoRouting.ComplexityRouterModel,
            NullLogger<ComplexityRouter>.Instance)
        : new NoOpComplexityRouter();
    var contentRouter = contentEnabled
        ? new ContentVectorRouter(options.AutoRouting.Content, NullLogger<ContentVectorRouter>.Instance)
        : null;
    IAutoModelResolver resolver = options.AutoRouting.RoutingEnabled
        ? new AutoModelResolver(
            options,
            complexityRouter,
            NullLogger<AutoModelResolver>.Instance,
            contentRouter)
        : new DisabledAutoModelResolver();
    return new RoutingRuntime(resolver, complexityRouter, contentRouter);
}

static ProxyOptions BuildOptions(
    string repositoryRoot,
    bool complexityEnabled,
    bool contentEnabled)
{
    var complexityDirectory = Path.Combine(repositoryRoot, "Models", "ComplexityRouter");
    var contentDirectory = Path.Combine(repositoryRoot, "Models", "ContentRouter");
    return new ProxyOptions
    {
        AutoRouting = new AutoRoutingOptions
        {
            Complexity = new AutoRoutingComplexityOptions { Enabled = complexityEnabled },
            Content = new AutoRoutingContentOptions
            {
                Enabled = contentEnabled,
                Input = new AutoRoutingContentInputOptions
                {
                    RecentUserMessages = 2,
                    MaxCharacters = 8000
                },
                EmbeddingModel = new AutoRoutingContentEmbeddingModelOptions
                {
                    ModelPath = Path.Combine(contentDirectory, "model_quantized.onnx"),
                    TokenizerPath = Path.Combine(contentDirectory, "vocab.txt"),
                    MetadataPath = Path.Combine(contentDirectory, "content-router-metadata.json"),
                    MaxSequenceLength = 256,
                    IntraOpThreads = 1
                },
                MinMatchMargin = 0.03,
                Routes =
                [
                    new AutoRoutingContentRouteOptions
                    {
                        Name = "knowledge-base",
                        Target = "custom:knowledge-model",
                        Threshold = 0.45,
                        Sticky = false,
                        ContextWindowTokens = 131072,
                        Examples =
                        [
                            "Search internal company documentation",
                            "What does our knowledge base say about annual leave?",
                            "Find the architecture documentation for this product"
                        ]
                    }
                ]
            },
            ComplexityRouterModel = new AutoRoutingComplexityRouterModelOptions
            {
                ModelPath = Path.Combine(complexityDirectory, "model_quantized.onnx"),
                VocabPath = Path.Combine(complexityDirectory, "tokenizer.json"),
                MetadataPath = Path.Combine(complexityDirectory, "complexity-router-metadata.json"),
                MaxSequenceLength = 512,
                IntraOpThreads = 1
            },
            ComplexityTargets = new AutoRoutingComplexityTargetsOptions
            {
                Low = new AutoRoutingTarget
                {
                    Provider = "custom",
                    Model = "local-small",
                    ContextWindowTokens = 262144
                },
                Middle = new AutoRoutingTarget
                {
                    Provider = "custom",
                    Model = "local-medium",
                    ContextWindowTokens = 819200
                },
                High = new AutoRoutingTarget
                {
                    Provider = "custom",
                    Model = "local-large",
                    ContextWindowTokens = 1048576
                }
            },
            Providers = new AutoRoutingProviderOptions
            {
                Custom = new AutoRoutingCustomProviderOptions
                {
                    BaseUrl = "http://127.0.0.1:8080/v1"
                }
            },
            ComplexityEscalation = new AutoRoutingComplexityEscalationOptions
            {
                Enabled = true,
                MaxLowTurns = 3,
                MaxMiddleTurns = 6
            },
            Stickiness = new AutoRoutingStickinessOptions
            {
                Enabled = false
            },
            Context = new AutoRoutingContextOptions
            {
                Enabled = true,
                OverflowBehavior = "promote",
                DefaultOutputReserveTokens = 4096,
                TokenSafetyMarginPercent = 5
            },
            FallbackTier = "middle"
        }
    };
}

static async Task<AutoRoutingDecision?> RouteAsync(
    IAutoModelResolver resolver,
    WorkloadRequest workloadRequest)
{
    const string virtualModel = "router";
    if (!resolver.IsRouterModel(virtualModel))
    {
        return null;
    }

    return await resolver.ResolveAsync(
        new AutoRoutingResolutionRequest(
            [new AutoRoutingHistoryMessage("user", workloadRequest.Prompt)],
            null,
            false,
            EstimatedPromptTokens: workloadRequest.EstimatedPromptTokens,
            RequestedOutputTokens: 512),
        CancellationToken.None);
}

static async Task<Measurement> MeasureAsync(Func<Task<AutoRoutingDecision?>> operation)
{
    var allocatedBefore = GC.GetTotalAllocatedBytes(precise: false);
    var started = Stopwatch.GetTimestamp();
    var decision = await operation();
    var elapsed = Stopwatch.GetElapsedTime(started);
    var allocatedAfter = GC.GetTotalAllocatedBytes(precise: false);
    return new Measurement(
        elapsed.TotalMilliseconds,
        Math.Max(0, allocatedAfter - allocatedBefore),
        decision?.RouterLatency.TotalMilliseconds ?? 0,
        decision?.Reason ?? "bypass");
}

static string BuildReport(
    string repositoryRoot,
    IReadOnlyList<ModeResult> results,
    BenchmarkArguments arguments,
    IReadOnlyList<WorkloadRequest> workload)
{
    var baseline = results[0].Warm.MeanMilliseconds;
    var complexityModel = FileSize(
        Path.Combine(repositoryRoot, "Models", "ComplexityRouter", "model_quantized.onnx"));
    var contentModel = FileSize(
        Path.Combine(repositoryRoot, "Models", "ContentRouter", "model_quantized.onnx"));
    var builder = new StringBuilder();
    builder.AppendLine("# Auto-Routing Performance Benchmark");
    builder.AppendLine();
    builder.AppendLine($"Generated: {DateTimeOffset.UtcNow:O}");
    builder.AppendLine($"Environment: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}), .NET {Environment.Version}, {Environment.ProcessorCount} logical processors");
    builder.AppendLine($"Configuration: median of {arguments.ColdRuns} fresh cold initializations per mode, {arguments.WarmupIterations} warm-up requests, {arguments.Iterations} measured rounds of {workload.Count} requests, one inference thread per ONNX router.");
    builder.AppendLine();
    builder.AppendLine("## Scope");
    builder.AppendLine();
    builder.AppendLine("- Measures synchronous pre-dispatch routing through the production resolver with the checked-in ONNX models.");
    builder.AppendLine("- Excludes HTTP parsing, upstream provider/network time, model generation, and client transfer time.");
    builder.AppendLine("- `No auto-routing` is the concrete-model bypass path and establishes framework-level benchmark overhead.");
    builder.AppendLine("- Cold latency is the median of fresh lazy router instances and includes ONNX session/tokenizer loading; the content cold path also embeds its route examples. It is process-local and does not force an OS page-cache flush.");
    builder.AppendLine("- Warm values exclude cold initialization. Stickiness is disabled so every measured request performs routing.");
    builder.AppendLine("- The `Both` cold request is deliberately a content miss, so it initializes and executes both routers. Its warm mixed workload contains one content hit and two misses that continue to complexity routing.");
    builder.AppendLine("- Managed allocations are process-level totals measured around sequential requests and can include runtime/GC noise; they are directional, not memory-capacity measurements.");
builder.AppendLine("- A semantic miss returns no component latency in the current routing contract, so use wall-clock path values for content-only and combined fallback requests.");
    builder.AppendLine();
    builder.AppendLine("## Representative Configuration");
    builder.AppendLine();
    builder.AppendLine($"- Complexity model: `routellm/bert_gpt4_augmented` quantized ONNX, {complexityModel / 1024 / 1024:F1} MiB, maximum 512 tokens, one intra-op thread.");
    builder.AppendLine($"- Content model: `sentence-transformers/all-MiniLM-L6-v2` quantized ONNX, {contentModel / 1024 / 1024:F1} MiB, maximum 256 tokens, one knowledge-base route with three examples, one intra-op thread.");
    builder.AppendLine("- Three complexity targets: low/medium/high, 262,144/819,200/1,048,576 total context tokens.");
    builder.AppendLine("- Representative workload: one knowledge-base lookup, one complex systems-design request, and one simple coding request.");
    builder.AppendLine();
    builder.AppendLine("## Mode Comparison");
    builder.AppendLine();
    builder.AppendLine("| Mode | Cold median (ms) | Warm mean (ms) | Warm p50 (ms) | Warm p95 (ms) | Warm max (ms) | Added mean vs none (ms) | Warm throughput (req/s) | Managed allocation (KiB/req) | Observed paths |");
    builder.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---|");
    foreach (var result in results)
    {
        var added = result.Warm.MeanMilliseconds - baseline;
        builder.AppendLine(
            $"| {result.Name} | {FormatMilliseconds(result.Cold.ElapsedMilliseconds)} | {FormatMilliseconds(result.Warm.MeanMilliseconds)} | " +
            $"{FormatMilliseconds(result.Warm.P50Milliseconds)} | {FormatMilliseconds(result.Warm.P95Milliseconds)} | {FormatMilliseconds(result.Warm.MaxMilliseconds)} | " +
            $"{FormatMilliseconds(Math.Max(0, added))} | {FormatThroughput(result.Warm.MeanMilliseconds)} | " +
            $"{result.Warm.MeanAllocatedBytes / 1024:F1} | {FormatReasons(result.Warm.ReasonCounts)} |");
    }

    builder.AppendLine();
    builder.AppendLine("## Warm Per-Request Paths");
    builder.AppendLine();
    builder.AppendLine("| Mode | Representative request | Mean (ms) | p50 (ms) | p95 (ms) | Reported router latency (ms) | Managed allocation (KiB/req) | Route reason |");
    builder.AppendLine("|---|---|---:|---:|---:|---:|---:|---|");
    foreach (var result in results)
    {
        foreach (var path in result.Paths)
        {
            builder.AppendLine(
                $"| {result.Name} | {path.Name} | {FormatMilliseconds(path.Statistics.MeanMilliseconds)} | " +
                $"{FormatMilliseconds(path.Statistics.P50Milliseconds)} | {FormatMilliseconds(path.Statistics.P95Milliseconds)} | " +
                $"{FormatMilliseconds(path.Statistics.MeanRouterLatencyMilliseconds)} | " +
                $"{path.Statistics.MeanAllocatedBytes / 1024:F1} | {FormatReasons(path.Statistics.ReasonCounts)} |");
        }
    }

    builder.AppendLine();
    builder.AppendLine("## Interpretation");
    builder.AppendLine();
    builder.AppendLine("- Cold values describe one-time lazy initialization and should be compared by mode on the same machine, not treated as constants.");
    builder.AppendLine("- Warm values are the added pre-dispatch delay visible to a request when stickiness does not bypass inference.");
    builder.AppendLine("- Content hits stop after semantic matching. Content misses in combined mode continue into complexity routing, so that path pays both ONNX queries.");
    builder.AppendLine("- Timings vary with CPU model, thermal state, operating-system scheduling, ONNX Runtime version, prompt length, and route count.");
    builder.AppendLine();
    builder.AppendLine("Run again with `scripts/benchmark-auto-routing.sh --iterations 50 --warmup 10`.");
    return builder.ToString();
}

static string FormatMilliseconds(double milliseconds) =>
    milliseconds < 0.001 ? "<0.001" : milliseconds.ToString("F3", CultureInfo.InvariantCulture);

static string FormatThroughput(double meanMilliseconds) =>
    meanMilliseconds < 0.001
        ? "n/a"
        : (1000 / meanMilliseconds).ToString("F1", CultureInfo.InvariantCulture);

static string FormatReasons(IReadOnlyDictionary<string, int> reasons) =>
    string.Join(", ", reasons.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key)
        .Select(pair => $"`{pair.Key}` ({pair.Value})"));

static double FileSize(string path) => new FileInfo(path).Length;

static void ValidateModelFiles(string repositoryRoot)
{
    var required = new[]
    {
        Path.Combine(repositoryRoot, "Models", "ComplexityRouter", "model_quantized.onnx"),
        Path.Combine(repositoryRoot, "Models", "ComplexityRouter", "tokenizer.json"),
        Path.Combine(repositoryRoot, "Models", "ComplexityRouter", "complexity-router-metadata.json"),
        Path.Combine(repositoryRoot, "Models", "ContentRouter", "model_quantized.onnx"),
        Path.Combine(repositoryRoot, "Models", "ContentRouter", "vocab.txt"),
        Path.Combine(repositoryRoot, "Models", "ContentRouter", "content-router-metadata.json")
    };
    foreach (var path in required)
    {
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"Required benchmark model asset is missing: {path}. Run `git lfs pull` first.");
        }
        if (new FileInfo(path).Length < 1024 &&
            File.ReadAllText(path).StartsWith("version https://git-lfs.github.com/spec/v1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Benchmark model asset is an unresolved Git LFS pointer: {path}.");
        }
    }
}

static string FindRepositoryRoot(string? configuredRoot)
{
    var candidate = new DirectoryInfo(configuredRoot ?? Directory.GetCurrentDirectory());
    while (candidate != null)
    {
        if (File.Exists(Path.Combine(candidate.FullName, "copilot-proxy.sln")))
        {
            return candidate.FullName;
        }
        candidate = candidate.Parent;
    }
    throw new InvalidOperationException("Could not find the repository root. Pass --repository-root <path>.");
}

internal sealed record WorkloadRequest(string Name, string Prompt, int EstimatedPromptTokens = 128);

internal sealed record Measurement(
    double ElapsedMilliseconds,
    long AllocatedBytes,
    double RouterLatencyMilliseconds,
    string Reason);

internal sealed record ModeResult(
    string Name,
    bool ComplexityEnabled,
    bool ContentEnabled,
    Measurement Cold,
    Statistics Warm,
    IReadOnlyList<PathResult> Paths);

internal sealed record PathResult(string Name, Statistics Statistics);

internal sealed record Statistics(
    double MeanMilliseconds,
    double P50Milliseconds,
    double P95Milliseconds,
    double MaxMilliseconds,
    double MeanAllocatedBytes,
    double MeanRouterLatencyMilliseconds,
    IReadOnlyDictionary<string, int> ReasonCounts)
{
    public static Statistics From(IReadOnlyList<Measurement> samples)
    {
        var ordered = samples.Select(sample => sample.ElapsedMilliseconds).Order().ToArray();
        var reasons = samples
            .GroupBy(sample => sample.Reason, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        return new Statistics(
            samples.Average(sample => sample.ElapsedMilliseconds),
            Percentile(ordered, 0.50),
            Percentile(ordered, 0.95),
            ordered[^1],
            samples.Average(sample => (double)sample.AllocatedBytes),
            samples.Average(sample => sample.RouterLatencyMilliseconds),
            reasons);
    }

    private static double Percentile(double[] ordered, double percentile)
    {
        var index = (ordered.Length - 1) * percentile;
        var lower = (int)Math.Floor(index);
        var upper = (int)Math.Ceiling(index);
        if (lower == upper)
        {
            return ordered[lower];
        }
        var fraction = index - lower;
        return ordered[lower] + (ordered[upper] - ordered[lower]) * fraction;
    }
}

internal sealed class RoutingRuntime : IDisposable
{
    public RoutingRuntime(
        IAutoModelResolver resolver,
        IComplexityRouter complexityRouter,
        IContentVectorRouter? contentRouter)
    {
        Resolver = resolver;
        ComplexityRouter = complexityRouter;
        ContentRouter = contentRouter;
    }

    public IAutoModelResolver Resolver { get; }
    public IComplexityRouter ComplexityRouter { get; }
    public IContentVectorRouter? ContentRouter { get; }

    public void Dispose()
    {
        ContentRouter?.Dispose();
        ComplexityRouter.Dispose();
    }
}

internal sealed class BenchmarkArguments
{
    public int Iterations { get; private set; } = 30;
    public int WarmupIterations { get; private set; } = 5;
    public int ColdRuns { get; private set; } = 3;
    public string? OutputPath { get; private set; }
    public string? RepositoryRoot { get; private set; }

    public static BenchmarkArguments Parse(string[] args)
    {
        var result = new BenchmarkArguments();
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--iterations":
                    result.Iterations = ReadPositiveInteger(args, ref index, "--iterations");
                    break;
                case "--warmup":
                    result.WarmupIterations = ReadPositiveInteger(args, ref index, "--warmup");
                    break;
                case "--cold-runs":
                    result.ColdRuns = ReadPositiveInteger(args, ref index, "--cold-runs");
                    break;
                case "--output":
                    result.OutputPath = ReadValue(args, ref index, "--output");
                    break;
                case "--repository-root":
                    result.RepositoryRoot = ReadValue(args, ref index, "--repository-root");
                    break;
                case "--help":
                case "-h":
                    Console.WriteLine("Usage: AutoRoutingBenchmark [--iterations N] [--warmup N] [--cold-runs N] [--output PATH] [--repository-root PATH]");
                    Environment.Exit(0);
                    break;
                default:
                    throw new ArgumentException($"Unknown benchmark argument '{args[index]}'.");
            }
        }
        return result;
    }

    private static string ReadValue(string[] args, ref int index, string option)
    {
        if (++index >= args.Length || string.IsNullOrWhiteSpace(args[index]))
        {
            throw new ArgumentException($"{option} requires a value.");
        }
        return args[index];
    }

    private static int ReadPositiveInteger(string[] args, ref int index, string option)
    {
        var text = ReadValue(args, ref index, option);
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 1)
        {
            throw new ArgumentException($"{option} must be a positive integer.");
        }
        return value;
    }
}

internal sealed class NoOpComplexityRouter : IComplexityRouter
{
    public bool IsAvailable => true;

    public Task<ComplexityPrediction> PredictComplexityAsync(
        string prompt,
        CancellationToken cancellationToken) =>
        Task.FromResult(new ComplexityPrediction(0.0, TimeSpan.Zero));

    public void Dispose()
    {
    }
}

internal sealed class DisabledAutoModelResolver : IAutoModelResolver
{
    public bool IsEnabled => false;
    public bool UsesCopilot => false;
    public string VirtualModel => "router";
    public bool IsRouterModel(string? model) => false;
    public Task<AutoRoutingDecision> ResolveAsync(
        AutoRoutingResolutionRequest request,
        CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Auto-routing is disabled for the baseline benchmark.");
}
