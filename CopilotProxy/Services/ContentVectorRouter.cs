// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace CopilotProxy.Services;

public interface IContentVectorRouter : IDisposable
{
    bool IsAvailable { get; }
    Task<ContentRouteMatch?> MatchAsync(string text, CancellationToken cancellationToken);
}

public sealed record ContentRouteMatch(
    string RouteName,
    AutoRoutingTarget Target,
    int? ContextWindowTokens,
    double Similarity,
    bool Sticky,
    TimeSpan Latency);

public sealed class ContentVectorRouter : IContentVectorRouter
{
    private readonly AutoRoutingContentOptions _options;
    private readonly ILogger<ContentVectorRouter> _logger;
    private readonly SemaphoreSlim _inferenceGate = new(1, 1);
    private readonly SemaphoreSlim _initializationGate = new(1, 1);
    private InferenceSession? _session;
    private BertTokenizer? _tokenizer;
    private ContentRouterMetadata? _metadata;
    private IReadOnlyList<PreparedContentRoute> _routes = Array.Empty<PreparedContentRoute>();
    private bool _initialized;
    private bool _disposed;

    public ContentVectorRouter(AutoRoutingContentOptions options, ILogger<ContentVectorRouter> logger)
    {
        _options = options;
        _logger = logger;
    }

    public bool IsAvailable => _initialized && _session != null && _tokenizer != null && _metadata != null;

    public async Task<ContentRouteMatch?> MatchAsync(string text, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_options.Enabled)
        {
            return null;
        }

        await EnsureInitializedAsync(cancellationToken);
        if (!IsAvailable)
        {
            throw new InvalidOperationException("The local content-vector router is unavailable.");
        }

        var boundedText = text.Length <= _options.Input.MaxCharacters
            ? text
            : text[.._options.Input.MaxCharacters];
        var stopwatch = Stopwatch.StartNew();
        var query = await EmbedAsync(boundedText, cancellationToken);
        ContentRouteMatch? best = null;
        double? secondBest = null;

        foreach (var route in _routes)
        {
            var similarity = Dot(query, route.Centroid);
            if (similarity < route.Options.Threshold)
            {
                continue;
            }

            if (best == null || similarity > best.Similarity)
            {
                secondBest = best?.Similarity;
                best = new ContentRouteMatch(
                    route.Options.Name.Trim(),
                    route.Target,
                    route.Options.ContextWindowTokens,
                    similarity,
                    route.Options.Sticky,
                    TimeSpan.Zero);
            }
            else if (!secondBest.HasValue || similarity > secondBest.Value)
            {
                secondBest = similarity;
            }
        }

        if (best == null || secondBest.HasValue && best.Similarity - secondBest.Value < _options.MinMatchMargin)
        {
            return null;
        }

        stopwatch.Stop();
        return best with { Latency = stopwatch.Elapsed };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _session?.Dispose();
        _inferenceGate.Dispose();
        _initializationGate.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (IsAvailable)
        {
            return;
        }

        await _initializationGate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            try
            {
                var paths = ResolvePaths();
                _metadata = await ReadMetadataAsync(paths.MetadataPath, cancellationToken);
                _tokenizer = BertTokenizer.Create(paths.TokenizerPath, new BertOptions
                {
                    LowerCaseBeforeTokenization = _metadata.LowerCaseBeforeTokenization,
                    ApplyBasicTokenization = true,
                    SplitOnSpecialTokens = true
                });
                var sessionOptions = new Microsoft.ML.OnnxRuntime.SessionOptions
                {
                    IntraOpNumThreads = _options.EmbeddingModel.IntraOpThreads,
                    InterOpNumThreads = 1,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
                };
                _session = new InferenceSession(paths.ModelPath, sessionOptions);
                ValidateGraph(_session, _metadata);
                _initialized = true;

                var prepared = new List<PreparedContentRoute>(_options.Routes.Count(route => route.Examples.Length > 0));
                foreach (var route in _options.Routes.Where(route => route.Examples.Length > 0))
                {
                    var vectors = new List<float[]>(route.Examples.Length);
                    foreach (var example in route.Examples)
                    {
                        vectors.Add(await EmbedAsync(example, cancellationToken));
                    }
                    prepared.Add(new PreparedContentRoute(
                        route,
                        AutoRoutingConfiguration.ParseTarget(route.Target, $"content route '{route.Name}'"),
                        Normalize(Centroid(vectors))));
                }
                _routes = prepared;
                _logger.LogInformation(
                    "Loaded content-router model {SourceModel} at revision {Revision} with {RouteCount} semantic routes from {ModelPath}.",
                    _metadata.SourceModel,
                    _metadata.SourceRevision,
                    _routes.Count,
                    paths.ModelPath);
            }
            catch (Exception exception)
            {
                _session?.Dispose();
                _session = null;
                _tokenizer = null;
                _metadata = null;
                _routes = Array.Empty<PreparedContentRoute>();
                _initialized = false;
                _logger.LogError(exception, "The local content-router embedding model could not be initialized.");
                throw;
            }
        }
        finally
        {
            _initializationGate.Release();
        }
    }

    private async Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException("The content-router model is not initialized.");
        }

        await _inferenceGate.WaitAsync(cancellationToken);
        try
        {
            var tokenIds = BuildTokenIds(text);
            var length = tokenIds.Length;
            var inputIds = new DenseTensor<long>([1, length]);
            var attentionMask = new DenseTensor<long>([1, length]);
            var tokenTypeIds = new DenseTensor<long>([1, length]);
            for (var index = 0; index < length; index++)
            {
                inputIds[0, index] = tokenIds[index];
                attentionMask[0, index] = 1;
                tokenTypeIds[0, index] = 0;
            }

            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor(_metadata!.Inputs.InputIds, inputIds),
                NamedOnnxValue.CreateFromTensor(_metadata.Inputs.AttentionMask, attentionMask)
            };
            if (!string.IsNullOrWhiteSpace(_metadata.Inputs.TokenTypeIds) &&
                _session!.InputMetadata.ContainsKey(_metadata.Inputs.TokenTypeIds))
            {
                inputs.Add(NamedOnnxValue.CreateFromTensor(_metadata.Inputs.TokenTypeIds, tokenTypeIds));
            }

            using var results = _session!.Run(inputs);
            var output = results.FirstOrDefault(result =>
                string.Equals(result.Name, _metadata.OutputName, StringComparison.Ordinal));
            if (output == null)
            {
                throw new InvalidOperationException(
                    $"The content-router ONNX graph did not return output '{_metadata.OutputName}'.");
            }

            var tokens = output.AsTensor<float>();
            var embedding = new float[_metadata.EmbeddingDimension];
            var dimensions = tokens.Dimensions;
            if (dimensions.Length != 3 || dimensions[0] != 1 || dimensions[1] != length || dimensions[2] != embedding.Length)
            {
                throw new InvalidOperationException("The content-router token output dimensions did not match its metadata.");
            }

            for (var token = 0; token < length; token++)
            {
                for (var dimension = 0; dimension < embedding.Length; dimension++)
                {
                    embedding[dimension] += tokens[0, token, dimension];
                }
            }
            for (var dimension = 0; dimension < embedding.Length; dimension++)
            {
                embedding[dimension] /= length;
            }
            return Normalize(embedding);
        }
        finally
        {
            _inferenceGate.Release();
        }
    }

    private int[] BuildTokenIds(string text)
    {
        var content = _tokenizer!.EncodeToIds(
            text,
            considerPreTokenization: true,
            considerNormalization: true);
        var limit = Math.Max(0, _options.EmbeddingModel.MaxSequenceLength - 2);
        var result = new int[Math.Min(content.Count, limit) + 2];
        result[0] = _tokenizer.ClassificationTokenId;
        for (var index = 1; index < result.Length - 1; index++)
        {
            result[index] = content[index - 1];
        }
        result[^1] = _tokenizer.SeparatorTokenId;
        return result;
    }

    private ContentRouterPaths ResolvePaths()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Models", "ContentRouter");
        return new ContentRouterPaths(
            PlatformPath.GetFullPath(_options.EmbeddingModel.ModelPath ?? Path.Combine(directory, "model_quantized.onnx")),
            PlatformPath.GetFullPath(_options.EmbeddingModel.TokenizerPath ?? Path.Combine(directory, "vocab.txt")),
            PlatformPath.GetFullPath(_options.EmbeddingModel.MetadataPath ?? Path.Combine(directory, "content-router-metadata.json")));
    }

    private static async Task<ContentRouterMetadata> ReadMetadataAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<ContentRouterMetadata>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException($"Content-router metadata '{path}' is empty.");
    }

    private static void ValidateGraph(InferenceSession session, ContentRouterMetadata metadata)
    {
        if (metadata.EmbeddingDimension <= 0 || !string.Equals(metadata.PoolingMode, "mean_tokens", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Content-router metadata must describe mean-token pooling and a positive embedding dimension.");
        }
        ValidateInput(session, metadata.Inputs.InputIds);
        ValidateInput(session, metadata.Inputs.AttentionMask);
        if (!string.IsNullOrWhiteSpace(metadata.Inputs.TokenTypeIds) &&
            session.InputMetadata.TryGetValue(metadata.Inputs.TokenTypeIds, out var tokenType) &&
            (tokenType.ElementType != typeof(long) || tokenType.Dimensions.Length != 2))
        {
            throw new InvalidDataException($"Content-router input '{metadata.Inputs.TokenTypeIds}' is incompatible.");
        }
        if (!session.OutputMetadata.TryGetValue(metadata.OutputName, out var output) ||
            output.Dimensions.Length != 3 ||
            output.Dimensions[^1] != metadata.EmbeddingDimension ||
            output.ElementType != typeof(float))
        {
            throw new InvalidDataException(
                $"Content-router output '{metadata.OutputName}' does not expose [batch, tokens, {metadata.EmbeddingDimension}] float values.");
        }
    }

    private static void ValidateInput(InferenceSession session, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            !session.InputMetadata.TryGetValue(name, out var input) ||
            input.ElementType != typeof(long) || input.Dimensions.Length != 2)
        {
            throw new InvalidDataException($"Required content-router input '{name}' is missing or incompatible.");
        }
    }

    private static float[] Centroid(IReadOnlyList<float[]> vectors)
    {
        var result = new float[vectors[0].Length];
        foreach (var vector in vectors)
        {
            for (var index = 0; index < result.Length; index++)
            {
                result[index] += vector[index];
            }
        }
        for (var index = 0; index < result.Length; index++)
        {
            result[index] /= vectors.Count;
        }
        return result;
    }

    private static float[] Normalize(float[] vector)
    {
        double norm = 0;
        foreach (var value in vector)
        {
            norm += value * (double)value;
        }
        norm = Math.Sqrt(norm);
        if (norm <= double.Epsilon)
        {
            throw new InvalidOperationException("Cannot normalize a zero-length embedding vector.");
        }
        for (var index = 0; index < vector.Length; index++)
        {
            vector[index] = (float)(vector[index] / norm);
        }
        return vector;
    }

    private static double Dot(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        double result = 0;
        for (var index = 0; index < left.Length; index++)
        {
            result += left[index] * (double)right[index];
        }
        return result;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private sealed record ContentRouterPaths(string ModelPath, string TokenizerPath, string MetadataPath);
    private sealed record PreparedContentRoute(
        AutoRoutingContentRouteOptions Options,
        AutoRoutingTarget Target,
        float[] Centroid);
}

public sealed class ContentRouterMetadata
{
    [JsonPropertyName("sourceModel")]
    public string SourceModel { get; set; } = string.Empty;

    [JsonPropertyName("sourceRevision")]
    public string SourceRevision { get; set; } = string.Empty;

    [JsonPropertyName("embeddingDimension")]
    public int EmbeddingDimension { get; set; }

    [JsonPropertyName("poolingMode")]
    public string PoolingMode { get; set; } = "mean_tokens";

    [JsonPropertyName("normalization")]
    public string Normalization { get; set; } = "l2";

    [JsonPropertyName("lowerCaseBeforeTokenization")]
    public bool LowerCaseBeforeTokenization { get; set; } = true;

    [JsonPropertyName("inputs")]
    public ContentRouterInputMetadata Inputs { get; set; } = new();

    [JsonPropertyName("outputName")]
    public string OutputName { get; set; } = "last_hidden_state";
}

public sealed class ContentRouterInputMetadata
{
    [JsonPropertyName("inputIds")]
    public string InputIds { get; set; } = "input_ids";

    [JsonPropertyName("attentionMask")]
    public string AttentionMask { get; set; } = "attention_mask";

    [JsonPropertyName("tokenTypeIds")]
    public string? TokenTypeIds { get; set; }
}
