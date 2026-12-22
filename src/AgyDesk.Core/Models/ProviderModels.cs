using System.Text.Json.Serialization;

namespace AgyDesk.Core.Models;

// Provider tunggal yang didukung AgyDesk: Google Antigravity CLI (agy acp)
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProviderKind
{
    AntigravityCli
}

// Konfigurasi provider Antigravity CLI beserta daftar model yang di-cache secara lokal
public sealed class ProviderConfig
{
    public string Id { get; set; } = "antigravity-cli";
    public string Name { get; set; } = "Antigravity CLI";
    public ProviderKind Kind { get; set; } = ProviderKind.AntigravityCli;
    public string BaseUrl { get; set; } = "Antigravity CLI (agy acp)";
    public string EncryptedApiKey { get; set; } = string.Empty;
    public string OrganizationId { get; set; } = string.Empty;
    public Dictionary<string, string> CustomHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string DefaultModel { get; set; } = "auto";
    public bool Enabled { get; set; } = true;
    public List<ModelDescriptor> CachedModels { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public bool HasApiKey => !string.IsNullOrWhiteSpace(EncryptedApiKey);
}

// Tingkat kedalaman reasoning/thinking (thought_level pada agy acp)
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ThinkingEffort
{
    Standard,
    Low,
    Medium,
    High,
    ExtraHigh,
    Max
}

// Metadata satu model AI yang diekspos oleh Antigravity CLI (agy acp)
public sealed class ModelDescriptor
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ProviderId { get; set; } = "antigravity-cli";
    public string ProviderName { get; set; } = "Antigravity CLI";
    public ProviderKind ProviderKind { get; set; } = ProviderKind.AntigravityCli;
    public int ContextWindow { get; set; } = 200_000;
    public bool SupportsTools { get; set; } = true;
    public bool SupportsReasoning { get; set; }
    public double InputPricePerMillion { get; set; }
    public double OutputPricePerMillion { get; set; }
    public string Badge { get; set; } = string.Empty;
    public List<ThinkingEffort> SupportedEfforts { get; set; } = [];
    public List<string> SupportedParameters { get; set; } = [];
    public string EffortDetectionNote { get; set; } = string.Empty;
}

// Ringkasan pemakaian token dan estimasi biaya untuk satu request/pesan
public sealed class TokenUsage
{
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public int ReasoningTokens { get; set; }
    public double EstimatedCostUsd { get; set; }

    [JsonIgnore]
    public int TotalTokens => InputTokens + OutputTokens + ReasoningTokens;
}

// Ringkasan akumulasi pemakaian token per model
public sealed class UsageEntry
{
    public string ProviderId { get; set; } = "antigravity-cli";
    public string ProviderName { get; set; } = "Antigravity CLI";
    public string ModelId { get; set; } = string.Empty;
    public int Requests { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public double EstimatedCostUsd { get; set; }
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public long TotalTokens => InputTokens + OutputTokens + ReasoningTokens;
}

public sealed class UsageSummary
{
    public List<UsageEntry> Entries { get; set; } = [];
    public long TotalRequests => Entries.Sum(e => (long)e.Requests);
    public long TotalTokens => Entries.Sum(e => e.TotalTokens);
    public double TotalEstimatedCostUsd => Entries.Sum(e => e.EstimatedCostUsd);
}
