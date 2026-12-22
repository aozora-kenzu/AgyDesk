using AgyDesk.Core.Agy;
using AgyDesk.Core.Models;
using AgyDesk.Core.Providers;
using AgyDesk.Core.Storage;

namespace AgyDesk.Core.Agent;

public enum ToolApprovalDecision
{
    Approve,
    ApproveSession,
    Deny
}

public sealed class ToolApprovalRequest
{
    public string ToolName { get; set; } = string.Empty;
    public string ArgumentsPreview { get; set; } = string.Empty;
    public ToolRiskLevel RiskLevel { get; set; }
}

public sealed class AgentRunContext
{
    public required ProviderConfig Provider { get; set; }
    public required string ModelId { get; set; }
    public ModelDescriptor? ModelDescriptor { get; set; }
    public ThinkingEffort ThinkingEffort { get; set; } = ThinkingEffort.Standard;
    public WorkspaceMode WorkspaceMode { get; set; } = WorkspaceMode.Agent;
    public required List<ChatMessage> History { get; set; }
    public string WorkspaceRoot { get; set; } = string.Empty;
    public string DataDirectory { get; set; } = string.Empty;
    public HostMode HostMode { get; set; } = HostMode.Local;
    public SshHostConfig? SshHost { get; set; }
    public PermissionMode PermissionMode { get; set; } = PermissionMode.RequestReview;
    public List<McpPluginConfig> EnabledPlugins { get; set; } = [];
    public string SystemPromptOverride { get; set; } = string.Empty;
    public int MaxSteps { get; set; } = 15;
    public HashSet<string> SessionApprovedTools { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Action<string>? OnTextDelta { get; set; }
    public Action<string>? OnReasoningDelta { get; set; }
    public Action<AgentStepItem>? OnStepUpdated { get; set; }
    public Action<FileDiffRecord>? OnDiffRecorded { get; set; }
    public Func<ToolApprovalRequest, CancellationToken, Task<ToolApprovalDecision>>? OnApprovalRequested { get; set; }
}

// Orkestrator eksekusi turn percakapan khusus Google Antigravity CLI (`agy acp`)
public sealed class AgentOrchestrator
{
    private readonly ProviderRouter _router;
    private readonly WorkspaceStore _store;
    private readonly AppLogService _log;
    private readonly AgyAcpClient _agyAcp;

    public AgentOrchestrator(
        ProviderRouter router,
        WorkspaceStore store,
        AppLogService log,
        AgyAcpClient agyAcp)
    {
        _router = router;
        _store = store;
        _log = log;
        _agyAcp = agyAcp;
    }

    public async Task<ChatMessage> RunTurnAsync(AgentRunContext ctx, CancellationToken cancellationToken = default)
    {
        var settings = _store.LoadSettings();
        _log.Info("Agent", $"Running Antigravity CLI turn (model={ctx.ModelId}, effort={ctx.ThinkingEffort}, mode={ctx.WorkspaceMode}, perm={ctx.PermissionMode})");
        var msg = await _agyAcp.RunTurnAsync(ctx, settings, cancellationToken);

        // Catat estimasi pemakaian token lokal untuk tab Usage berdasarkan panjang teks prompt & balasan
        var inputEst = ctx.History.Sum(m => TokenCounterService.CountTokens(m.Content));
        var outputEst = TokenCounterService.CountTokens(msg.Content);
        var reasoningEst = TokenCounterService.CountTokens(msg.ReasoningContent);
        var usage = new TokenUsage
        {
            InputTokens = inputEst,
            OutputTokens = outputEst,
            ReasoningTokens = reasoningEst
        };

        if (usage.TotalTokens > 0)
        {
            msg.Usage = usage;
            _router.RecordUsage(ctx.Provider, ctx.ModelDescriptor, ctx.ModelId, usage);
        }

        return msg;
    }
}
