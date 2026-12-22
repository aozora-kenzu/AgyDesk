using AgyDesk.Core.Agy;
using AgyDesk.Core.Models;
using AgyDesk.Core.Storage;

namespace AgyDesk.Core.Providers;

// Router terpusat khusus Google Antigravity CLI (`agy acp`), sinkronisasi model, tes koneksi, dan pencatatan usage lokal
public sealed class ProviderRouter
{
    private readonly AgyCliBinaryService _agyBinary;
    private readonly AgyUsageService _agyUsage;
    private readonly AgyAcpClient _agyAcp;
    private readonly WorkspaceStore _store;
    private readonly AppLogService _log;
    private readonly Lock _usageLock = new();

    public ProviderRouter(
        WorkspaceStore store,
        AppLogService log,
        AgyCliBinaryService agyBinary,
        AgyUsageService agyUsage,
        AgyAcpClient agyAcp)
    {
        _store = store;
        _log = log;
        _agyBinary = agyBinary;
        _agyUsage = agyUsage;
        _agyAcp = agyAcp;
    }

    public async Task<List<ModelDescriptor>> RefreshModelsAsync(
        ProviderConfig provider,
        AppSettings? settings = null,
        string? workspaceDir = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveSettings = settings ?? _store.LoadSettings();
        var models = await _agyAcp.DiscoverModelsAsync(provider, effectiveSettings, workspaceDir, cancellationToken);
        if (models.Count == 0)
        {
            models = AgyAcpClient.GetDefaultAgyModels(provider);
        }

        var detectedTier = _agyAcp.LastDetectedTierName;
        if (!string.IsNullOrWhiteSpace(detectedTier) &&
            effectiveSettings.AgyAuthMode == AgyAuthMode.GoogleAccount &&
            !string.Equals(effectiveSettings.AgyPlanLabel, detectedTier, StringComparison.Ordinal))
        {
            effectiveSettings.AgyPlanLabel = detectedTier;
            var latestSettings = _store.LoadSettings();
            if (latestSettings.AgyAuthMode == AgyAuthMode.GoogleAccount &&
                !string.Equals(latestSettings.AgyPlanLabel, detectedTier, StringComparison.Ordinal))
            {
                latestSettings.AgyPlanLabel = detectedTier;
                _store.SaveSettings(latestSettings);
            }
        }

        provider.CachedModels = models;
        _log.Info("AgyCLI", $"Refreshed {models.Count} models from Antigravity CLI.");
        return models;
    }

    public async Task<(bool Success, string Message)> TestConnectionAsync(
        AppSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveSettings = settings ?? _store.LoadSettings();
        var bin = await _agyBinary.DetectAsync(effectiveSettings.AgyExecutablePath, cancellationToken);
        if (!bin.IsInstalled)
        {
            return (false, bin.DiagnosticMessage);
        }

        if (effectiveSettings.AgyAuthMode == AgyAuthMode.GeminiApiKey)
        {
            if (!effectiveSettings.HasGeminiApiKey)
            {
                return (false, "Gemini API Key mode is selected, but no API key is configured. Paste your Gemini API key and click Save.");
            }

            try
            {
                var probeProvider = new ProviderConfig { Id = "antigravity-cli", Name = "Antigravity CLI", Kind = ProviderKind.AntigravityCli };
                var models = await _agyAcp.DiscoverModelsAsync(probeProvider, effectiveSettings, null, cancellationToken, allowCliFallback: false);
                var msgApi = $"Antigravity CLI {bin.Version} ready · Gemini API Key ({models.Count} models available).";
                _log.Info("AgyCLI", $"Connection test: {msgApi}");
                return (true, msgApi);
            }
            catch (Exception ex)
            {
                _log.Warn("AgyCLI", $"Gemini API Key connection test failed: {ex.Message}");
                return (false, $"Gemini API Key handshake failed: {ex.Message}");
            }
        }

        var auth = await _agyBinary.CheckAuthStatusAsync(effectiveSettings.AgyExecutablePath, cancellationToken);
        if (!auth.IsAuthenticated)
        {
            return (false, $"Antigravity CLI {bin.Version} detected ({bin.SourceLabel}), but not signed in yet. Click Sign In with Google.");
        }

        var quota = await _agyUsage.TryFetchRealtimeQuotaAsync(effectiveSettings.AgyExecutablePath, cancellationToken);
        var msg = quota is not null && quota.HasQuota
            ? $"Antigravity CLI {bin.Version} ready · {auth.AccountLabel} · {quota.PrimarySummary}"
            : $"Antigravity CLI {bin.Version} ready · Signed in ({auth.AccountLabel}).";

        _log.Info("AgyCLI", $"Connection test: {msg}");
        return (true, msg);
    }

    public static double EstimateCost(ModelDescriptor? model, TokenUsage usage)
    {
        if (model is null || usage.TotalTokens == 0)
        {
            return 0;
        }

        var inCost = (usage.InputTokens / 1_000_000.0) * model.InputPricePerMillion;
        var outCost = ((usage.OutputTokens + usage.ReasoningTokens) / 1_000_000.0) * model.OutputPricePerMillion;
        return Math.Round(inCost + outCost, 6);
    }

    public void RecordUsage(ProviderConfig provider, ModelDescriptor? model, string modelId, TokenUsage usage)
    {
        if (usage.TotalTokens == 0)
        {
            return;
        }

        usage.EstimatedCostUsd = EstimateCost(model, usage);
        lock (_usageLock)
        {
            var summary = _store.LoadUsage();
            var existing = summary.Entries.FirstOrDefault(e =>
                e.ProviderId == provider.Id &&
                e.ModelId.Equals(modelId, StringComparison.OrdinalIgnoreCase));

            if (existing is null)
            {
                existing = new UsageEntry
                {
                    ProviderId = provider.Id,
                    ProviderName = provider.Name,
                    ModelId = modelId
                };
                summary.Entries.Add(existing);
            }

            existing.Requests++;
            existing.InputTokens += usage.InputTokens;
            existing.OutputTokens += usage.OutputTokens;
            existing.ReasoningTokens += usage.ReasoningTokens;
            existing.EstimatedCostUsd += usage.EstimatedCostUsd;
            existing.LastUsedAt = DateTimeOffset.UtcNow;

            _store.SaveUsage(summary);
        }
    }
}
