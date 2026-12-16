// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CopilotProxy.Services;

public sealed class ContentRouterModelBundleService
{
    public const string DefaultGitHubRepository = "thgossler/copilot-proxy";
    public const string ReleaseAssetName = "CopilotProxy-Content-Router-Model.zip";
    public const string MetadataFileName = "content-router-metadata.json";
    public const string LegacyMetadataFileName = "router-metadata.json";

    private static readonly HashSet<string> ApprovedDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    };

    private readonly HttpClient _httpClient;
    private readonly ProxyOptions _options;
    private readonly ILogger<ContentRouterModelBundleService> _logger;

    public ContentRouterModelBundleService(
        HttpClient httpClient,
        ProxyOptions options,
        ILogger<ContentRouterModelBundleService> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        var content = _options.AutoRouting.Content;
        if (!content.Enabled && !content.UpdateModel)
        {
            return;
        }

        var existing = ResolveExistingBundle();
        if (existing != null && !content.UpdateModel)
        {
            ApplyPaths(existing);
            _logger.LogInformation("Using content-router model bundle from {Directory}.", existing);
            return;
        }

        if (!content.Download.Enabled)
        {
            if (existing != null)
            {
                ApplyPaths(existing);
            }
            _logger.LogWarning("The content-router model is unavailable and automatic downloads are disabled; content routing will fall through to its component-aware fallback.");
            return;
        }

        try
        {
            var installed = await DownloadLatestAsync(existing, cancellationToken);
            ApplyPaths(installed);
            _logger.LogInformation("Content-router model bundle is ready at {Directory}.", installed);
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
                _logger.LogWarning(exception, "Content-router model update failed; retaining the existing bundle at {Directory}.", existing);
                return;
            }

            _logger.LogError(exception, "The content-router model could not be downloaded; content routing will fall through to its component-aware fallback.");
        }
    }

    internal string? ResolveExistingBundle() => ResolveExistingBundle(AppContext.BaseDirectory);

    internal string? ResolveExistingBundle(string applicationBaseDirectory)
    {
        var paths = _options.AutoRouting.Content.EmbeddingModel;
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(paths.ModelPath) &&
            !string.IsNullOrWhiteSpace(paths.TokenizerPath) &&
            !string.IsNullOrWhiteSpace(paths.MetadataPath))
        {
            candidates.AddRange(
            [
                Path.GetDirectoryName(paths.ModelPath)!,
                Path.GetDirectoryName(paths.TokenizerPath)!,
                Path.GetDirectoryName(paths.MetadataPath)!
            ]);
        }
        candidates.Add(Path.Combine(applicationBaseDirectory, "Models", "ContentRouter"));
        candidates.Add(GetUserCacheDirectory());

        return candidates
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(IsUsableBundle);
    }

    internal static bool IsCompleteBundle(string directory) =>
        IsUsableBundle(directory) && VerifyChecksums(directory, throwOnFailure: false);

    private static bool IsUsableBundle(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return false;
        }
        var required = new[] { "model_quantized.onnx", "vocab.txt", "SHA256SUMS" };
        var metadataPath = ResolveMetadataPath(directory);
        if (metadataPath == null ||
            !required.All(file => File.Exists(Path.Combine(directory, file)) &&
                                  !LooksLikeGitLfsPointer(Path.Combine(directory, file))) ||
            LooksLikeGitLfsPointer(metadataPath))
        {
            return false;
        }
        return VerifyChecksums(directory, throwOnFailure: false);
    }

    private async Task<string> DownloadLatestAsync(string? existingDirectory, CancellationToken cancellationToken)
    {
        var cacheDirectory = GetUserCacheDirectory();
        var stateDirectory = Path.GetDirectoryName(cacheDirectory)!;
        Directory.CreateDirectory(stateDirectory);
        var lockPath = Path.Combine(stateDirectory, "content-router-update.lock");
        using var updateLock = await AcquireLockAsync(lockPath, cancellationToken);

        var current = ResolveExistingBundle();
        if (current != null && current != existingDirectory)
        {
            existingDirectory = current;
        }

        var download = _options.AutoRouting.Content.Download;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(download.Timeout);
        var repository = NormalizeRepository(download.GitHubRepository);
        var release = await GetLatestReleaseAsync(repository, timeout.Token);
        var asset = release.Assets.FirstOrDefault(item =>
            string.Equals(item.Name, ReleaseAssetName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"GitHub release '{release.TagName}' does not contain '{ReleaseAssetName}'.");

        var statePath = Path.Combine(cacheDirectory, "release-state.json");
        if (existingDirectory != null &&
            string.Equals(Path.GetFullPath(existingDirectory), Path.GetFullPath(cacheDirectory), StringComparison.OrdinalIgnoreCase) &&
            File.Exists(statePath))
        {
            await using var stateStream = File.OpenRead(statePath);
            var state = await JsonSerializer.DeserializeAsync<ContentRouterReleaseState>(stateStream, JsonOptions, timeout.Token);
            if (state != null &&
                string.Equals(state.Repository, repository, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(state.TagName, release.TagName, StringComparison.Ordinal) &&
                state.AssetId == asset.Id)
            {
                _logger.LogInformation("Content-router model bundle {TagName} is already current.", release.TagName);
                return existingDirectory;
            }
        }

        var temporaryRoot = Path.Combine(stateDirectory, $"content-router-download-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryRoot);
        try
        {
            var archivePath = Path.Combine(temporaryRoot, ReleaseAssetName);
            await DownloadAsync(asset.BrowserDownloadUrl, archivePath, timeout.Token);
            var extracted = Path.Combine(temporaryRoot, "bundle");
            ExtractBundle(archivePath, extracted);
            VerifyChecksums(extracted, throwOnFailure: true);
            var metadataPath = ResolveMetadataPath(extracted) ??
                throw new InvalidDataException("Downloaded content router metadata is missing.");
            await ValidateMetadataAsync(metadataPath, timeout.Token);
            await File.WriteAllTextAsync(
                Path.Combine(extracted, "release-state.json"),
                JsonSerializer.Serialize(new ContentRouterReleaseState(repository, release.TagName, asset.Id)),
                timeout.Token);
            PromoteAtomically(extracted, cacheDirectory);
            _logger.LogInformation("Updated content-router model bundle to release {TagName}.", release.TagName);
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
                throw new InvalidOperationException($"Content-router download redirected to unapproved URL '{current}'.");
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("CopilotProxy");
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (response.Headers.Location == null)
                {
                    throw new InvalidOperationException("Content-router download returned a redirect without a location.");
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
        throw new InvalidOperationException("Content-router model download exceeded the redirect limit.");
    }

    private static void ExtractBundle(string archivePath, string destination)
    {
        Directory.CreateDirectory(destination);
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "model_quantized.onnx", "vocab.txt", "tokenizer.json", "tokenizer_config.json",
            "special_tokens_map.json", "config.json", "pooling_config.json", "LICENSE",
            MetadataFileName, LegacyMetadataFileName, "SHA256SUMS"
        };
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/', StringComparison.Ordinal)) continue;
            var fileName = Path.GetFileName(entry.FullName);
            if (!allowed.Contains(fileName) || entry.FullName.Contains("..", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Content-router archive contains unapproved entry '{entry.FullName}'.");
            }
            entry.ExtractToFile(Path.Combine(destination, fileName), overwrite: true);
        }
    }

    private static bool VerifyChecksums(string directory, bool throwOnFailure)
    {
        try
        {
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in File.ReadLines(Path.Combine(directory, "SHA256SUMS")))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var separator = line.IndexOf("  ", StringComparison.Ordinal);
                if (separator != 64)
                {
                    throw new InvalidDataException($"Invalid checksum entry '{line}'.");
                }
                var expected = line[..separator].Trim();
                var name = line[(separator + 2)..].Trim();
                if (Path.GetFileName(name) != name || !string.Equals(HashFile(Path.Combine(directory, name)), expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Checksum verification failed for content-router asset '{name}'.");
                }
                listed.Add(name);
            }
            var payload = Directory.EnumerateFiles(directory)
                .Select(Path.GetFileName)
                .Where(name => name != null &&
                    !string.Equals(name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "release-state.json", StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return listed.Count > 0 && payload.SetEquals(listed);
        }
        catch when (!throwOnFailure)
        {
            return false;
        }
    }

    private static async Task ValidateMetadataAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var metadata = await JsonSerializer.DeserializeAsync<ContentRouterMetadata>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("Downloaded content-router metadata is empty.");
        if (!string.Equals(metadata.SourceModel, "sentence-transformers/all-MiniLM-L6-v2", StringComparison.Ordinal) ||
            metadata.EmbeddingDimension <= 0 ||
            !string.Equals(metadata.PoolingMode, "mean_tokens", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Downloaded content-router metadata does not describe the supported embedding model.");
        }
    }

    private static void PromoteAtomically(string extracted, string destination)
    {
        var backup = destination + $".old-{Guid.NewGuid():N}";
        if (Directory.Exists(destination)) Directory.Move(destination, backup);
        try
        {
            Directory.Move(extracted, destination);
        }
        catch
        {
            if (!Directory.Exists(destination) && Directory.Exists(backup)) Directory.Move(backup, destination);
            throw;
        }
        if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
    }

    private void ApplyPaths(string directory)
    {
        _options.AutoRouting.Content.EmbeddingModel.ModelPath = Path.Combine(directory, "model_quantized.onnx");
        _options.AutoRouting.Content.EmbeddingModel.TokenizerPath = Path.Combine(directory, "vocab.txt");
        _options.AutoRouting.Content.EmbeddingModel.MetadataPath = ResolveMetadataPath(directory) ??
            throw new InvalidDataException("The content router metadata file is missing.");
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
        var configuredCache = _options.AutoRouting.Content.Download.CacheDirectory;
        if (!string.IsNullOrWhiteSpace(configuredCache))
        {
            return PlatformPath.GetFullPath(configuredCache);
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot-proxy", "content-router");
    }

    private static bool LooksLikeGitLfsPointer(string path)
    {
        if (new FileInfo(path).Length > 1024) return false;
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
            throw new InvalidOperationException("The content-router GitHub repository must use owner/repository form.");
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

    private sealed record ContentRouterReleaseState(string Repository, string TagName, long AssetId);

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")] public string TagName { get; set; } = string.Empty;
        [JsonPropertyName("assets")] public List<GitHubReleaseAsset> Assets { get; set; } = [];
    }

    private sealed class GitHubReleaseAsset
    {
        [JsonPropertyName("id")] public long Id { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("browser_download_url")] public Uri BrowserDownloadUrl { get; set; } = null!;
    }
}
