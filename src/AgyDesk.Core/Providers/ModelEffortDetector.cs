using AgyDesk.Core.Models;

namespace AgyDesk.Core.Providers;

// Deteksi otomatis level Thinking Effort (thought_level pada agy acp) berdasarkan metadata ACP dan pola ID model
public static class ModelEffortDetector
{
    public static string GetDisplayLabel(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Low => "Low",
        ThinkingEffort.Medium => "Medium",
        ThinkingEffort.High => "High",
        ThinkingEffort.ExtraHigh => "Extra High",
        ThinkingEffort.Max => "Max",
        _ => "Standard"
    };

    public static string GetSubtitle(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Low => "Faster responses, light reasoning",
        ThinkingEffort.Medium => "Balanced speed and depth",
        ThinkingEffort.High => "Deep reasoning for complex tasks",
        ThinkingEffort.ExtraHigh => "Extended reasoning budget",
        ThinkingEffort.Max => "Maximum thinking depth",
        _ => "Default model behavior"
    };

    public static void Apply(ModelDescriptor model)
    {
        var id = (model.Id ?? string.Empty).ToLowerInvariant();

        // Prioritas 1: opsi thought_level yang sudah terisi dari handshake `agy acp`
        if (model.SupportedParameters.Any(p => p.Equals("thought_level", StringComparison.OrdinalIgnoreCase)) &&
            model.SupportedEfforts.Count > 0)
        {
            model.SupportsReasoning = model.SupportedEfforts.Any(e => e != ThinkingEffort.Standard);
            return;
        }

        if (string.IsNullOrWhiteSpace(id) || id.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            SetStandard(model, "Auto mode — Antigravity CLI selects the best available model for your account.");
            return;
        }

        if (id.Contains("orchestrator", StringComparison.OrdinalIgnoreCase))
        {
            SetStandard(model, "Orchestrator automatically manages its own thinking budget (no separate thought_level option in agy acp).");
            return;
        }

        if (ContainsAny(id, "gemini-2.5", "gemini-3", "gemini-4", "claude-sonnet-4", "claude-opus-4", "claude-4", "claude-5", "gpt-5", "o3", "o4", "thinking", "reason"))
        {
            model.SupportsReasoning = true;
            model.SupportedEfforts =
            [
                ThinkingEffort.Standard,
                ThinkingEffort.Low,
                ThinkingEffort.Medium,
                ThinkingEffort.High,
                ThinkingEffort.ExtraHigh,
                ThinkingEffort.Max
            ];
            model.EffortDetectionNote = "Supports Antigravity CLI thought_level (Low / Medium / High / Extra / Max).";
            return;
        }

        SetStandard(model, "Standard model (single default mode).");
    }

    public static ThinkingEffort ResolveEffort(ModelDescriptor model, ThinkingEffort preferred)
    {
        if (model.SupportedEfforts.Count == 0)
        {
            Apply(model);
        }

        if (model.SupportedEfforts.Contains(preferred))
        {
            return preferred;
        }

        if (model.SupportedEfforts.Contains(ThinkingEffort.Medium))
        {
            return ThinkingEffort.Medium;
        }

        return model.SupportedEfforts[0];
    }

    private static void SetStandard(ModelDescriptor model, string note)
    {
        model.SupportsReasoning = false;
        model.SupportedEfforts = [ThinkingEffort.Standard];
        model.EffortDetectionNote = note;
    }

    private static bool ContainsAny(string text, params string[] terms)
        => terms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
}
