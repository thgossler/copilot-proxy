// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace CopilotProxy.Services;

public interface IComplexityRouter : IDisposable
{
    bool IsAvailable { get; }
    Task<ComplexityPrediction> PredictComplexityAsync(string prompt, CancellationToken cancellationToken);
}

public sealed record ComplexityPrediction(double StrongWinRate, TimeSpan Latency);

public sealed class ComplexityRouter : IComplexityRouter
{
    private readonly AutoRoutingComplexityRouterModelOptions _options;
    private readonly ILogger<ComplexityRouter> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _initializationGate = new(1, 1);
    private InferenceSession? _session;
    private SentencePieceTokenizer? _tokenizer;
    private ComplexityRouterMetadata? _metadata;
    private bool _initialized;
    private bool _disposed;

    public ComplexityRouter(AutoRoutingComplexityRouterModelOptions options, ILogger<ComplexityRouter> logger)
    {
        _options = options;
        _logger = logger;
    }

    public bool IsAvailable => _initialized && _session != null && _tokenizer != null && _metadata != null;

    public async Task<ComplexityPrediction> PredictComplexityAsync(
        string prompt,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureInitializedAsync(cancellationToken);
        if (!IsAvailable)
        {
            throw new InvalidOperationException("The local complexity router is unavailable.");
        }

        var stopwatch = Stopwatch.StartNew();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var tokenIds = BuildTokenIds(prompt);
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

            var inputs = new List<NamedOnnxValue>(3)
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
                    $"The complexity router ONNX graph did not return output '{_metadata.OutputName}'.");
            }

            var logits = output.AsTensor<float>().ToArray();
            if (logits.Length != _metadata.LogitCount)
            {
                throw new InvalidOperationException(
                    $"The complexity router ONNX graph returned {logits.Length} logits; exactly {_metadata.LogitCount} were expected.");
            }

            var score = StableSoftmax(logits, _metadata.StrongLabelIndex);
            stopwatch.Stop();
            return new ComplexityPrediction(score, stopwatch.Elapsed);
        }
        finally
        {
            _gate.Release();
        }
    }

    public static double StableSoftmax(ReadOnlySpan<float> logits, int selectedIndex)
    {
        if (logits.Length == 0 || selectedIndex < 0 || selectedIndex >= logits.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(selectedIndex));
        }

        var maximum = float.NegativeInfinity;
        foreach (var logit in logits)
        {
            maximum = Math.Max(maximum, logit);
        }

        double sum = 0;
        double selected = 0;
        for (var index = 0; index < logits.Length; index++)
        {
            var value = Math.Exp(logits[index] - maximum);
            sum += value;
            if (index == selectedIndex)
            {
                selected = value;
            }
        }

        return selected / sum;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session?.Dispose();
        _gate.Dispose();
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
                await using (var tokenizerStream = File.OpenRead(paths.VocabPath))
                {
                    _tokenizer = Path.GetExtension(paths.VocabPath).Equals(".json", StringComparison.OrdinalIgnoreCase)
                        ? SentencePieceTokenizer.CreateFromTokenizerJson(
                            tokenizerStream,
                            addBeginningOfSentence: false,
                            addEndOfSentence: false,
                            specialTokens: null)
                        : SentencePieceTokenizer.Create(
                            tokenizerStream,
                            addBeginningOfSentence: false,
                            addEndOfSentence: false,
                            specialTokens: null);
                }

                var sessionOptions = new Microsoft.ML.OnnxRuntime.SessionOptions
                {
                    IntraOpNumThreads = _options.IntraOpThreads,
                    InterOpNumThreads = 1,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
                };
                _session = new InferenceSession(paths.ModelPath, sessionOptions);
                ValidateGraph(_session, _metadata);
                _initialized = true;
                _logger.LogInformation(
                    "Loaded complexity router model {SourceModel} at revision {Revision} from {ModelPath}.",
                    _metadata.SourceModel,
                    _metadata.SourceRevision,
                    paths.ModelPath);
            }
            catch (Exception exception)
            {
                _session?.Dispose();
                _session = null;
                _tokenizer = null;
                _metadata = null;
                _initialized = false;
                _logger.LogError(exception, "The local complexity router ONNX model could not be initialized.");
                throw new InvalidOperationException(
                    "The local complexity router model is unavailable; the configured fallback target will be used.",
                    exception);
            }
        }
        finally
        {
            _initializationGate.Release();
        }
    }

    private int[] BuildTokenIds(string prompt)
    {
        var content = _tokenizer!.EncodeToIds(
            prompt ?? string.Empty,
            addBeginningOfSentence: false,
            addEndOfSentence: false,
            considerPreTokenization: true,
            considerNormalization: true);
        var contentLimit = Math.Max(0, _options.MaxSequenceLength - 2);
        var result = new int[Math.Min(content.Count, contentLimit) + 2];
        result[0] = _metadata!.BeginningOfSentenceTokenId;
        for (var index = 1; index < result.Length - 1; index++)
        {
            result[index] = content[index - 1];
        }
        result[^1] = _metadata.EndOfSentenceTokenId;
        return result;
    }

    private ComplexityRouterPaths ResolvePaths()
    {
        var complexityRouterDirectory = Path.Combine(AppContext.BaseDirectory, "Models", "ComplexityRouter");
        var modelPath = _options.ModelPath ?? Path.Combine(complexityRouterDirectory, "model_quantized.onnx");
        var vocabPath = _options.VocabPath ?? Path.Combine(complexityRouterDirectory, "tokenizer.json");
        var metadataPath = _options.MetadataPath ?? Path.Combine(complexityRouterDirectory, "complexity-router-metadata.json");
        return new ComplexityRouterPaths(
            PlatformPath.GetFullPath(modelPath),
            PlatformPath.GetFullPath(vocabPath),
            PlatformPath.GetFullPath(metadataPath));
    }

    private static async Task<ComplexityRouterMetadata> ReadMetadataAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<ComplexityRouterMetadata>(stream, ComplexityRouterJsonOptions, cancellationToken)
            ?? throw new InvalidDataException($"Complexity router metadata '{path}' is empty.");
    }

    private static void ValidateGraph(InferenceSession session, ComplexityRouterMetadata metadata)
    {
        if (metadata.LogitCount != 3 || string.IsNullOrWhiteSpace(metadata.OutputName) ||
            metadata.StrongLabelIndex < 0 || metadata.StrongLabelIndex >= metadata.LogitCount)
        {
            throw new InvalidDataException("Complexity router metadata must describe a valid three-class output and strong label index.");
        }

        ValidateInput(session, metadata.Inputs.InputIds);
        ValidateInput(session, metadata.Inputs.AttentionMask);
        if (!string.IsNullOrWhiteSpace(metadata.Inputs.TokenTypeIds))
        {
            ValidateOptionalInput(session, metadata.Inputs.TokenTypeIds);
        }

        if (!session.OutputMetadata.TryGetValue(metadata.OutputName, out var output) ||
            output.Dimensions.Length != 2 ||
            output.Dimensions[^1] != metadata.LogitCount ||
            output.ElementType != typeof(float))
        {
            throw new InvalidDataException(
                $"Router output '{metadata.OutputName}' does not have the expected float [batch, {metadata.LogitCount}] shape.");
        }
    }

    private static void ValidateInput(InferenceSession session, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || !session.InputMetadata.TryGetValue(name, out var metadata) ||
            metadata.ElementType != typeof(long) || metadata.Dimensions.Length != 2)
        {
            throw new InvalidDataException($"Required router input '{name}' is missing or incompatible.");
        }
    }

    private static void ValidateOptionalInput(InferenceSession session, string name)
    {
        if (session.InputMetadata.TryGetValue(name, out var metadata) &&
            (metadata.ElementType != typeof(long) || metadata.Dimensions.Length != 2))
        {
            throw new InvalidDataException($"Router input '{name}' is incompatible with a 2D Int64 tensor.");
        }
    }

    private static readonly JsonSerializerOptions ComplexityRouterJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private sealed record ComplexityRouterPaths(
        string ModelPath,
        string VocabPath,
        string MetadataPath);
}

public sealed class ComplexityRouterMetadata
{
    [JsonPropertyName("sourceModel")]
    public string SourceModel { get; set; } = string.Empty;

    [JsonPropertyName("sourceRevision")]
    public string SourceRevision { get; set; } = string.Empty;

    [JsonPropertyName("strongLabel")]
    public string StrongLabel { get; set; } = string.Empty;

    [JsonPropertyName("strongLabelIndex")]
    public int StrongLabelIndex { get; set; }

    [JsonPropertyName("logitCount")]
    public int LogitCount { get; set; } = 3;

    [JsonPropertyName("beginningOfSentenceTokenId")]
    public int BeginningOfSentenceTokenId { get; set; }

    [JsonPropertyName("endOfSentenceTokenId")]
    public int EndOfSentenceTokenId { get; set; }

    [JsonPropertyName("inputs")]
    public RouterInputMetadata Inputs { get; set; } = new();

    [JsonPropertyName("outputName")]
    public string OutputName { get; set; } = "logits";
}

public sealed class RouterInputMetadata
{
    [JsonPropertyName("inputIds")]
    public string InputIds { get; set; } = "input_ids";

    [JsonPropertyName("attentionMask")]
    public string AttentionMask { get; set; } = "attention_mask";

    [JsonPropertyName("tokenTypeIds")]
    public string? TokenTypeIds { get; set; }
}

