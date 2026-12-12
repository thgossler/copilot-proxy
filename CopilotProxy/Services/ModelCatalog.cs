// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using Microsoft.Copilot.Rpc;

namespace CopilotProxy.Services;

public sealed class ModelCatalog
{
    private readonly ICopilotBackend _backend;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private IReadOnlyList<Model> _models = Array.Empty<Model>();
    private DateTimeOffset _lastRefresh = DateTimeOffset.MinValue;

    public ModelCatalog(ICopilotBackend backend)
    {
        _backend = backend;
    }

    public async Task<IReadOnlyList<Model>> GetModelsAsync(CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow - _lastRefresh > TimeSpan.FromSeconds(30) || _models.Count == 0)
        {
            await _refreshLock.WaitAsync(cancellationToken);
            try
            {
                if (DateTimeOffset.UtcNow - _lastRefresh > TimeSpan.FromSeconds(30) || _models.Count == 0)
                {
                    _models = await _backend.ListModelsAsync(cancellationToken);
                    _lastRefresh = DateTimeOffset.UtcNow;
                }
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        return _models;
    }

    public void SetDefaultModel(string? model)
    {
        if (!string.IsNullOrWhiteSpace(model))
        {
            _backend.DefaultModel = model;
        }
    }

    public async Task<Model?> FindModelAsync(string? model, CancellationToken cancellationToken)
    {
        var models = await GetModelsAsync(cancellationToken);
        if (models.Count == 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            var defaultModel = _backend.DefaultModel;
            if (!string.IsNullOrWhiteSpace(defaultModel))
            {
                var defaultMatch = FindByIdOrName(models, defaultModel);
                if (defaultMatch != null)
                {
                    return defaultMatch;
                }
            }

            return models.First();
        }

        return FindByIdOrName(models, model);
    }

    private static Model? FindByIdOrName(IReadOnlyList<Model> models, string model)
    {
        return models.FirstOrDefault(m =>
            string.Equals(m.Id, model, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase));
    }
}
