// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace CopilotProxy.Services;

public sealed class ComplexityRouterModelBundleService
{
    public const string DefaultGitHubRepository = "thgossler/copilot-proxy";
    public const string ReleaseAssetName = "CopilotProxy-Complexity-Router-Model.zip";
    public const string LegacyReleaseAssetName = "CopilotProxy-Router-Model.zip";
    public const string MetadataFileName = "complexity-router-metadata.json";
    public const string LegacyMetadataFileName = "router-metadata.json";

    private static readonly HashSet<string> ApprovedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    };

    private readonly HttpClient _httpClient;
    private readonly ProxyOptions _options;
    private readonly ILogger<ComplexityRouterModelBundleService> _logger;

    public ComplexityRouterModelBundleService(
        HttpClient httpClient,
        ProxyOptions options,
        ILogger<ComplexityRouterModelBundleService> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        var complexityRouting = _options.AutoRouting;
        if (!complexityRouting.ComplexityRoutingEnabled && !complexityRouting.UpdateComplexityRouterModel ||
            complexityRouting.ComplexityRoutingEnabled && !complexityRouting.UpdateComplexityRouterModel &&
            !AutoRoutingConfiguration.BuildPolicy(complexityRouting).HasDistinctComplexityTargets)
        {
            return;
        }

        var existing = ResolveExistingBundle();
        if (existing != null && !complexityRouting.UpdateComplexityRouterModel)
        {
            ApplyPaths(existing);
            _logger.LogInformation("Using complexity router model bundle from {Directory}.", existing);
            return;
        }

        if (!complexityRouting.ComplexityDownload.Enabled)
        {
            if (existing != null)
            {
                ApplyPaths(existing);
            }
            _logger.LogWarning("The complexity router model is unavailable and automatic downloads are disabled; auto-routing will use its fallback tier when possible.");
            return;
        }

        try
        {
            var installed = await DownloadLatestAsync(existing, cancellationToken);
            ApplyPaths(installed);
            _logger.LogInformation("Complexity router model bundle is ready at {Directory}.", installed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (existing != null)
            {
                ApplyPaths(existing);
                _logger.LogWarning(exception, "Complexity router model update failed; retaining the existing bundle at {Directory}.", existing);
                return;
            }

            _logger.LogError(exception, "The complexity router model could not be downloaded; auto-routing will use its fallback tier when possible.");
        }
    }

    internal string? ResolveExistingBundle() => ResolveExistingBundle(AppContext.BaseDirectory);

    internal string? ResolveExistingBundle(string applicationBaseDirectory)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(_options.AutoRouting.ComplexityRouterModel.ModelPath) &&
            !string.IsNullOrWhiteSpace(_options.AutoRouting.ComplexityRouterModel.VocabPath) &&
            !string.IsNullOrWhiteSpace(_options.AutoRouting.ComplexityRouterModel.MetadataPath))
        {
            candidates.AddRange(
            [
                Path.GetDirectoryName(_options.AutoRouting.ComplexityRouterModel.ModelPath)!,
                Path.GetDirectoryName(_options.AutoRouting.ComplexityRouterModel.VocabPath)!,
                Path.GetDirectoryName(_options.AutoRouting.ComplexityRouterModel.MetadataPath)!
            ]);
        }
        candidates.Add(Path.Combine(applicationBaseDirectory, "Models", "ComplexityRouter"));
        candidates.Add(Path.Combine(applicationBaseDirectory, "Models", "Router"));
        candidates.Add(GetUserCacheDirectory());

        return candidates
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(IsUsableLocalBundle);
    }

    internal static bool IsCompleteBundle(string directory)
    {
        return IsUsableLocalBundle(directory) && VerifyChecksums(directory, throwOnFailure: false, requireCompleteManifest: true);
    }

    private static bool IsUsableLocalBundle(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return false;
        }

        var required = new[]
        {
            "model_quantized.onnx",
            "tokenizer.json",
            "SHA256SUMS"
        };
        var metadataPath = ResolveMetadataPath(directory);
        if (metadataPath == null ||
            !required.All(file => File.Exists(Path.Combine(directory, file)) &&
                                  !LooksLikeGitLfsPointer(Path.Combine(directory, file))) ||
            LooksLikeGitLfsPointer(metadataPath))
        {
            return false;
        }

        var manifest = Path.Combine(directory, "SHA256SUMS");
        return !File.Exists(manifest) || VerifyChecksums(directory, throwOnFailure: false, requireCompleteManifest: true);
    }

    private async Task<string> DownloadLatestAsync(string? existingDirectory, CancellationToken cancellationToken)
    {
        var cacheDirectory = GetUserCacheDirectory();
        var stateDirectory = Path.GetDirectoryName(cacheDirectory)!;
        Directory.CreateDirectory(stateDirectory);
        var lockPath = Path.Combine(stateDirectory, "complexity-router-update.lock");
        using var updateLock = await AcquireLockAsync(lockPath, cancellationToken);

        var current = ResolveExistingBundle();
        if (current != null && current != existingDirectory)
        {
            existingDirectory = current;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.AutoRouting.ComplexityDownload.Timeout);
        var repository = NormalizeRepository(_options.AutoRouting.ComplexityDownload.GitHubRepository);
        var release = await GetLatestReleaseAsync(repository, timeout.Token);
        var asset = release.Assets.FirstOrDefault(item =>
                string.Equals(item.Name, ReleaseAssetName, StringComparison.OrdinalIgnoreCase)) ??
            release.Assets.FirstOrDefault(item =>
                string.Equals(item.Name, LegacyReleaseAssetName, StringComparison.OrdinalIgnoreCase)) ??
            throw new InvalidOperationException(
                $"GitHub release '{release.TagName}' does not contain '{ReleaseAssetName}'.");

        var statePath = Path.Combine(cacheDirectory, "release-state.json");
        if (existingDirectory != null &&
            string.Equals(Path.GetFullPath(existingDirectory), Path.GetFullPath(cacheDirectory), StringComparison.OrdinalIgnoreCase) &&
            File.Exists(statePath))
        {
            await using var stateStream = File.OpenRead(statePath);
            var state = await JsonSerializer.DeserializeAsync<ComplexityRouterReleaseState>(
                stateStream,
                cancellationToken: timeout.Token);
            if (state != null &&
                string.Equals(state.Repository, repository, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(state.TagName, release.TagName, StringComparison.Ordinal) &&
                state.AssetId == asset.Id)
            {
                _logger.LogInformation("Complexity router model bundle {TagName} is already current.", release.TagName);
                return existingDirectory;
            }
        }

        var temporaryRoot = Path.Combine(stateDirectory, $"complexity-router-download-{Guid.NewGuid():N}");
        var archivePath = Path.Combine(temporaryRoot, ReleaseAssetName);
        Directory.CreateDirectory(temporaryRoot);
        try
        {
            await DownloadAsync(asset.BrowserDownloadUrl, archivePath, timeout.Token);
            var extracted = Path.Combine(temporaryRoot, "bundle");
            ExtractBundle(archivePath, extracted);
            VerifyChecksums(extracted, throwOnFailure: true, requireCompleteManifest: true);
            var metadataPath = ResolveMetadataPath(extracted) ??
                throw new InvalidDataException("Downloaded complexity router metadata is missing.");
            await ValidateMetadataAsync(metadataPath, timeout.Token);
            await File.WriteAllTextAsync(
                Path.Combine(extracted, "release-state.json"),
                JsonSerializer.Serialize(new ComplexityRouterReleaseState(repository, release.TagName, asset.Id)),
                timeout.Token);
            PromoteAtomically(extracted, cacheDirectory);
            _logger.LogInformation("Updated complexity router model bundle to release {TagName}.", release.TagName);
            return cacheDirectory;
        }
        finally
        {
            try
            {
                Directory.Delete(temporaryRoot, recursive: true);
            }
            catch
            {
                // A failed cleanup must not make an otherwise valid promoted bundle unusable.
            }
        }
    }

    private async Task<GitHubRelease> GetLatestReleaseAsync(string repository, CancellationToken cancellationToken)
    {
        var url = new Uri($"https://api.github.com/repos/{repository}/releases/latest");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd("CopilotProxy");
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<GitHubRelease>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("GitHub returned an empty release response.");
    }

    private async Task DownloadAsync(Uri url, string destination, CancellationToken cancellationToken)
    {
        var current = url;
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            if (!string.Equals(current.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                !ApprovedDownloadHosts.Contains(current.Host))
            {
                throw new InvalidOperationException($"Complexity router model download redirected to unapproved URL '{current}'.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("CopilotProxy");
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (response.Headers.Location == null)
                {
                    throw new InvalidOperationException("Complexity router model download returned a redirect without a location.");
                }
                current = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(current, response.Headers.Location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var output = File.Create(destination);
            await input.CopyToAsync(output, cancellationToken);
            return;
        }

        throw new InvalidOperationException("Complexity router model download exceeded the redirect limit.");
    }

    private static void ExtractBundle(string archivePath, string destination)
    {
        Directory.CreateDirectory(destination);
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "model_quantized.onnx",
            "tokenizer.json",
            "tokenizer_config.json",
            "special_tokens_map.json",
            "sentencepiece.bpe.model",
            "config.json",
            "LICENSE",
            MetadataFileName,
            LegacyMetadataFileName,
            "SHA256SUMS"
        };
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/', StringComparison.Ordinal))
            {
                continue;
            }
            var fileName = Path.GetFileName(entry.FullName);
            if (!allowed.Contains(fileName) || entry.FullName.Contains("..", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Complexity router model archive contains unapproved entry '{entry.FullName}'.");
            }
            entry.ExtractToFile(Path.Combine(destination, fileName), overwrite: true);
        }
    }

    private static bool VerifyChecksums(
        string directory,
        bool throwOnFailure,
        bool requireCompleteManifest = false)
    {
        try
        {
            var manifestPath = Path.Combine(directory, "SHA256SUMS");
            var lines = File.ReadLines(manifestPath);
            var verified = 0;
            var listedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var separator = line.IndexOf("  ", StringComparison.Ordinal);
                if (separator != 64)
                {
                    throw new InvalidDataException($"Invalid checksum entry '{line}'.");
                }
                var expected = line[..separator].Trim();
                var name = line[(separator + 2)..].Trim();
                if (Path.GetFileName(name) != name)
                {
                    throw new InvalidDataException($"Checksum entry '{name}' is not a file name.");
                }
                var actualPath = Path.Combine(directory, name);
                if (!File.Exists(actualPath) || !string.Equals(HashFile(actualPath), expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Checksum verification failed for complexity router asset '{name}'.");
                }
                listedFiles.Add(name);
                verified++;
            }

            if (requireCompleteManifest)
            {
                var payloadFiles = Directory.EnumerateFiles(directory)
                    .Select(Path.GetFileName)
                    .Where(name => !string.IsNullOrWhiteSpace(name) &&
                                   !string.Equals(name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase) &&
                                   !string.Equals(name, "release-state.json", StringComparison.OrdinalIgnoreCase))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!payloadFiles.SetEquals(listedFiles))
                {
                    throw new InvalidDataException("The complexity router checksum manifest does not list every bundle file exactly once.");
                }
            }
            return verified > 0;
        }
        catch when (!throwOnFailure)
        {
            return false;
        }
    }

    private static async Task ValidateMetadataAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var metadata = await JsonSerializer.DeserializeAsync<ComplexityRouterMetadata>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("Downloaded complexity router metadata is empty.");
        if (!string.Equals(metadata.SourceModel, "routellm/bert_gpt4_augmented", StringComparison.Ordinal) ||
            metadata.StrongLabelIndex is < 0 or > 2 ||
            metadata.LogitCount != 3)
        {
            throw new InvalidDataException("Downloaded complexity router metadata does not describe the supported RouteLLM model.");
        }
    }

    private static void PromoteAtomically(string extracted, string destination)
    {
        var backup = destination + $".old-{Guid.NewGuid():N}";
        if (Directory.Exists(destination))
        {
            Directory.Move(destination, backup);
        }
        try
        {
            Directory.Move(extracted, destination);
        }
        catch
        {
            if (!Directory.Exists(destination) && Directory.Exists(backup))
            {
                Directory.Move(backup, destination);
            }
            throw;
        }
        if (Directory.Exists(backup))
        {
            Directory.Delete(backup, recursive: true);
        }
    }

    private void ApplyPaths(string directory)
    {
        _options.AutoRouting.ComplexityRouterModel.ModelPath = Path.Combine(directory, "model_quantized.onnx");
        _options.AutoRouting.ComplexityRouterModel.VocabPath = Path.Combine(directory, "tokenizer.json");
        _options.AutoRouting.ComplexityRouterModel.MetadataPath = ResolveMetadataPath(directory) ??
            throw new InvalidDataException("The complexity router metadata file is missing.");
    }

    private static string? ResolveMetadataPath(string directory)
    {
        var canonicalPath = Path.Combine(directory, MetadataFileName);
        if (File.Exists(canonicalPath))
        {
            return canonicalPath;
        }
        var legacyPath = Path.Combine(directory, LegacyMetadataFileName);
        return File.Exists(legacyPath) ? legacyPath : null;
    }

    private string GetUserCacheDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_options.AutoRouting.ComplexityDownload.CacheDirectory))
        {
            return PlatformPath.GetFullPath(_options.AutoRouting.ComplexityDownload.CacheDirectory);
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".copilot-proxy",
            "complexity-router");
    }

    private static bool LooksLikeGitLfsPointer(string path)
    {
        if (new FileInfo(path).Length > 1024)
        {
            return false;
        }
        return File.ReadAllText(path).StartsWith("version https://git-lfs.github.com/spec/v1", StringComparison.Ordinal);
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string NormalizeRepository(string? repository)
    {
        var value = string.IsNullOrWhiteSpace(repository) ? DefaultGitHubRepository : repository.Trim();
        if (value.Contains(' ', StringComparison.Ordinal) || value.Count(character => character == '/') != 1)
        {
            throw new InvalidOperationException("The auto-routing GitHub repository must use owner/repository form.");
        }
        return value;
    }

    private static async Task<IDisposable> AcquireLockAsync(string path, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            }
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private sealed record ComplexityRouterReleaseState(string Repository, string TagName, long AssetId);

    private sealed class GitHubRelease
    {
        [System.Text.Json.Serialization.JsonPropertyName("tag_name")]
        public string TagName { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("assets")]
        public List<GitHubReleaseAsset> Assets { get; set; } = [];
    }

    private sealed class GitHubReleaseAsset
    {
        [System.Text.Json.Serialization.JsonPropertyName("id")]
        public long Id { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("browser_download_url")]
        public Uri BrowserDownloadUrl { get; set; } = null!;
    }
}
