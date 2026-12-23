using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AgyDesk.Core.Agent;
using AgyDesk.Core.Agy;
using AgyDesk.Core.Git;
using AgyDesk.Core.Mcp;
using AgyDesk.Core.Models;
using AgyDesk.Core.Providers;
using AgyDesk.Core.Security;
using AgyDesk.Core.Storage;
using AgyDesk.Core.SystemServices;

namespace AgyDesk.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly WorkspaceStore _store;
    private readonly AppLogService _log;
    private readonly ProviderRouter _router;
    private readonly AgentOrchestrator _orchestrator;
    private readonly GitService _git;
    private readonly McpClientService _mcp;
    private readonly GitHubUpdateService _updater;
    private readonly WindowStateService _windowStateService;
    private readonly AgyCliBinaryService? _agyBinary;
    private readonly AgyUsageService? _agyUsage;
    private DateTimeOffset _lastQuotaRefresh = DateTimeOffset.MinValue;

    private AppSettings _settings;
    private List<ProviderConfig> _providers;
    private List<ProjectItem> _projects;
    private List<SshHostConfig> _sshHosts;
    private List<ConversationRecord> _conversations;
    private List<AutomationTask> _automations;
    private List<McpPluginConfig> _plugins;
    private ConversationRecord _activeConversation;
    private CancellationTokenSource? _generationCts;

    private readonly List<string> _navBackStack = [];
    private readonly List<string> _navForwardStack = [];
    private readonly HashSet<string> _sessionApprovedTools = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _automationsLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private Action<AppLogEntry>? _logAddedHandler;
    private int _disposed;
    private bool _isApplyingSettings;
    private int _gitRefreshVersion;
    private int _loadedMessageStartIndex;
    private int _earlierLoadVersion;

    public WorkspaceStore Store => _store;
    public WindowStateService WindowStateService => _windowStateService;
    public AppSettings CurrentSettings => _settings;
    public Action<string, string, DesktopNotificationKind, bool>? DesktopNotificationRequested { get; set; }
    public event Action<bool>? ScrollToBottomRequested;
    public event Action? TurnCompletedTrimRequested;
    public string AppVersion => GitHubUpdateService.CurrentVersion;
    public string AppFolder => _store.Paths.AppDirectory;
    public string DataFolder => _store.Paths.DataDirectory;

    // Navigation & Layout state
    [ObservableProperty] private string _activeView = "Chat"; // Chat | Automations | Plugins
    [ObservableProperty] private bool _isSidebarVisible = true;
    [ObservableProperty] private double _sidebarWidth = 260;
    [ObservableProperty] private bool _isProjectsSectionExpanded;
    [ObservableProperty] private bool _isLocalProjectsExpanded;
    [ObservableProperty] private bool _isSshProjectsExpanded;
    [ObservableProperty] private bool _isConversationsSectionExpanded;
    [ObservableProperty] private bool _isRightPanelVisible;
    [ObservableProperty] private double _rightPanelWidth = 420;
    [ObservableProperty] private string _rightPanelTab = "Diff"; // Diff | Logs
    [ObservableProperty] private bool _isSettingsOpen;
    [ObservableProperty] private string _settingsTab = "Providers"; // Providers | Ssh | Agent | General | Usage
    [ObservableProperty] private bool _isAboutOpen;
    [ObservableProperty] private bool _isSearchOpen;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private bool _isConfirmOpen;
    [ObservableProperty] private string _confirmTitle = string.Empty;
    [ObservableProperty] private string _confirmMessage = string.Empty;
    private Action? _confirmAction;

    [ObservableProperty] private bool _isRenameModalOpen;
    [ObservableProperty] private string _renameConversationTitle = string.Empty;
    [ObservableProperty] private bool _isLoadingEarlierMessages;
    private ConversationRecord? _renameTarget;

    // Rewind / Undo modal state (/rewind, /undo, atau Esc×2)
    [ObservableProperty] private bool _isRewindModalOpen;
    [ObservableProperty] private bool _rewindRestoreFiles = true;
    [ObservableProperty] private RewindCheckpointViewModel? _selectedRewindCheckpoint;
    public ObservableCollection<RewindCheckpointViewModel> RewindCheckpoints { get; } = [];
    public bool SelectedRewindHasRevertibleFiles => SelectedRewindCheckpoint is { RevertibleFileCount: > 0 };
    public bool CanConfirmRewind => SelectedRewindCheckpoint is not null && !IsGenerating && !_isTurnActive;
    public string RewindRestoreFilesLabel => SelectedRewindCheckpoint is { RevertibleFileCount: > 0 } cp
        ? $"Also restore {cp.RevertibleFileCount} modified workspace {(cp.RevertibleFileCount == 1 ? "file" : "files")}" +
          (cp.BinaryFileCount > 0 ? $" ({cp.BinaryFileCount} binary skipped)" : string.Empty)
        : "No text file modifications recorded after this turn";

    partial void OnSelectedRewindCheckpointChanged(RewindCheckpointViewModel? value)
    {
        foreach (var cp in RewindCheckpoints)
        {
            cp.IsSelected = ReferenceEquals(cp, value);
        }
        OnPropertyChanged(nameof(SelectedRewindHasRevertibleFiles));
        OnPropertyChanged(nameof(CanConfirmRewind));
        OnPropertyChanged(nameof(RewindRestoreFilesLabel));
    }

    // Image lightbox preview modal state
    [ObservableProperty] private bool _isImagePreviewOpen;
    [ObservableProperty] private Bitmap? _previewImageBitmap;
    [ObservableProperty] private string _previewImageTitle = string.Empty;
    [ObservableProperty] private string _previewImageSubtitle = string.Empty;

    // Settings observable fields
    [ObservableProperty] private string _displayName = "AKZ";
    [ObservableProperty] private string _preferredIdeCommand = "zed";
    [ObservableProperty] private string _agyExecutablePath = string.Empty;
    [ObservableProperty] private AgyAuthMode _agyAuthMode = AgyAuthMode.GoogleAccount;
    [ObservableProperty] private string _geminiApiKeyInput = string.Empty;
    [ObservableProperty] private string _geminiBaseUrl = string.Empty;
    [ObservableProperty] private bool _hasSavedGeminiApiKey;
    [ObservableProperty] private bool _agyUseSandbox;
    [ObservableProperty] private bool _agyDisableTelemetry;
    [ObservableProperty] private bool _forceSmoothAnimations = true;
    [ObservableProperty] private bool _reducedMotion;
    [ObservableProperty] private bool _autoCheckUpdates = true;
    [ObservableProperty] private bool _enableDesktopNotifications = true;
    [ObservableProperty] private bool _enableNotificationSound = true;
    [ObservableProperty] private bool _notifyOnlyWhenUnfocused;
    [ObservableProperty] private int _maxAgentSteps = 15;
    [ObservableProperty] private string _systemPromptOverride = string.Empty;

    // Active conversation / composer state
    [ObservableProperty] private string _promptText = string.Empty;
    [ObservableProperty] private bool _isGenerating;
    [ObservableProperty] private bool _isStopping;
    private bool _isTurnActive;
    [ObservableProperty] private HostMode _selectedHostMode = HostMode.Local;
    [ObservableProperty] private SshHostConfig? _selectedSshHost;
    [ObservableProperty] private ProjectItem? _selectedProject;
    [ObservableProperty] private string _activeBranchDisplay = "Local Checkout";
    [ObservableProperty] private bool _isActiveProjectGitRepo;
    [ObservableProperty] private ProviderConfig? _selectedProvider;
    [ObservableProperty] private ModelDescriptor? _selectedModel;
    [ObservableProperty] private ThinkingEffort _selectedThinkingEffort = ThinkingEffort.Medium;
    [ObservableProperty] private ModelListItemViewModel? _hoveredModelForEffort;
    [ObservableProperty] private WorkspaceMode _selectedWorkspaceMode = WorkspaceMode.Agent;
    [ObservableProperty] private PermissionMode _selectedPermissionMode = PermissionMode.RequestReview;
    [ObservableProperty] private double _contextUsageRatio;
    [ObservableProperty] private string _contextUsageTooltip = "Context: 0 / 128,000 tokens";
    [ObservableProperty] private PendingApprovalViewModel? _pendingApproval;

    // Autocomplete state
    [ObservableProperty] private bool _isAutocompleteOpen;
    [ObservableProperty] private string _autocompleteMode = string.Empty;

    // Model search state (popover)
    [ObservableProperty] private string _modelSearchQuery = string.Empty;
    [ObservableProperty] private bool _isModelSearchOpen = true;

    // Diff Review state
    private int _diffHighlightVersion;
    [ObservableProperty] private FileDiffRecord? _selectedDiffFile;
    public ObservableCollection<FileDiffRecord> SessionDiffFiles { get; } = [];
    public ObservableCollection<DiffLineViewModel> SelectedDiffLines { get; } = [];

    // Update state (About modal)
    [ObservableProperty] private string _updateStatusText = "Not checked yet";
    [ObservableProperty] private bool _isCheckingUpdate;
    [ObservableProperty] private bool _isUpdateAvailable;
    [ObservableProperty] private string _latestVersionText = GitHubUpdateService.CurrentVersion;
    [ObservableProperty] private bool _isInstallingUpdate;
    private UpdateInfo? _lastUpdateInfo;

    // Google Antigravity CLI (agy) Portable/System Status, Auth & Live Quota (%) state
    [ObservableProperty] private bool _hasCheckedAgyStatus;
    [ObservableProperty] private string _agyCliStatusText = "Checking Antigravity CLI (agy)...";
    [ObservableProperty] private string _agyCliDetectedPath = string.Empty;
    [ObservableProperty] private string _agyCliSourceLabel = string.Empty;
    [ObservableProperty] private bool _isAgyCliInstalled;
    [ObservableProperty] private bool _isAgyPortableInstalled;
    [ObservableProperty] private string _agyLatestVersion = string.Empty;
    [ObservableProperty] private bool _isAgyUpdateAvailable;
    [ObservableProperty] private bool _isAgyInPath;
    [ObservableProperty] private bool _isAddingAgyToPath;
    [ObservableProperty] private bool _isInstallingAgyCli;
    [ObservableProperty] private string _agyInstallProgressText = string.Empty;
    [ObservableProperty] private bool _isAgyAuthenticated;
    [ObservableProperty] private bool _isSigningInAgy;
    [ObservableProperty] private string _agyAuthStatusText = "Not checked yet";
    [ObservableProperty] private bool _isAgySetupBannerDismissed;
    [ObservableProperty] private bool _isSyncingAgyModels;
    [ObservableProperty] private bool _isTestingAgyConnection;
    [ObservableProperty] private string _agyTestStatusText = string.Empty;
    [ObservableProperty] private bool _hasAgyQuota;
    [ObservableProperty] private string _agyPlanLabel = "Antigravity CLI";
    [ObservableProperty] private string _agyQuotaSummary = "Sign in to Antigravity CLI to view live quota";
    [ObservableProperty] private string _agyQuotaPercentText = "-";
    [ObservableProperty] private double _agyQuotaProgressValue;
    [ObservableProperty] private double _agyQuotaRatio;
    [ObservableProperty] private string _agyQuotaDetail = string.Empty;
    [ObservableProperty] private string _agyResetLabel = string.Empty;
    [ObservableProperty] private string _agyQuotaSource = string.Empty;
    [ObservableProperty] private bool _isRefreshingAgyQuota;
    [ObservableProperty] private ModelListItemViewModel? _hoveredOrchestratorItem;
    public ObservableCollection<AgyQuotaBucket> AgyQuotaBuckets { get; } = [];
    public ObservableCollection<AgyQuotaGroupViewModel> AgyQuotaGroups { get; } = [];

    // Usage summary
    [ObservableProperty] private long _totalUsageRequests;
    [ObservableProperty] private long _totalUsageTokens;
    [ObservableProperty] private string _totalUsageCostText = "$0.0000";
    public ObservableCollection<UsageEntry> UsageEntries { get; } = [];

    // SSH editor form
    [ObservableProperty] private string _newSshName = string.Empty;
    [ObservableProperty] private string _newSshHost = string.Empty;
    [ObservableProperty] private int _newSshPort = 22;
    [ObservableProperty] private string _newSshUser = string.Empty;
    [ObservableProperty] private string _newSshKeyFile = string.Empty;
    [ObservableProperty] private string _newSshRemotePath = "~";

    // Automation editor form
    [ObservableProperty] private string _autoName = string.Empty;
    [ObservableProperty] private int _autoIntervalMinutes = 60;
    [ObservableProperty] private string _autoCronExpression = string.Empty;
    [ObservableProperty] private string _autoPrompt = string.Empty;
    [ObservableProperty] private AutomationTask? _selectedAutomation;

    // Plugin (MCP) editor form
    [ObservableProperty] private string _pluginName = string.Empty;
    [ObservableProperty] private string _pluginDesc = string.Empty;
    [ObservableProperty] private McpTransport _pluginTransport = McpTransport.Stdio;
    [ObservableProperty] private string _pluginCommand = string.Empty;
    [ObservableProperty] private string _pluginArgs = string.Empty;
    [ObservableProperty] private string _pluginUrl = string.Empty;
    [ObservableProperty] private McpPluginConfig? _selectedPlugin;

    // Observable collections
    public ObservableCollection<ProjectGroupViewModel> ProjectGroups { get; } = [];
    public ObservableCollection<ProjectGroupViewModel> LocalProjectGroups { get; } = [];
    public ObservableCollection<ProjectGroupViewModel> SshProjectGroups { get; } = [];
    public ObservableCollection<ConversationListItemViewModel> UnassignedConversations { get; } = [];
    public ObservableCollection<ConversationListItemViewModel> SearchResults { get; } = [];
    public ObservableCollection<ChatMessageViewModel> Messages { get; } = [];
    public ObservableCollection<AttachmentViewModel> Attachments { get; } = [];
    public ObservableCollection<AutocompleteSuggestion> AutocompleteSuggestions { get; } = [];
    public ObservableCollection<ProviderEditorViewModel> ProviderEditors { get; } = [];
    public ObservableCollection<ModelDescriptor> AvailableModels { get; } = [];
    public ObservableCollection<ModelDescriptor> FilteredModels { get; } = [];
    public ObservableCollection<ProviderModelGroupViewModel> ModelGroups { get; } = [];
    public ObservableCollection<ModelListItemViewModel> FlatModelItems { get; } = [];
    public ObservableCollection<ModelListItemViewModel> HoveredOrchestratorModels { get; } = [];
    public ObservableCollection<EffortOptionViewModel> HoveredEffortOptions { get; } = [];
    public ObservableCollection<ProviderUsageHoverItem> HoverUsageItems { get; } = [];
    public ObservableCollection<ProjectItem> ProjectsList { get; } = [];
    public ObservableCollection<SshHostConfig> SshHostsList { get; } = [];
    public ObservableCollection<string> GitBranches { get; } = [];
    public ObservableCollection<AutomationTask> AutomationsList { get; } = [];
    public ObservableCollection<McpPluginConfig> PluginsList { get; } = [];
    public ObservableCollection<AppLogEntry> LiveLogs { get; } = [];
    public ObservableCollection<ToastItem> Toasts { get; } = [];

    // Computed properties
    public bool IsChatView => ActiveView == "Chat";
    public bool IsAutomationsView => ActiveView == "Automations";
    public bool IsPluginsView => ActiveView == "Plugins";
    public bool HasProjects => ProjectGroups.Count > 0;
    public bool HasLocalProjects => LocalProjectGroups.Count > 0;
    public bool HasSshProjects => SshProjectGroups.Count > 0;
    public int LocalProjectsCount => LocalProjectGroups.Count;
    public int SshProjectsCount => SshProjectGroups.Count;
    public bool HasUnassignedConversations => UnassignedConversations.Count > 0;
    public string ProjectsChevronIcon => IsProjectsSectionExpanded ? "chevron-down" : "chevron-right";
    public string LocalProjectsChevronIcon => IsLocalProjectsExpanded ? "chevron-down" : "chevron-right";
    public string SshProjectsChevronIcon => IsSshProjectsExpanded ? "chevron-down" : "chevron-right";
    public string ConversationsChevronIcon => IsConversationsSectionExpanded ? "chevron-down" : "chevron-right";

    partial void OnIsProjectsSectionExpandedChanged(bool value) => OnPropertyChanged(nameof(ProjectsChevronIcon));
    partial void OnIsLocalProjectsExpandedChanged(bool value) => OnPropertyChanged(nameof(LocalProjectsChevronIcon));
    partial void OnIsSshProjectsExpandedChanged(bool value) => OnPropertyChanged(nameof(SshProjectsChevronIcon));
    partial void OnIsConversationsSectionExpandedChanged(bool value) => OnPropertyChanged(nameof(ConversationsChevronIcon));

    [RelayCommand]
    private void ToggleLocalProjectsSection() => IsLocalProjectsExpanded = !IsLocalProjectsExpanded;

    [RelayCommand]
    private void ToggleSshProjectsSection() => IsSshProjectsExpanded = !IsSshProjectsExpanded;
    public bool IsDiffTab => RightPanelTab == "Diff";
    public bool IsLogsTab => RightPanelTab == "Logs";
    public bool HasSessionDiffs => SessionDiffFiles.Count > 0;
    public IBrush DiffTabForeground => IsDiffTab ? SolidColorBrush.Parse("#f3f4f6") : SolidColorBrush.Parse("#9a9aa6");
    public IBrush LogsTabForeground => IsLogsTab ? SolidColorBrush.Parse("#f3f4f6") : SolidColorBrush.Parse("#9a9aa6");
    public IBrush DiffTabBackground => IsDiffTab ? SolidColorBrush.Parse("#1c1c24") : Brushes.Transparent;
    public IBrush LogsTabBackground => IsLogsTab ? SolidColorBrush.Parse("#1c1c24") : Brushes.Transparent;
    public bool ShowEmptyState => Messages.Count == 0 && (_activeConversation?.Messages.Count ?? 0) == 0;
    public int EarlierMessagesCount => Math.Max(0, _loadedMessageStartIndex);
    public bool HasEarlierMessages => _loadedMessageStartIndex > 0;
    public bool ShowEarlierMessagesHeader => IsLoadingEarlierMessages || HasEarlierMessages;
    public string EarlierMessagesButtonText => EarlierMessagesCount == 1
        ? "Load 1 earlier message"
        : $"Load earlier messages ({EarlierMessagesCount} more)";

    partial void OnIsLoadingEarlierMessagesChanged(bool value)
        => OnPropertyChanged(nameof(ShowEarlierMessagesHeader));

    private void NotifyMessageWindowChanged()
    {
        OnPropertyChanged(nameof(EarlierMessagesCount));
        OnPropertyChanged(nameof(HasEarlierMessages));
        OnPropertyChanged(nameof(ShowEarlierMessagesHeader));
        OnPropertyChanged(nameof(EarlierMessagesButtonText));
    }
    public bool HasActiveProject => SelectedProject is not null;
    public bool HasPendingApproval => PendingApproval is not null;
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasModelSearchQuery => !string.IsNullOrWhiteSpace(ModelSearchQuery);
    public string ModelFilterSummary => $"{FilteredModels.Count} / {AvailableModels.Count}";
    public bool CanGoBack => _navBackStack.Count > 0;
    public bool CanGoForward => _navForwardStack.Count > 0;
    public string GreetingText => Messages.Count == 0 ? $"Hey {DisplayName}, what should we build today?" : $"Good to see you, {DisplayName}. What's next?";
    public string HostPillText => SelectedHostMode == HostMode.Ssh && SelectedSshHost is not null ? SelectedSshHost.Name : "This computer";
    public string ProjectPillText => SelectedProject?.Name ?? "No Project";
    public string ActiveModelLabel
    {
        get
        {
            if (SelectedModel is null) return "Auto";
            var effortLabel = SelectedThinkingEffort == ThinkingEffort.Standard
                ? string.Empty
                : ModelEffortDetector.GetDisplayLabel(SelectedThinkingEffort);

            if (IsOrchestratorModel(SelectedModel))
            {
                var subName = FormatOrchestratorSubModelName(SelectedModel);
                return string.IsNullOrWhiteSpace(effortLabel)
                    ? $"Orchestrator {subName}"
                    : $"Orchestrator {subName} {effortLabel}";
            }

            return string.IsNullOrWhiteSpace(effortLabel)
                ? SelectedModel.DisplayName
                : $"{SelectedModel.DisplayName} {effortLabel}";
        }
    }
    public string ActiveModelIconName
    {
        get
        {
            if (SelectedModel is null || AgyAcpClient.IsAutoModel(SelectedModel.Id)) return "gemini";
            var probe = $"{SelectedModel.Id} {SelectedModel.DisplayName}".ToLowerInvariant();
            if (probe.Contains("claude")) return "claude";
            if (probe.Contains("gemini") || probe.Contains("neon") || probe.Contains("carbon") || probe.Contains("helium") || probe.Contains("hydrogen"))
            {
                return "gemini";
            }
            return "sparkles";
        }
    }
    public IBrush ActiveModelIconBrush
    {
        get
        {
            var icon = ActiveModelIconName;
            return icon switch
            {
                "claude" => SolidColorBrush.Parse("#D97757"),
                "gemini" => SolidColorBrush.Parse("#3689FF"),
                _ => SolidColorBrush.Parse("#a78bfa")
            };
        }
    }
    public bool IsGoogleAccountAuthMode => AgyAuthMode == AgyAuthMode.GoogleAccount;
    public bool IsGeminiApiKeyAuthMode => AgyAuthMode == AgyAuthMode.GeminiApiKey;
    public bool IsAgyReadyForChat => IsGeminiApiKeyAuthMode ? HasSavedGeminiApiKey : IsAgyAuthenticated;
    public string GeminiApiKeyPlaceholder => HasSavedGeminiApiKey
        ? "Saved (encrypted with DPAPI) — enter new key to replace"
        : "Paste Gemini API key (AIzaSy...)";
    public IBrush AgyGoogleAuthTabBackground => IsGoogleAccountAuthMode ? SolidColorBrush.Parse("#222638") : Brushes.Transparent;
    public IBrush AgyApiKeyAuthTabBackground => IsGeminiApiKeyAuthMode ? SolidColorBrush.Parse("#222638") : Brushes.Transparent;
    public IBrush AgyGoogleAuthTabForeground => IsGoogleAccountAuthMode ? SolidColorBrush.Parse("#f3f4f6") : SolidColorBrush.Parse("#9a9aa6");
    public IBrush AgyApiKeyAuthTabForeground => IsGeminiApiKeyAuthMode ? SolidColorBrush.Parse("#f3f4f6") : SolidColorBrush.Parse("#9a9aa6");

    public bool ShowAgyInstallBanner => HasCheckedAgyStatus && !IsAgyCliInstalled && !IsAgySetupBannerDismissed;
    public bool ShowAgySignInBanner => HasCheckedAgyStatus && IsAgyCliInstalled && !IsAgyReadyForChat && !IsAgySetupBannerDismissed;
    public bool ShowAgySetupBanner => ShowAgyInstallBanner || ShowAgySignInBanner;
    public bool CanInstallAgyCli => !IsInstallingAgyCli && !IsAgyPortableInstalled;
    public bool CanUpdateAgyCli => !IsInstallingAgyCli && IsAgyPortableInstalled && IsAgyUpdateAvailable;
    public bool CanAddAgyToPath => !IsInstallingAgyCli && !IsAddingAgyToPath && IsAgyCliInstalled && !IsAgyInPath;
    public bool HasAgyQuotaBuckets => AgyQuotaBuckets.Count > 0;
    public bool HasAgyQuotaGroups => AgyQuotaGroups.Count > 0;
    public IBrush AgyCliStatusBrush => SolidColorBrush.Parse(IsAgyCliInstalled ? "#34d399" : "#fbbf24");
    public IBrush AgyAuthStatusBrush => SolidColorBrush.Parse(IsAgyReadyForChat ? "#34d399" : "#fbbf24");
    public string CachedAgyModelCountText => $"{AvailableModels.Count} cached {(AvailableModels.Count == 1 ? "model" : "models")}";

    partial void OnAgyAuthModeChanged(AgyAuthMode value)
    {
        OnPropertyChanged(nameof(IsGoogleAccountAuthMode));
        OnPropertyChanged(nameof(IsGeminiApiKeyAuthMode));
        OnPropertyChanged(nameof(IsAgyReadyForChat));
        OnPropertyChanged(nameof(AgyAuthStatusBrush));
        OnPropertyChanged(nameof(AgyGoogleAuthTabBackground));
        OnPropertyChanged(nameof(AgyApiKeyAuthTabBackground));
        OnPropertyChanged(nameof(AgyGoogleAuthTabForeground));
        OnPropertyChanged(nameof(AgyApiKeyAuthTabForeground));
        NotifyAgyBannerChanged();
    }

    partial void OnHasSavedGeminiApiKeyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAgyReadyForChat));
        OnPropertyChanged(nameof(GeminiApiKeyPlaceholder));
        OnPropertyChanged(nameof(AgyAuthStatusBrush));
        NotifyAgyBannerChanged();
    }

    partial void OnHasCheckedAgyStatusChanged(bool value) => NotifyAgyBannerChanged();
    partial void OnIsAgyCliInstalledChanged(bool value)
    {
        NotifyAgyBannerChanged();
        OnPropertyChanged(nameof(AgyCliStatusBrush));
        NotifyAgyActionStatesChanged();
    }
    partial void OnIsAgyPortableInstalledChanged(bool value) => NotifyAgyActionStatesChanged();
    partial void OnIsAgyUpdateAvailableChanged(bool value) => NotifyAgyActionStatesChanged();
    partial void OnIsAgyInPathChanged(bool value) => NotifyAgyActionStatesChanged();
    partial void OnIsAddingAgyToPathChanged(bool value) => NotifyAgyActionStatesChanged();
    partial void OnIsInstallingAgyCliChanged(bool value) => NotifyAgyActionStatesChanged();
    partial void OnIsAgyAuthenticatedChanged(bool value)
    {
        NotifyAgyBannerChanged();
        OnPropertyChanged(nameof(IsAgyReadyForChat));
        OnPropertyChanged(nameof(AgyAuthStatusBrush));
    }
    partial void OnIsAgySetupBannerDismissedChanged(bool value) => NotifyAgyBannerChanged();

    private void NotifyAgyActionStatesChanged()
    {
        OnPropertyChanged(nameof(CanInstallAgyCli));
        OnPropertyChanged(nameof(CanUpdateAgyCli));
        OnPropertyChanged(nameof(CanAddAgyToPath));
    }

    private void NotifyAgyBannerChanged()
    {
        OnPropertyChanged(nameof(ShowAgyInstallBanner));
        OnPropertyChanged(nameof(ShowAgySignInBanner));
        OnPropertyChanged(nameof(ShowAgySetupBanner));
    }
    public string PermissionPillText => SelectedPermissionMode switch
    {
        PermissionMode.Auto => "Auto",
        PermissionMode.Turbo => "Turbo",
        _ => "Request Review"
    };
    public string BreadcrumbText
    {
        get
        {
            if (ShowEmptyState || _activeConversation is null) return string.Empty;
            var proj = SelectedProject?.Name;
            return string.IsNullOrWhiteSpace(proj) ? _activeConversation.Title : $"{proj} / {_activeConversation.Title}";
        }
    }
    public bool HasBreadcrumb => !string.IsNullOrWhiteSpace(BreadcrumbText);
    public int EnabledAutomationsCount => AutomationsList.Count(a => a.Enabled);
    public int EnabledPluginsCount => PluginsList.Count(p => p.Enabled);

    public bool IsSettingsProviders => SettingsTab == "Providers";
    public bool IsSettingsSsh => SettingsTab == "Ssh";
    public bool IsSettingsAgent => SettingsTab == "Agent";
    public bool IsSettingsGeneral => SettingsTab == "General";
    public bool IsSettingsUsage => SettingsTab == "Usage";

    public bool IsPluginStdioTransport => PluginTransport == McpTransport.Stdio;
    public bool IsPluginHttpTransport => PluginTransport == McpTransport.Http;
    public IBrush PluginStdioTabBackground => IsPluginStdioTransport ? SolidColorBrush.Parse("#222638") : Brushes.Transparent;
    public IBrush PluginHttpTabBackground => IsPluginHttpTransport ? SolidColorBrush.Parse("#222638") : Brushes.Transparent;
    public IBrush PluginStdioTabForeground => IsPluginStdioTransport ? SolidColorBrush.Parse("#f3f4f6") : SolidColorBrush.Parse("#9a9aa6");
    public IBrush PluginHttpTabForeground => IsPluginHttpTransport ? SolidColorBrush.Parse("#f3f4f6") : SolidColorBrush.Parse("#9a9aa6");

    partial void OnPluginTransportChanged(McpTransport value)
    {
        OnPropertyChanged(nameof(IsPluginStdioTransport));
        OnPropertyChanged(nameof(IsPluginHttpTransport));
        OnPropertyChanged(nameof(PluginStdioTabBackground));
        OnPropertyChanged(nameof(PluginHttpTabBackground));
        OnPropertyChanged(nameof(PluginStdioTabForeground));
        OnPropertyChanged(nameof(PluginHttpTabForeground));
    }

    [RelayCommand]
    private void SetPluginTransport(string? mode)
    {
        PluginTransport = string.Equals(mode, "Http", StringComparison.OrdinalIgnoreCase)
            ? McpTransport.Http
            : McpTransport.Stdio;
    }

    public bool IsRequestReviewMode => SelectedPermissionMode == PermissionMode.RequestReview;
    public bool IsAutoMode => SelectedPermissionMode == PermissionMode.Auto;
    public bool IsTurboMode => SelectedPermissionMode == PermissionMode.Turbo;
    public bool IsAgentMode => SelectedWorkspaceMode == WorkspaceMode.Agent;
    public bool IsChatOnlyMode => SelectedWorkspaceMode == WorkspaceMode.ChatOnly;
    public string WorkspaceModePillText => SelectedWorkspaceMode == WorkspaceMode.ChatOnly ? "Chat-only" : "Agent";
    public string WorkspaceModeIconName => SelectedWorkspaceMode == WorkspaceMode.ChatOnly ? "chat" : "bot";

    public MainWindowViewModel(
        WorkspaceStore store,
        AppLogService log,
        ProviderRouter router,
        AgentOrchestrator orchestrator,
        GitService git,
        McpClientService mcp,
        GitHubUpdateService updater,
        WindowStateService windowStateService,
        AgyCliBinaryService? agyBinary = null,
        AgyUsageService? agyUsage = null)
    {
        _store = store;
        _log = log;
        _router = router;
        _orchestrator = orchestrator;
        _git = git;
        _mcp = mcp;
        _updater = updater;
        _windowStateService = windowStateService;
        _agyBinary = agyBinary;
        _agyUsage = agyUsage;

        _settings = _store.LoadSettings();
        _providers = _store.LoadProviders();
        _projects = _store.LoadProjects();
        _sshHosts = _store.LoadSshHosts();
        _conversations = _store.LoadConversations();
        _automations = _store.LoadAutomations();
        _plugins = _store.LoadPlugins();

        _activeConversation = new ConversationRecord();

        ApplySettingsToVm();
        RebuildProviderCollections();
        _activeConversation = CreateFreshConversation(project: null);
        RebuildSidebarCollections();
        ReloadAuxCollections();
        RefreshUsageSummary();

        foreach (var entry in _log.GetRecentEntries())
        {
            LiveLogs.Add(entry);
        }
        _logAddedHandler = entry =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                LiveLogs.Add(entry);
                while (LiveLogs.Count > 300)
                {
                    LiveLogs.RemoveAt(0);
                }
            });
        };
        _log.LogAdded += _logAddedHandler;

        if (_settings.AutoCheckUpdates)
        {
            _ = CheckForUpdatesAsync(silentIfUpToDate: true);
        }

        _ = InitializeAgyOnStartupAsync();
    }

    partial void OnActiveViewChanged(string value)
    {
        OnPropertyChanged(nameof(IsChatView));
        OnPropertyChanged(nameof(IsAutomationsView));
        OnPropertyChanged(nameof(IsPluginsView));
    }

    partial void OnRightPanelTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsDiffTab));
        OnPropertyChanged(nameof(IsLogsTab));
        OnPropertyChanged(nameof(DiffTabForeground));
        OnPropertyChanged(nameof(LogsTabForeground));
        OnPropertyChanged(nameof(DiffTabBackground));
        OnPropertyChanged(nameof(LogsTabBackground));
    }

    partial void OnSettingsTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsSettingsProviders));
        OnPropertyChanged(nameof(IsSettingsSsh));
        OnPropertyChanged(nameof(IsSettingsAgent));
        OnPropertyChanged(nameof(IsSettingsGeneral));
        OnPropertyChanged(nameof(IsSettingsUsage));
        if (value == "Usage") RefreshUsageSummary();
    }

    partial void OnDisplayNameChanged(string value)
    {
        OnPropertyChanged(nameof(GreetingText));
    }

    partial void OnSelectedProjectChanged(ProjectItem? value)
    {
        OnPropertyChanged(nameof(HasActiveProject));
        OnPropertyChanged(nameof(ProjectPillText));
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        if (_activeConversation is not null)
        {
            _activeConversation.ProjectId = value?.Id;
        }
        if (value is not null)
        {
            SelectedHostMode = value.HostMode;
            SelectedSshHost = value.SshHostId is null ? null : _sshHosts.FirstOrDefault(h => h.Id == value.SshHostId);
            if (value.HostMode == HostMode.Ssh)
            {
                Interlocked.Increment(ref _gitRefreshVersion);
                GitBranches.Clear();
                IsActiveProjectGitRepo = false;
                ActiveBranchDisplay = "SSH Remote";
            }
            else
            {
                _ = RefreshGitInfoAsync(value.LocalPath);
            }
        }
        else
        {
            GitBranches.Clear();
            IsActiveProjectGitRepo = false;
            ActiveBranchDisplay = "Local Checkout";
        }
    }

    partial void OnSelectedHostModeChanged(HostMode value) => OnPropertyChanged(nameof(HostPillText));
    partial void OnSelectedSshHostChanged(SshHostConfig? value) => OnPropertyChanged(nameof(HostPillText));
    partial void OnSelectedProviderChanged(ProviderConfig? value) => OnPropertyChanged(nameof(ActiveModelLabel));
    partial void OnSelectedModelChanged(ModelDescriptor? value)
    {
        if (value is not null)
        {
            SelectedThinkingEffort = GetModelEffort(value);
        }
        OnPropertyChanged(nameof(ActiveModelLabel));
        OnPropertyChanged(nameof(ActiveModelIconName));
        OnPropertyChanged(nameof(ActiveModelIconBrush));
        UpdateContextRing();
    }

    partial void OnSelectedThinkingEffortChanged(ThinkingEffort value)
    {
        OnPropertyChanged(nameof(ActiveModelLabel));
    }

    partial void OnSelectedWorkspaceModeChanged(WorkspaceMode value)
    {
        if (_activeConversation is not null)
        {
            _activeConversation.WorkspaceMode = value;
        }
        OnPropertyChanged(nameof(IsAgentMode));
        OnPropertyChanged(nameof(IsChatOnlyMode));
        OnPropertyChanged(nameof(WorkspaceModePillText));
        OnPropertyChanged(nameof(WorkspaceModeIconName));
    }

    partial void OnSelectedPermissionModeChanged(PermissionMode value)
    {
        if (_activeConversation is not null)
        {
            _activeConversation.PermissionMode = value;
        }
        OnPropertyChanged(nameof(PermissionPillText));
        OnPropertyChanged(nameof(IsRequestReviewMode));
        OnPropertyChanged(nameof(IsAutoMode));
        OnPropertyChanged(nameof(IsTurboMode));
    }

    partial void OnPendingApprovalChanged(PendingApprovalViewModel? value)
        => OnPropertyChanged(nameof(HasPendingApproval));

    partial void OnSearchQueryChanged(string value) => RebuildSearchResults();

    partial void OnPromptTextChanged(string value) => UpdateAutocomplete(value);

    partial void OnModelSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasModelSearchQuery));
        RebuildFilteredModels();
    }

    partial void OnSelectedDiffFileChanged(FileDiffRecord? value)
    {
        var version = ++_diffHighlightVersion;
        SelectedDiffLines.Clear();
        if (value is null) return;

        var richLines = UnifiedDiffBuilder.BuildRichDiffLines(value);
        var contextLines = new List<(int Index, string Text)>();
        var items = new List<DiffLineViewModel>(richLines.Count);

        for (var i = 0; i < richLines.Count; i++)
        {
            var line = richLines[i];
            if (line.IsContextCodeLine && !string.IsNullOrEmpty(line.Text))
            {
                contextLines.Add((i, line.Text));
            }

            items.Add(new DiffLineViewModel
            {
                Prefix = line.Prefix,
                Text = line.Text,
                BackgroundHex = line.BackgroundHex,
                ForegroundHex = line.ForegroundHex,
                EmphasisBackgroundHex = line.EmphasisBackgroundHex,
                Spans = line.Spans
            });
        }

        foreach (var item in items)
        {
            SelectedDiffLines.Add(item);
        }

        if (contextLines.Count == 0) return;

        var relativePath = value.RelativePath;
        _ = Task.Run(() =>
        {
            var highlighted = new List<(int Index, List<AgyDesk.App.Controls.HighlightToken> Tokens)>(contextLines.Count);
            foreach (var (idx, text) in contextLines)
            {
                if (Volatile.Read(ref _diffHighlightVersion) != version)
                {
                    return;
                }

                var tokens = AgyDesk.App.Controls.CodeSyntaxHighlighter.HighlightSingleLine(text, relativePath);
                if (tokens is { Count: > 0 })
                {
                    highlighted.Add((idx, tokens));
                }
            }

            if (highlighted.Count == 0 || Volatile.Read(ref _diffHighlightVersion) != version)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (_diffHighlightVersion != version || !ReferenceEquals(SelectedDiffFile, value))
                {
                    return;
                }

                foreach (var (idx, tokens) in highlighted)
                {
                    if (idx < 0 || idx >= SelectedDiffLines.Count) continue;
                    var existing = SelectedDiffLines[idx];
                    SelectedDiffLines[idx] = new DiffLineViewModel
                    {
                        Prefix = existing.Prefix,
                        Text = existing.Text,
                        BackgroundHex = existing.BackgroundHex,
                        ForegroundHex = existing.ForegroundHex,
                        EmphasisBackgroundHex = existing.EmphasisBackgroundHex,
                        Spans = existing.Spans,
                        SyntaxTokens = tokens
                    };
                }
            }, DispatcherPriority.Background);
        });
    }

    partial void OnForceSmoothAnimationsChanged(bool value)
    {
        if (_isApplyingSettings) return;
        if (value && ReducedMotion) ReducedMotion = false;
        _settings.ForceSmoothAnimations = value;
        _settings.ReducedMotion = ReducedMotion;
        _store.SaveSettings(_settings);
    }

    partial void OnReducedMotionChanged(bool value)
    {
        if (_isApplyingSettings) return;
        if (value && ForceSmoothAnimations) ForceSmoothAnimations = false;
        _settings.ReducedMotion = value;
        _settings.ForceSmoothAnimations = ForceSmoothAnimations;
        _store.SaveSettings(_settings);
    }

    partial void OnEnableDesktopNotificationsChanged(bool value)
    {
        if (_isApplyingSettings) return;
        _settings.EnableDesktopNotifications = value;
        _store.SaveSettings(_settings);
    }

    partial void OnEnableNotificationSoundChanged(bool value)
    {
        if (_isApplyingSettings) return;
        _settings.EnableNotificationSound = value;
        _store.SaveSettings(_settings);
    }

    partial void OnNotifyOnlyWhenUnfocusedChanged(bool value)
    {
        if (_isApplyingSettings) return;
        _settings.NotifyOnlyWhenUnfocused = value;
        _store.SaveSettings(_settings);
    }

    private void ApplySettingsToVm()
    {
        _isApplyingSettings = true;
        try
        {
            DisplayName = string.IsNullOrWhiteSpace(_settings.DisplayName) ? "AKZ" : _settings.DisplayName;
            PreferredIdeCommand = string.IsNullOrWhiteSpace(_settings.PreferredIdeCommand) ? "zed" : _settings.PreferredIdeCommand;
            AgyExecutablePath = _settings.AgyExecutablePath ?? string.Empty;
            AgyAuthMode = _settings.AgyAuthMode;
            GeminiBaseUrl = _settings.GeminiBaseUrl ?? string.Empty;
            HasSavedGeminiApiKey = _settings.HasGeminiApiKey;
            AgyUseSandbox = _settings.AgyUseSandbox;
            AgyDisableTelemetry = _settings.AgyDisableTelemetry;
            if (_settings.AgyAuthMode == AgyAuthMode.GeminiApiKey)
            {
                AgyPlanLabel = "Gemini API Key";
            }
            else if (!string.IsNullOrWhiteSpace(_settings.AgyPlanLabel))
            {
                AgyPlanLabel = _settings.AgyPlanLabel;
            }
            ForceSmoothAnimations = _settings.ForceSmoothAnimations;
            ReducedMotion = _settings.ReducedMotion;
            AutoCheckUpdates = _settings.AutoCheckUpdates;
            EnableDesktopNotifications = _settings.EnableDesktopNotifications;
            EnableNotificationSound = _settings.EnableNotificationSound;
            NotifyOnlyWhenUnfocused = _settings.NotifyOnlyWhenUnfocused;
            MaxAgentSteps = _settings.MaxAgentSteps;
            SystemPromptOverride = _settings.SystemPromptOverride;
            IsSidebarVisible = _settings.SidebarVisible;
            SidebarWidth = _settings.SidebarWidth >= 200 ? Math.Clamp(_settings.SidebarWidth, 200, 480) : 260;
            IsRightPanelVisible = _settings.RightPanelVisible;
            RightPanelWidth = _settings.RightPanelWidth >= 300 ? Math.Clamp(_settings.RightPanelWidth, 300, 780) : 420;
            SelectedWorkspaceMode = _settings.DefaultWorkspaceMode;
            SelectedPermissionMode = _settings.DefaultPermissionMode;
        }
        finally
        {
            _isApplyingSettings = false;
        }
    }

    private void RebuildProviderCollections()
    {
        ProviderEditors.Clear();
        foreach (var p in _providers)
        {
            ProviderEditors.Add(new ProviderEditorViewModel(p, OnProviderEnabledToggled));
        }

        RefreshAvailableModels();
    }

    private void OnProviderEnabledToggled(ProviderEditorViewModel editor)
    {
        editor.Config.Enabled = editor.Enabled;
        _store.SaveProviders(_providers);

        if (editor.Enabled)
        {
            editor.StatusText = editor.Config.HasApiKey ? "Enabled" : "Enabled (awaiting key)";
            editor.StatusColorHex = editor.Config.HasApiKey ? "#34d399" : "#9a9aa6";
        }
        else
        {
            editor.StatusText = "Disabled";
            editor.StatusColorHex = "#666672";
        }

        RefreshAvailableModels();
        RefreshUsageSummary();
        ShowToast($"{editor.Name} {(editor.Enabled ? "enabled" : "disabled")}.", "info");
    }

    private void RefreshAvailableModels()
    {
        AvailableModels.Clear();

        foreach (var p in _providers.Where(x => x.Enabled))
        {
            foreach (var m in p.CachedModels)
            {
                m.ProviderId = p.Id;
                m.ProviderName = p.Name;
                m.ProviderKind = p.Kind;
                if (p.Kind == ProviderKind.AntigravityCli)
                {
                    m.DisplayName = AgyAcpClient.NormalizeModelDisplayName(m.Id, m.DisplayName);
                }
                ModelEffortDetector.Apply(m);
                AvailableModels.Add(m);
            }
        }

        if (SelectedProvider is null || !_providers.Any(p => p.Id == SelectedProvider.Id && p.Enabled))
        {
            SelectedProvider = _providers.FirstOrDefault(p => p.Id == _settings.DefaultProviderId && p.Enabled)
                               ?? _providers.FirstOrDefault(p => p.Enabled && p.HasApiKey)
                               ?? _providers.FirstOrDefault(p => p.Enabled);
        }

        if (SelectedModel is null || !AvailableModels.Any(m => m.Id == SelectedModel.Id && m.ProviderId == SelectedModel.ProviderId))
        {
            SelectedModel = AvailableModels.FirstOrDefault(m => m.Id == _settings.DefaultModelId && m.ProviderId == SelectedProvider?.Id)
                            ?? AvailableModels.FirstOrDefault(m => m.ProviderId == SelectedProvider?.Id)
                            ?? AvailableModels.FirstOrDefault();
        }

        RebuildFilteredModels();
    }

    private static bool IsOrchestratorModel(ModelDescriptor model)
        => model.Id.Contains("orchestrator", StringComparison.OrdinalIgnoreCase) ||
           model.DisplayName.StartsWith("Orchestrator", StringComparison.OrdinalIgnoreCase);

    private static string FormatOrchestratorSubModelName(ModelDescriptor model)
    {
        var name = AgyAcpClient.NormalizeModelDisplayName(model.Id, model.DisplayName);
        var openIdx = name.IndexOf('(');
        var closeIdx = name.LastIndexOf(')');
        if (openIdx >= 0 && closeIdx > openIdx)
        {
            var inner = name[(openIdx + 1)..closeIdx].Trim();
            if (!string.IsNullOrWhiteSpace(inner))
            {
                if (!inner.StartsWith("Gemini", StringComparison.OrdinalIgnoreCase) &&
                    !inner.StartsWith("Claude", StringComparison.OrdinalIgnoreCase) &&
                    !inner.StartsWith("GPT", StringComparison.OrdinalIgnoreCase) &&
                    model.Id.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
                {
                    return $"Gemini {inner}";
                }
                return inner;
            }
        }
        return name;
    }

    private void RebuildFilteredModels()
    {
        var previousExpanded = ModelGroups.ToDictionary(g => g.ProviderId, g => g.IsExpanded, StringComparer.OrdinalIgnoreCase);
        var hasQuery = !string.IsNullOrWhiteSpace(ModelSearchQuery);

        FilteredModels.Clear();
        ModelGroups.Clear();
        FlatModelItems.Clear();

        var filtered = FilterModels(AvailableModels, ModelSearchQuery).ToList();
        foreach (var model in filtered)
        {
            FilteredModels.Add(model);
        }

        // Bangun daftar datar bersih gaya Antigravity App: gabungkan semua Orchestrator (...) menjadi 1 baris ber-submenu
        var orchestratorModels = filtered.Where(IsOrchestratorModel).ToList();
        var addedOrchestratorGroup = false;
        ModelDescriptor? autoModel = null;

        foreach (var model in filtered)
        {
            if (AgyAcpClient.IsAutoModel(model.Id))
            {
                autoModel = model;
                continue;
            }

            if (IsOrchestratorModel(model))
            {
                if (addedOrchestratorGroup) continue;
                addedOrchestratorGroup = true;

                var activeOrch = orchestratorModels.FirstOrDefault(m =>
                    SelectedModel is not null && m.Id.Equals(SelectedModel.Id, StringComparison.OrdinalIgnoreCase))
                    ?? orchestratorModels[0];
                var activeOrchEffort = GetModelEffort(activeOrch);
                var isOrchSelected = SelectedModel is not null && IsOrchestratorModel(SelectedModel);
                var subName = FormatOrchestratorSubModelName(activeOrch);
                var effLabel = activeOrchEffort == ThinkingEffort.Standard
                    ? string.Empty
                    : $" {ModelEffortDetector.GetDisplayLabel(activeOrchEffort)}";

                var orchGroupItem = new ModelListItemViewModel(activeOrch, activeOrchEffort, isOrchSelected)
                {
                    IsOrchestratorGroup = true,
                    DisplayNameOverride = "Orchestrator",
                    SecondaryLabelOverride = $"{subName}{effLabel}"
                };

                foreach (var sub in orchestratorModels)
                {
                    var subEffort = GetModelEffort(sub);
                    var subSelected = SelectedModel is not null &&
                                      SelectedModel.Id.Equals(sub.Id, StringComparison.OrdinalIgnoreCase);
                    orchGroupItem.SubModels.Add(new ModelListItemViewModel(sub, subEffort, subSelected)
                    {
                        IsSubModel = true,
                        DisplayNameOverride = FormatOrchestratorSubModelName(sub)
                    });
                }

                FlatModelItems.Add(orchGroupItem);
                continue;
            }

            var activeEffort = GetModelEffort(model);
            var isSelected = SelectedModel is not null &&
                             SelectedModel.Id.Equals(model.Id, StringComparison.OrdinalIgnoreCase);
            FlatModelItems.Add(new ModelListItemViewModel(model, activeEffort, isSelected));
        }

        // Letakkan Auto di bagian akhir daftar hanya jika belum ada model atau user mencarinya / sedang aktif
        if (autoModel is not null && (FlatModelItems.Count == 0 || hasQuery || (SelectedModel is not null && AgyAcpClient.IsAutoModel(SelectedModel.Id))))
        {
            var isAutoSelected = SelectedModel is not null && AgyAcpClient.IsAutoModel(SelectedModel.Id);
            FlatModelItems.Add(new ModelListItemViewModel(autoModel, ThinkingEffort.Standard, isAutoSelected));
        }

        foreach (var grp in filtered.GroupBy(m => m.ProviderId, StringComparer.OrdinalIgnoreCase))
        {
            var first = grp.First();
            var isExpanded = hasQuery
                || !previousExpanded.TryGetValue(grp.Key, out var prev)
                || prev;

            var vm = new ProviderModelGroupViewModel
            {
                ProviderId = first.ProviderId,
                ProviderName = first.ProviderName,
                ProviderKind = first.ProviderKind,
                TotalCount = grp.Count(),
                IsExpanded = isExpanded
            };
            foreach (var model in grp)
            {
                var activeEffort = GetModelEffort(model);
                var isSelected = SelectedModel is not null
                                 && SelectedModel.Id.Equals(model.Id, StringComparison.OrdinalIgnoreCase)
                                 && SelectedModel.ProviderId.Equals(model.ProviderId, StringComparison.OrdinalIgnoreCase);
                vm.Models.Add(new ModelListItemViewModel(model, activeEffort, isSelected));
            }
            ModelGroups.Add(vm);
        }

        OnPropertyChanged(nameof(ModelFilterSummary));
        OnPropertyChanged(nameof(CachedAgyModelCountText));
    }

    public void PrepareOrchestratorHover(ModelListItemViewModel orchItem)
    {
        HoveredOrchestratorItem = orchItem;
        HoveredOrchestratorModels.Clear();
        foreach (var sub in orchItem.SubModels)
        {
            sub.ActiveEffort = GetModelEffort(sub.Model);
            sub.IsSelected = SelectedModel is not null &&
                             SelectedModel.Id.Equals(sub.ModelId, StringComparison.OrdinalIgnoreCase);
            HoveredOrchestratorModels.Add(sub);
        }
    }

    private static string GetModelEffortKey(ModelDescriptor model)
        => $"{model.ProviderId}:{model.Id}";

    public ThinkingEffort GetModelEffort(ModelDescriptor model)
    {
        var key = GetModelEffortKey(model);
        var preferred = _settings.ModelEfforts.TryGetValue(key, out var saved)
            ? saved
            : ThinkingEffort.Medium;
        return ModelEffortDetector.ResolveEffort(model, preferred);
    }

    public void PrepareEffortHover(ModelListItemViewModel item)
    {
        ModelEffortDetector.Apply(item.Model);
        var current = GetModelEffort(item.Model);
        item.ActiveEffort = current;
        HoveredModelForEffort = item;
        HoveredEffortOptions.Clear();

        foreach (var effort in item.Model.SupportedEfforts)
        {
            HoveredEffortOptions.Add(new EffortOptionViewModel
            {
                Effort = effort,
                Label = ModelEffortDetector.GetDisplayLabel(effort),
                Subtitle = ModelEffortDetector.GetSubtitle(effort),
                IsSelected = effort == current
            });
        }
    }

    private void RefreshModelGroupSelectionState()
    {
        RebuildFilteredModels();
    }

    [RelayCommand]
    private void ToggleModelGroup(ProviderModelGroupViewModel group)
    {
        group.IsExpanded = !group.IsExpanded;
    }

    public void ExpandAllModelGroups()
    {
        foreach (var group in ModelGroups)
        {
            group.IsExpanded = true;
        }
    }

    public void CollapseAllModelGroups()
    {
        foreach (var group in ModelGroups)
        {
            group.IsExpanded = false;
        }
    }

    public static IEnumerable<ModelDescriptor> FilterModels(IEnumerable<ModelDescriptor> source, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return source;
        }

        var tokens = query.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return source;
        }

        return source.Where(m =>
        {
            var haystack = $"{m.DisplayName} {m.Id} {m.ProviderName}";
            return tokens.All(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase));
        });
    }

    [RelayCommand]
    private void ClearModelSearch()
    {
        ModelSearchQuery = string.Empty;
        CollapseAllModelGroups();
    }

    [RelayCommand]
    private void ToggleModelSearch()
    {
        IsModelSearchOpen = !IsModelSearchOpen;
    }

    private void RebuildSidebarCollections()
    {
        var expandedState = ProjectGroups.ToDictionary(g => g.Project.Id, g => g.IsExpanded, StringComparer.Ordinal);
        ProjectGroups.Clear();
        LocalProjectGroups.Clear();
        SshProjectGroups.Clear();
        UnassignedConversations.Clear();

        foreach (var proj in _projects.OrderByDescending(p => p.IsPinned).ThenByDescending(p => p.LastOpenedAt))
        {
            var group = new ProjectGroupViewModel(proj)
            {
                IsExpanded = expandedState.TryGetValue(proj.Id, out var isExp) && isExp
            };
            foreach (var conv in _conversations
                         .Where(c => c.ProjectId == proj.Id)
                         .OrderByDescending(c => c.IsPinned)
                         .ThenByDescending(c => c.UpdatedAt))
            {
                var item = new ConversationListItemViewModel(conv) { IsActive = conv.Id == _activeConversation?.Id };
                group.Conversations.Add(item);
            }
            ProjectGroups.Add(group);
            if (proj.HostMode == HostMode.Ssh)
            {
                SshProjectGroups.Add(group);
            }
            else
            {
                LocalProjectGroups.Add(group);
            }
        }

        var knownProjectIds = _projects.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var conv in _conversations
                     .Where(c => string.IsNullOrWhiteSpace(c.ProjectId) || !knownProjectIds.Contains(c.ProjectId))
                     .OrderByDescending(c => c.IsPinned)
                     .ThenByDescending(c => c.UpdatedAt))
        {
            UnassignedConversations.Add(new ConversationListItemViewModel(conv) { IsActive = conv.Id == _activeConversation?.Id });
        }

        OnPropertyChanged(nameof(HasProjects));
        OnPropertyChanged(nameof(HasLocalProjects));
        OnPropertyChanged(nameof(HasSshProjects));
        OnPropertyChanged(nameof(LocalProjectsCount));
        OnPropertyChanged(nameof(SshProjectsCount));
        OnPropertyChanged(nameof(HasUnassignedConversations));

        ProjectsList.Clear();
        foreach (var p in _projects) ProjectsList.Add(p);
        if (_settings.SidebarWidth <= 0)
        {
            AutoFitSidebarWidth();
        }
        RebuildSearchResults();
    }

    public void AutoFitSidebarWidth()
    {
        var maxChars = "New Conversation".Length + 4;
        foreach (var g in ProjectGroups)
        {
            maxChars = Math.Max(maxChars, g.DisplayHeader.Length + 9);
            foreach (var c in g.Conversations)
            {
                maxChars = Math.Max(maxChars, c.Title.Length + c.RelativeTime.Length + 6);
            }
        }
        foreach (var c in UnassignedConversations)
        {
            maxChars = Math.Max(maxChars, c.Title.Length + c.RelativeTime.Length + 7);
        }

        // Perkiraan lebar karakter monospace IoskeleyMono 12px (~7.4px) + padding/ikon
        var ideal = 52 + (maxChars * 7.6);
        SidebarWidth = Math.Clamp(Math.Round(ideal), 248, 360);
    }

    public void SaveSidebarWidth(double width)
    {
        var clamped = Math.Clamp(Math.Round(width), 200, 480);
        SidebarWidth = clamped;
        _settings.SidebarWidth = clamped;
        _store.SaveSettings(_settings);
    }

    public void SaveRightPanelWidth(double width)
    {
        var clamped = Math.Clamp(Math.Round(width), 300, 780);
        RightPanelWidth = clamped;
        _settings.RightPanelWidth = clamped;
        _store.SaveSettings(_settings);
    }

    private void RebuildSearchResults()
    {
        SearchResults.Clear();
        var q = SearchQuery.Trim();
        IEnumerable<ConversationRecord> matches;
        if (string.IsNullOrEmpty(q))
        {
            matches = _conversations.Take(15);
        }
        else
        {
            // Prioritaskan indeks SQLite FTS5 untuk pencarian cepat; fallback in-memory bila indeks kosong/gagal
            var ftsIds = _store.SearchConversationIds(q, 25);
            if (ftsIds.Count > 0)
            {
                var lookup = _conversations.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
                matches = ftsIds.Where(lookup.ContainsKey).Select(id => lookup[id]).ToList();
            }
            else
            {
                matches = _conversations.Where(c =>
                    c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    c.Messages.Any(m => m.Content.Contains(q, StringComparison.OrdinalIgnoreCase))).Take(25);
            }
        }

        foreach (var c in matches)
        {
            SearchResults.Add(new ConversationListItemViewModel(c));
        }
    }

    private void ReloadAuxCollections()
    {
        SshHostsList.Clear();
        foreach (var h in _sshHosts) SshHostsList.Add(h);

        AutomationsList.Clear();
        foreach (var a in _automations) AutomationsList.Add(a);

        PluginsList.Clear();
        foreach (var p in _plugins) PluginsList.Add(p);

        OnPropertyChanged(nameof(EnabledAutomationsCount));
        OnPropertyChanged(nameof(EnabledPluginsCount));
    }

    private ConversationRecord CreateFreshConversation(ProjectItem? project)
    {
        return new ConversationRecord
        {
            ProjectId = project?.Id,
            HostMode = project?.HostMode ?? SelectedHostMode,
            SshHostId = project?.SshHostId ?? SelectedSshHost?.Id,
            ProviderId = SelectedProvider?.Id,
            ModelId = SelectedModel?.Id,
            PermissionMode = SelectedPermissionMode
        };
    }

    private async Task RefreshGitInfoAsync(string path)
    {
        var version = Interlocked.Increment(ref _gitRefreshVersion);
        GitBranches.Clear();
        var isGit = GitService.IsGitRepository(path);
        IsActiveProjectGitRepo = isGit;
        if (!isGit)
        {
            ActiveBranchDisplay = "Local Checkout";
            return;
        }

        var current = await _git.GetCurrentBranchAsync(path);
        var branches = await _git.GetBranchesAsync(path);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (version != Volatile.Read(ref _gitRefreshVersion)) return;
            GitBranches.Clear();
            foreach (var b in branches) GitBranches.Add(b);
            ActiveBranchDisplay = string.IsNullOrWhiteSpace(current) ? "HEAD" : current;
        });
    }

    // ==================== Navigation & Shell Commands ====================

    [RelayCommand]
    private void ToggleSidebar()
    {
        IsSidebarVisible = !IsSidebarVisible;
        _settings.SidebarVisible = IsSidebarVisible;
        _store.SaveSettings(_settings);
    }

    [RelayCommand]
    private void ToggleRightPanel(string? tab)
    {
        if (string.IsNullOrWhiteSpace(tab))
        {
            IsRightPanelVisible = !IsRightPanelVisible;
        }
        else if (IsRightPanelVisible && RightPanelTab == tab)
        {
            IsRightPanelVisible = false;
        }
        else
        {
            RightPanelTab = tab;
            IsRightPanelVisible = true;
        }
        _settings.RightPanelVisible = IsRightPanelVisible;
        _store.SaveSettings(_settings);
    }

    [RelayCommand]
    private void SelectRightPanelTab(string tab)
    {
        RightPanelTab = tab;
        IsRightPanelVisible = true;
        _settings.RightPanelVisible = true;
        _store.SaveSettings(_settings);
    }

    private void UpsertSessionDiff(FileDiffRecord diff)
    {
        var normalized = (diff.RelativePath ?? string.Empty).Replace('\\', '/');
        diff.RelativePath = normalized;
        for (var i = 0; i < SessionDiffFiles.Count; i++)
        {
            if (SessionDiffFiles[i].RelativePath.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                SessionDiffFiles[i] = diff;
                OnPropertyChanged(nameof(HasSessionDiffs));
                return;
            }
        }
        SessionDiffFiles.Add(diff);
        OnPropertyChanged(nameof(HasSessionDiffs));
    }

    [RelayCommand]
    private void OpenView(string view)
    {
        ActiveView = view;
    }

    [RelayCommand]
    private void NewConversation(ProjectItem? project = null)
    {
        if (IsGenerating) StopGeneration();
        if (_activeConversation.Messages.Count > 0)
        {
            _navBackStack.Add(_activeConversation.Id);
            _navForwardStack.Clear();
        }
        _sessionApprovedTools.Clear();
        _activeConversation = CreateFreshConversation(project ?? SelectedProject);
        if (project is not null)
        {
            SelectedProject = project;
            if (project.HostMode == HostMode.Ssh)
            {
                SelectedHostMode = HostMode.Ssh;
                SelectedSshHost = _sshHosts.FirstOrDefault(h => h.Id == project.SshHostId);
                _activeConversation.HostMode = HostMode.Ssh;
                _activeConversation.SshHostId = project.SshHostId;
            }
            else
            {
                SelectedHostMode = HostMode.Local;
                _activeConversation.HostMode = HostMode.Local;
                _activeConversation.SshHostId = null;
            }
        }
        ClearMessagesAndDispose();
        SessionDiffFiles.Clear();
        SelectedDiffFile = null;
        OnPropertyChanged(nameof(HasSessionDiffs));
        ClearComposerAttachments();
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(GreetingText));
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        UpdateContextRing();
        ActiveView = "Chat";
        RebuildSidebarCollections();
    }

    private void ClearMessagesAndDispose()
    {
        _earlierLoadVersion++;
        _loadedMessageStartIndex = 0;
        IsLoadingEarlierMessages = false;
        foreach (var msg in Messages)
        {
            msg.Dispose();
        }
        Messages.Clear();
        NotifyMessageWindowChanged();
    }

    private void PopulateWindowedMessages(ConversationRecord record)
    {
        ClearMessagesAndDispose();
        SessionDiffFiles.Clear();

        // Kumpulkan semua diff sesi agar panel Review Diff tetap lengkap meski pesan lama belum dimuat ke UI
        foreach (var msg in record.Messages)
        {
            foreach (var d in msg.FileDiffs)
            {
                UpsertSessionDiff(d);
            }
        }

        var startIdx = ChatMessageWindowHelper.ComputeInitialWindowStart(record.Messages.Count);
        _loadedMessageStartIndex = startIdx;
        for (var i = startIdx; i < record.Messages.Count; i++)
        {
            var vm = new ChatMessageViewModel(record.Messages[i], _store.Paths.DataDirectory) { IsTimelineExpanded = false };
            Messages.Add(vm);
        }

        NotifyMessageWindowChanged();
    }

    public async Task<int> LoadEarlierMessagesAsync(Action<Action>? executeWithAnchor = null)
    {
        if (IsLoadingEarlierMessages || _loadedMessageStartIndex <= 0)
        {
            return 0;
        }

        var targetConversation = _activeConversation;
        var loadVersion = ++_earlierLoadVersion;
        IsLoadingEarlierMessages = true;

        try
        {
            // Jeda singkat agar indikator loading sempat tampil halus sebelum batch pesan lama disisipkan di atas
            await Task.Delay(180);

            if (Volatile.Read(ref _disposed) != 0 ||
                loadVersion != _earlierLoadVersion ||
                !ReferenceEquals(_activeConversation, targetConversation) ||
                _loadedMessageStartIndex <= 0)
            {
                return 0;
            }

            var (newStart, count) = ChatMessageWindowHelper.ComputePrependRange(_loadedMessageStartIndex);
            if (count <= 0)
            {
                return 0;
            }

            var maxIndex = Math.Min(targetConversation.Messages.Count, newStart + count);
            var batch = new List<ChatMessageViewModel>(Math.Max(0, maxIndex - newStart));
            for (var i = newStart; i < maxIndex; i++)
            {
                batch.Add(new ChatMessageViewModel(targetConversation.Messages[i], _store.Paths.DataDirectory)
                {
                    IsTimelineExpanded = false
                });
            }

            if (batch.Count == 0)
            {
                return 0;
            }

            void ApplyPrepend()
            {
                for (var i = 0; i < batch.Count; i++)
                {
                    Messages.Insert(i, batch[i]);
                }
                _loadedMessageStartIndex = newStart;
                IsLoadingEarlierMessages = false;
                NotifyMessageWindowChanged();
            }

            if (executeWithAnchor is not null)
            {
                executeWithAnchor(ApplyPrepend);
            }
            else
            {
                ApplyPrepend();
            }

            return batch.Count;
        }
        finally
        {
            if (loadVersion == _earlierLoadVersion && IsLoadingEarlierMessages)
            {
                IsLoadingEarlierMessages = false;
            }
        }
    }

    public int TrimMessageWindowIfNeeded(bool isAutoScrollPinned, bool forceToTarget = false)
    {
        var trimCount = ChatMessageWindowHelper.ComputeTrimCount(
            Messages.Count,
            isAutoScrollPinned,
            IsGenerating,
            IsLoadingEarlierMessages,
            forceToTarget);
        if (trimCount <= 0)
        {
            return 0;
        }

        var maxSafeTrim = Math.Max(0, _activeConversation.Messages.Count - _loadedMessageStartIndex - ChatMessageWindowHelper.DefaultTrimTargetSize);
        trimCount = Math.Min(trimCount, maxSafeTrim);
        if (trimCount <= 0)
        {
            return 0;
        }

        for (var i = 0; i < trimCount && Messages.Count > 0; i++)
        {
            var oldest = Messages[0];
            Messages.RemoveAt(0);
            oldest.Dispose();
        }

        _loadedMessageStartIndex += trimCount;
        NotifyMessageWindowChanged();
        return trimCount;
    }

    [RelayCommand]
    private void OpenConversation(ConversationListItemViewModel item)
    {
        if (item.Record.Id == _activeConversation.Id && ActiveView == "Chat") return;
        if (_activeConversation.Messages.Count > 0)
        {
            _navBackStack.Add(_activeConversation.Id);
        }
        LoadConversationIntoView(item.Record);
        IsSearchOpen = false;
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    [RelayCommand]
    private void NavigateBack()
    {
        ConversationRecord? prev = null;
        while (_navBackStack.Count > 0 && prev is null)
        {
            var prevId = _navBackStack[^1];
            _navBackStack.RemoveAt(_navBackStack.Count - 1);
            prev = _conversations.FirstOrDefault(c => c.Id == prevId);
        }

        if (prev is not null)
        {
            _navForwardStack.Add(_activeConversation.Id);
            LoadConversationIntoView(prev);
        }

        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    [RelayCommand]
    private void NavigateForward()
    {
        ConversationRecord? next = null;
        while (_navForwardStack.Count > 0 && next is null)
        {
            var nextId = _navForwardStack[^1];
            _navForwardStack.RemoveAt(_navForwardStack.Count - 1);
            next = _conversations.FirstOrDefault(c => c.Id == nextId);
        }

        if (next is not null)
        {
            _navBackStack.Add(_activeConversation.Id);
            LoadConversationIntoView(next);
        }

        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    private void LoadConversationIntoView(ConversationRecord record)
    {
        if (IsGenerating) StopGeneration();
        _sessionApprovedTools.Clear();
        _activeConversation = record;
        SelectedProject = record.ProjectId is null ? null : _projects.FirstOrDefault(p => p.Id == record.ProjectId);
        SelectedHostMode = record.HostMode;
        SelectedSshHost = record.SshHostId is null ? null : _sshHosts.FirstOrDefault(h => h.Id == record.SshHostId);
        SelectedWorkspaceMode = record.WorkspaceMode;
        SelectedPermissionMode = record.PermissionMode;

        if (record.ProviderId is not null)
        {
            var p = _providers.FirstOrDefault(x => x.Id == record.ProviderId);
            if (p is not null) SelectedProvider = p;
        }
        if (record.ModelId is not null)
        {
            var m = AvailableModels.FirstOrDefault(x => x.Id == record.ModelId && x.ProviderId == SelectedProvider?.Id)
                    ?? AvailableModels.FirstOrDefault(x => x.Id == record.ModelId);
            if (m is not null)
            {
                SelectedModel = m;
                SelectedThinkingEffort = ModelEffortDetector.ResolveEffort(m, record.ThinkingEffort);
            }
        }
        else if (SelectedModel is not null)
        {
            SelectedThinkingEffort = ModelEffortDetector.ResolveEffort(SelectedModel, record.ThinkingEffort);
        }

        PopulateWindowedMessages(record);
        SelectedDiffFile = SessionDiffFiles.LastOrDefault();
        OnPropertyChanged(nameof(HasSessionDiffs));

        ActiveView = "Chat";
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(GreetingText));
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        UpdateContextRing();
        RebuildSidebarCollections();
        ScrollToBottomRequested?.Invoke(true);
    }

    [RelayCommand]
    private void DeleteConversation(ConversationListItemViewModel item)
    {
        AskConfirm("Delete Conversation", $"Delete \"{item.Title}\" permanently from portable storage?", () =>
        {
            _store.DeleteConversation(item.Id);
            _conversations.RemoveAll(c => c.Id == item.Id);
            _navBackStack.RemoveAll(id => id == item.Id);
            _navForwardStack.RemoveAll(id => id == item.Id);
            if (_activeConversation.Id == item.Id)
            {
                NewConversation();
            }
            else
            {
                RebuildSidebarCollections();
            }
            ShowToast("Conversation deleted.", "info");
        });
    }

    // ==================== Project, Host, Git Commands ====================

    public void AddProjectFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        var full = Path.GetFullPath(folderPath);
        var existing = _projects.FirstOrDefault(p => p.LocalPath.Equals(full, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.LastOpenedAt = DateTimeOffset.UtcNow;
            SelectedProject = existing;
        }
        else
        {
            var proj = new ProjectItem
            {
                Name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                LocalPath = full,
                HostMode = HostMode.Local,
                LastOpenedAt = DateTimeOffset.UtcNow
            };
            _projects.Add(proj);
            SelectedProject = proj;
            ShowToast($"Added project '{proj.Name}'.", "success");
        }
        _store.SaveProjects(_projects);
        RebuildSidebarCollections();
    }

    [RelayCommand]
    private void RemoveProject(ProjectGroupViewModel group)
    {
        AskConfirm("Remove Project", $"Remove '{group.Project.Name}' from sidebar? Files on disk will NOT be touched.", () =>
        {
            var removedId = group.Project.Id;
            _projects.RemoveAll(p => p.Id == removedId);
            _store.SaveProjects(_projects);

            // Pindahkan percakapan milik project yang dihapus ke Unassigned agar tidak menjadi orphan
            foreach (var conv in _conversations.Where(c => c.ProjectId == removedId))
            {
                conv.ProjectId = null;
                _store.SaveConversation(conv, touchTimestamp: false);
            }
            if (_activeConversation.ProjectId == removedId)
            {
                _activeConversation.ProjectId = null;
            }

            if (SelectedProject?.Id == removedId)
            {
                SelectedProject = null;
            }
            RebuildSidebarCollections();
            ShowToast($"Removed '{group.Project.Name}' from sidebar.", "info");
        });
    }

    [RelayCommand]
    private void SelectProject(ProjectItem? project)
    {
        SelectedProject = project;
        if (project is not null)
        {
            project.LastOpenedAt = DateTimeOffset.UtcNow;
            _store.SaveProjects(_projects);
        }
    }

    [RelayCommand]
    private void SelectLocalHost()
    {
        SelectedHostMode = HostMode.Local;
        SelectedSshHost = null;
        _activeConversation.HostMode = HostMode.Local;
        _activeConversation.SshHostId = null;
        ShowToast("Switched to local computer.", "info");
    }

    [RelayCommand]
    private void SelectSshHost(SshHostConfig host)
    {
        SelectedHostMode = HostMode.Local;
        SelectedSshHost = null;
        _activeConversation.HostMode = HostMode.Local;
        _activeConversation.SshHostId = null;
        ShowToast($"Antigravity CLI (agy acp) runs locally only — SSH host '{host.Name}' is not supported for ACP turns.", "warn");
    }

    [RelayCommand]
    private async Task CheckoutBranchAsync(string branch)
    {
        if (SelectedProject is null || string.IsNullOrWhiteSpace(branch)) return;
        var (ok, msg) = await _git.CheckoutBranchAsync(SelectedProject.LocalPath, branch);
        if (ok)
        {
            ActiveBranchDisplay = branch;
            _activeConversation.GitBranch = branch;
            ShowToast($"Checked out '{branch}'.", "success");
        }
        else
        {
            ShowToast($"Git checkout failed: {msg}", "error");
        }
    }

    [RelayCommand]
    private async Task CreateWorktreeAsync()
    {
        if (SelectedProject is null || !IsActiveProjectGitRepo)
        {
            ShowToast("Worktrees are available for Git repositories.", "warn");
            return;
        }

        var (ok, wtPath, branch, msg) = await _git.CreateWorktreeAsync(SelectedProject.LocalPath);
        if (ok)
        {
            _activeConversation.WorktreePath = wtPath;
            _activeConversation.GitBranch = branch;
            ActiveBranchDisplay = branch;
            if (_activeConversation.Messages.Count > 0 || _conversations.Any(c => c.Id == _activeConversation.Id))
            {
                _store.SaveConversation(_activeConversation, touchTimestamp: false);
            }
            ShowToast(msg, "success");
        }
        else
        {
            ShowToast($"Worktree failed: {msg}", "error");
        }
    }

    [RelayCommand]
    private void OpenInIde()
    {
        var target = _activeConversation.WorktreePath ?? SelectedProject?.LocalPath ?? AppFolder;
        if (!Directory.Exists(target))
        {
            ShowToast("Target folder does not exist.", "warn");
            return;
        }

        var command = string.IsNullOrWhiteSpace(PreferredIdeCommand) ? "zed" : PreferredIdeCommand.Trim();
        var candidates = new List<string> { command };
        if (command.Equals("zed", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("zed.exe", StringComparison.OrdinalIgnoreCase))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed", "bin", "zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed", "Zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed Preview", "bin", "zed.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "Zed Preview", "Zed.exe"));
            }
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Path.IsPathRooted(candidate) && !File.Exists(candidate))
            {
                continue;
            }

            try
            {
                var psi = new ProcessStartInfo(candidate, $"\"{target}\"")
                {
                    UseShellExecute = true
                };
                if (candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    psi.CreateNoWindow = true;
                }
                Process.Start(psi);
                return;
            }
            catch
            {
                // Coba kandidat path berikutnya
            }
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
            ShowToast($"IDE '{command}' not found. Opened folder in Explorer.", "warn");
        }
        catch (Exception ex)
        {
            ShowToast($"Failed to open IDE: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DataFolder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, "error");
        }
    }

    [RelayCommand]
    private void ToggleProjectExpand(ProjectGroupViewModel group)
        => group.IsExpanded = !group.IsExpanded;

    [RelayCommand]
    private void ToggleProjectsSection()
        => IsProjectsSectionExpanded = !IsProjectsSectionExpanded;

    [RelayCommand]
    private void ToggleConversationsSection()
        => IsConversationsSectionExpanded = !IsConversationsSectionExpanded;

    [RelayCommand]
    private void OpenRenameConversation(ConversationListItemViewModel item)
    {
        _renameTarget = item.Record;
        RenameConversationTitle = item.Title;
        IsRenameModalOpen = true;
    }

    [RelayCommand]
    private void ConfirmRenameConversation()
    {
        if (_renameTarget is null)
        {
            IsRenameModalOpen = false;
            return;
        }

        var trimmed = RenameConversationTitle.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            ShowToast("Conversation title cannot be empty.", "warn");
            return;
        }

        _renameTarget.Title = trimmed;
        _store.SaveConversation(_renameTarget, touchTimestamp: false);
        IsRenameModalOpen = false;
        _renameTarget = null;
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        RebuildSidebarCollections();
        ShowToast("Conversation renamed.", "success");
    }

    [RelayCommand]
    private void CancelRenameConversation()
    {
        IsRenameModalOpen = false;
        _renameTarget = null;
    }

    [RelayCommand]
    private void ToggleSegmentExpand(AssistantSegmentViewModel seg)
        => seg.IsExpanded = !seg.IsExpanded;

    [RelayCommand]
    private void ToggleSegmentReasoning(AssistantSegmentViewModel seg)
        => seg.IsReasoningExpanded = !seg.IsReasoningExpanded;

    [RelayCommand]
    private void NewStandaloneConversation()
    {
        SelectedProject = null;
        NewConversation(null);
    }

    [RelayCommand]
    private void TogglePinProject(ProjectGroupViewModel group)
    {
        group.Project.IsPinned = !group.Project.IsPinned;
        group.IsPinned = group.Project.IsPinned;
        _store.SaveProjects(_projects);
        RebuildSidebarCollections();
    }

    [RelayCommand]
    private void TogglePinConversation(ConversationListItemViewModel item)
    {
        item.Record.IsPinned = !item.Record.IsPinned;
        item.IsPinned = item.Record.IsPinned;
        _store.SaveConversation(item.Record, touchTimestamp: false);
        RebuildSidebarCollections();
    }

    // ==================== Model & Permission Selection ====================

    [RelayCommand]
    private void SelectModel(ModelDescriptor model)
    {
        SelectModelWithEffort(model, GetModelEffort(model));
    }

    public void SelectModelWithEffort(ModelDescriptor model, ThinkingEffort effort)
    {
        var resolved = ModelEffortDetector.ResolveEffort(model, effort);
        var key = GetModelEffortKey(model);
        _settings.ModelEfforts[key] = resolved;
        SelectedProvider = _providers.FirstOrDefault(p => p.Id == model.ProviderId) ?? SelectedProvider;
        SelectedModel = model;
        SelectedThinkingEffort = resolved;

        _activeConversation.ProviderId = SelectedProvider?.Id;
        _activeConversation.ModelId = model.Id;
        _activeConversation.ThinkingEffort = resolved;
        _settings.DefaultProviderId = SelectedProvider?.Id;
        _settings.DefaultModelId = model.Id;
        // Penting: jangan menimpa _settings.DefaultThinkingEffort agar pilihan level satu model tidak mengubah model lainnya
        _store.SaveSettings(_settings);

        RefreshModelGroupSelectionState();
        OnPropertyChanged(nameof(ActiveModelLabel));
        OnPropertyChanged(nameof(ActiveModelIconName));
        OnPropertyChanged(nameof(ActiveModelIconBrush));
    }

    [RelayCommand]
    private void SetWorkspaceMode(string mode)
    {
        if (Enum.TryParse<WorkspaceMode>(mode, ignoreCase: true, out var parsed))
        {
            SelectedWorkspaceMode = parsed;
            _settings.DefaultWorkspaceMode = parsed;
            _store.SaveSettings(_settings);
        }
    }

    [RelayCommand]
    private void SetPermissionMode(string mode)
    {
        if (Enum.TryParse<PermissionMode>(mode, ignoreCase: true, out var parsed))
        {
            SelectedPermissionMode = parsed;
            _settings.DefaultPermissionMode = parsed;
            _store.SaveSettings(_settings);
        }
    }

    [RelayCommand]
    private void OpenSettings(string tab = "Providers")
    {
        SettingsTab = tab;
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private void CloseSettings() => IsSettingsOpen = false;

    [RelayCommand]
    private void OpenAbout() => IsAboutOpen = true;

    [RelayCommand]
    private void CloseAbout() => IsAboutOpen = false;

    [RelayCommand]
    private void ToggleSearch()
    {
        IsSearchOpen = !IsSearchOpen;
        if (IsSearchOpen) RebuildSearchResults();
    }

    // ==================== Context Attachments & Autocomplete ====================

    public void AttachFile(string fullPath)
    {
        if (!File.Exists(fullPath)) return;
        if (ImageAttachmentHelper.IsSupportedImageExtension(fullPath))
        {
            AttachImageFile(fullPath);
            return;
        }

        var preview = string.Empty;
        try
        {
            var fi = new FileInfo(fullPath);
            if (fi.Length > 0)
            {
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var probeBuf = new byte[(int)Math.Min(4096, fi.Length)];
                var probeRead = fs.Read(probeBuf, 0, probeBuf.Length);
                var isBinary = Array.IndexOf(probeBuf, (byte)0, 0, probeRead) >= 0;
                if (!isBinary)
                {
                    fs.Position = 0;
                    using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    var charBuf = new char[4001];
                    var charsRead = sr.ReadBlock(charBuf, 0, charBuf.Length);
                    preview = charsRead > 4000
                        ? new string(charBuf, 0, 4000) + "\n...[truncated]"
                        : new string(charBuf, 0, charsRead);
                }
            }
        }
        catch { }

        var att = new ContextAttachment
        {
            Kind = AttachmentKind.File,
            Label = Path.GetFileName(fullPath),
            Path = fullPath,
            ContentPreview = preview
        };
        Attachments.Add(new AttachmentViewModel(att, _store.Paths.DataDirectory));
        OnPropertyChanged(nameof(HasAttachments));
    }

    public void AttachClipboardImage(byte[] pngBytes, int width, int height)
    {
        try
        {
            var label = $"Screenshot {DateTimeOffset.Now:HH:mm:ss}.png";
            var att = ImageAttachmentHelper.SaveImageBytes(
                _store.Paths.DataDirectory,
                pngBytes,
                "image/png",
                label,
                width,
                height);
            Attachments.Add(new AttachmentViewModel(att, _store.Paths.DataDirectory));
            OnPropertyChanged(nameof(HasAttachments));
            var dims = width > 0 && height > 0 ? $" ({width}x{height})" : string.Empty;
            ShowToast($"Pasted screenshot{dims}.", "success");
        }
        catch (Exception ex)
        {
            _log.Error("Attachment", "Failed to save clipboard image", ex);
            ShowToast($"Failed to paste image: {ex.Message}", "error");
        }
    }

    public void AttachImageFile(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return;
            if (!ImageAttachmentHelper.IsSupportedImageExtension(fullPath))
            {
                ShowToast($"Unsupported image format: {Path.GetExtension(fullPath)}", "warn");
                return;
            }

            var fi = new FileInfo(fullPath);
            if (fi.Length > ImageAttachmentHelper.MaxImageBytes)
            {
                ShowToast($"Image exceeds {ImageAttachmentHelper.MaxImageBytes / (1024 * 1024)} MB limit ({ImageAttachmentHelper.FormatFileSize(fi.Length)}).", "warn");
                return;
            }

            var ext = Path.GetExtension(fullPath)?.ToLowerInvariant();
            var rawBytes = File.ReadAllBytes(fullPath);
            var width = 0;
            var height = 0;

            try
            {
                using var dimStream = new MemoryStream(rawBytes);
                using var bmp = new Bitmap(dimStream);
                width = bmp.PixelSize.Width;
                height = bmp.PixelSize.Height;

                // Konversi BMP ke PNG agar kompatibel dengan OpenAI, Anthropic, Gemini, dan Copilot ACP
                if (ext == ".bmp")
                {
                    using var pngStream = new MemoryStream();
                    bmp.Save(pngStream, PngBitmapEncoderOptions.Default);
                    var pngLabel = Path.ChangeExtension(Path.GetFileName(fullPath), ".png");
                    var bmpAtt = ImageAttachmentHelper.SaveImageBytes(
                        _store.Paths.DataDirectory,
                        pngStream.ToArray(),
                        "image/png",
                        pngLabel,
                        width,
                        height);
                    Attachments.Add(new AttachmentViewModel(bmpAtt, _store.Paths.DataDirectory));
                    OnPropertyChanged(nameof(HasAttachments));
                    ShowToast($"Attached image {pngLabel}.", "success");
                    return;
                }
            }
            catch
            {
                if (ext == ".bmp")
                {
                    ShowToast("Failed to convert BMP image to PNG.", "error");
                    return;
                }
            }

            var att = ImageAttachmentHelper.ImportImageFile(_store.Paths.DataDirectory, fullPath, width, height);
            Attachments.Add(new AttachmentViewModel(att, _store.Paths.DataDirectory));
            OnPropertyChanged(nameof(HasAttachments));
            ShowToast($"Attached image {att.Label}.", "success");
        }
        catch (Exception ex)
        {
            _log.Error("Attachment", "Failed to attach image file", ex);
            ShowToast($"Failed to attach image: {ex.Message}", "error");
        }
    }

    public void AttachFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath)) return;
        var att = new ContextAttachment
        {
            Kind = AttachmentKind.Folder,
            Label = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar)),
            Path = folderPath
        };
        Attachments.Add(new AttachmentViewModel(att, _store.Paths.DataDirectory));
        OnPropertyChanged(nameof(HasAttachments));
    }

    [RelayCommand]
    private async Task AttachGitDiffAsync()
    {
        if (SelectedProject is null)
        {
            ShowToast("Select a project first to attach Git diff.", "warn");
            return;
        }
        var (ok, diff) = await _git.GetDiffTextAsync(SelectedProject.LocalPath);
        if (!ok || string.IsNullOrWhiteSpace(diff))
        {
            ShowToast("No unstaged Git diff found.", "info");
            return;
        }
        var att = new ContextAttachment
        {
            Kind = AttachmentKind.Diff,
            Label = "Working Diff",
            Path = SelectedProject.LocalPath,
            ContentPreview = diff.Length > 6000 ? diff[..6000] + "\n...[truncated]" : diff
        };
        Attachments.Add(new AttachmentViewModel(att, _store.Paths.DataDirectory));
        OnPropertyChanged(nameof(HasAttachments));
        ShowToast("Attached active Git diff.", "success");
    }

    [RelayCommand]
    private void RemoveAttachment(AttachmentViewModel att)
    {
        Attachments.Remove(att);
        att.Dispose();
        OnPropertyChanged(nameof(HasAttachments));
    }

    private void ClearComposerAttachments()
    {
        foreach (var att in Attachments)
        {
            att.Dispose();
        }
        Attachments.Clear();
        OnPropertyChanged(nameof(HasAttachments));
    }

    [RelayCommand]
    private void OpenImagePreview(AttachmentViewModel? att)
    {
        if (att is null || !att.IsImage) return;
        if (string.IsNullOrWhiteSpace(att.FullPath) || !File.Exists(att.FullPath))
        {
            ShowToast("Image file is no longer available in data/attachments.", "warn");
            return;
        }

        try
        {
            var bytes = File.ReadAllBytes(att.FullPath);
            using var ms = new MemoryStream(bytes);
            var fullBitmap = new Bitmap(ms);
            PreviewImageBitmap?.Dispose();
            PreviewImageBitmap = fullBitmap;
            PreviewImageTitle = att.Label;
            PreviewImageSubtitle = att.MetadataText;
            IsImagePreviewOpen = true;
        }
        catch (Exception ex)
        {
            _log.Error("Attachment", "Failed to open image preview", ex);
            ShowToast($"Unable to preview image: {ex.Message}", "error");
        }
    }

    [RelayCommand]
    private void CloseImagePreview()
    {
        IsImagePreviewOpen = false;
        PreviewImageBitmap?.Dispose();
        PreviewImageBitmap = null;
        PreviewImageTitle = string.Empty;
        PreviewImageSubtitle = string.Empty;
    }

    [RelayCommand]
    private void InsertPrefix(string prefix)
    {
        if (!PromptText.EndsWith(' ') && PromptText.Length > 0) PromptText += " ";
        PromptText += prefix;
    }

    private void UpdateAutocomplete(string text)
    {
        AutocompleteSuggestions.Clear();
        if (string.IsNullOrEmpty(text))
        {
            IsAutocompleteOpen = false;
            return;
        }

        var lastToken = text.Split([' ', '\n', '\r'], StringSplitOptions.None).LastOrDefault() ?? string.Empty;
        if (lastToken.StartsWith('/'))
        {
            AutocompleteMode = "/";
            var cmds = new (string Cmd, string Desc, string Icon)[]
            {
                ("/rewind", "Rewind conversation & files to an earlier turn (Esc×2)", "refresh"),
                ("/undo", "Undo recent turn(s) — alias for /rewind", "refresh"),
                ("/clear", "Clear active conversation", "trash"),
                ("/diff", "Open Diff Review panel", "file-edit"),
                ("/git", "Attach active Git diff", "git-branch"),
                ("/usage", "View live Antigravity CLI quotas & token usage", "cpu"),
                ("/settings", "Open Antigravity CLI & workspace settings", "settings"),
                ("/review", "Ask AI to review code & find bugs", "search"),
                ("/help", "Show available slash commands", "info")
            };
            foreach (var c in cmds.Where(x => x.Cmd.StartsWith(lastToken, StringComparison.OrdinalIgnoreCase)))
            {
                AutocompleteSuggestions.Add(new AutocompleteSuggestion
                {
                    Kind = "/",
                    Title = c.Cmd,
                    Subtitle = c.Desc,
                    InsertValue = c.Cmd,
                    IconName = c.Icon
                });
            }
            IsAutocompleteOpen = AutocompleteSuggestions.Count > 0;
        }
        else if (lastToken.StartsWith('@') && SelectedProject is not null && Directory.Exists(SelectedProject.LocalPath))
        {
            AutocompleteMode = "@";
            var filter = lastToken[1..];
            var files = WorkspaceTools.EnumerateWorkspaceFiles(SelectedProject.LocalPath)
                .Select(f => (Full: f, Rel: Path.GetRelativePath(SelectedProject.LocalPath, f).Replace('\\', '/')))
                .Where(x => string.IsNullOrEmpty(filter) || x.Rel.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .Take(10);

            foreach (var f in files)
            {
                AutocompleteSuggestions.Add(new AutocompleteSuggestion
                {
                    Kind = "@",
                    Title = Path.GetFileName(f.Full),
                    Subtitle = f.Rel,
                    InsertValue = $"@{f.Rel}",
                    FullPath = f.Full,
                    IconName = "file"
                });
            }
            IsAutocompleteOpen = AutocompleteSuggestions.Count > 0;
        }
        else
        {
            IsAutocompleteOpen = false;
        }
    }

    [RelayCommand]
    private void ApplySuggestion(AutocompleteSuggestion suggestion)
    {
        var idx = PromptText.LastIndexOfAny([' ', '\n', '\r']);
        PromptText = idx >= 0
            ? PromptText[..(idx + 1)] + suggestion.InsertValue + " "
            : suggestion.InsertValue + " ";

        if (suggestion.Kind == "@" && !string.IsNullOrWhiteSpace(suggestion.FullPath))
        {
            AttachFile(suggestion.FullPath);
        }
        IsAutocompleteOpen = false;
    }

    // ==================== Chat Send / Streaming / Approval ====================

    [RelayCommand]
    private void UseStarterPrompt(string prompt)
    {
        if (prompt == "SETTINGS")
        {
            OpenSettings("Providers");
            return;
        }
        PromptText = prompt;
        _ = SendMessageAsync();
    }

    [RelayCommand]
    private async Task SendMessageAsync()
    {
        var input = PromptText.Trim();
        if (string.IsNullOrEmpty(input) && Attachments.Count == 0) return;

        if (IsGenerating || _isTurnActive) return;

        // Tangani slash commands lokal
        if (input.StartsWith('/'))
        {
            if (await HandleSlashCommandAsync(input))
            {
                PromptText = string.Empty;
                IsAutocompleteOpen = false;
                return;
            }
            if (IsGenerating || _isTurnActive) return;
        }

        if (SelectedProvider is null || SelectedModel is null)
        {
            ShowToast("Antigravity CLI model is not initialized. Check Settings -> Antigravity CLI.", "warn");
            OpenSettings("Providers");
            return;
        }

        if (!IsAgyCliInstalled)
        {
            IsAgySetupBannerDismissed = false;
            ShowToast("Antigravity CLI (agy) is not installed yet. Click Install Antigravity CLI to set it up in-app.", "warn");
            OpenSettings("Providers");
            return;
        }

        if (!IsAgyReadyForChat)
        {
            IsAgySetupBannerDismissed = false;
            var msg = IsGeminiApiKeyAuthMode
                ? "Configure your Gemini API Key in Settings -> Antigravity CLI first."
                : "Sign in to Antigravity CLI first (or switch to Gemini API Key in Settings).";
            ShowToast(msg, "warn");
            OpenSettings("Providers");
            return;
        }

        var userMsg = new ChatMessage
        {
            Role = "user",
            Content = input,
            Attachments = [.. Attachments.Select(a => a.Model)],
            Timestamp = DateTimeOffset.UtcNow
        };
        ClearComposerAttachments();

        PromptText = string.Empty;
        IsAutocompleteOpen = false;

        var targetConversation = _activeConversation;
        var targetProvider = SelectedProvider;
        var targetModel = SelectedModel;

        if (targetConversation.Messages.Count == 0)
        {
            var titleSource = !string.IsNullOrWhiteSpace(input)
                ? input
                : userMsg.Attachments.FirstOrDefault()?.Label ?? "New Conversation";
            targetConversation.Title = titleSource.Length > 42 ? titleSource[..42] + "..." : titleSource;
            if (!_conversations.Any(c => c.Id == targetConversation.Id))
            {
                _conversations.Insert(0, targetConversation);
            }
        }

        // Rampingkan jendela UI bila user sebelumnya sempat memuat banyak pesan lama lalu mengirim prompt baru
        TrimMessageWindowIfNeeded(isAutoScrollPinned: true, forceToTarget: true);

        targetConversation.Messages.Add(userMsg);
        Messages.Add(new ChatMessageViewModel(userMsg, _store.Paths.DataDirectory));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));

        var assistantPlaceholder = new ChatMessage
        {
            Role = "assistant",
            ModelDisplay = targetModel.DisplayName,
            ProviderName = targetProvider.Name,
            Timestamp = DateTimeOffset.UtcNow
        };
        var assistantVm = new ChatMessageViewModel(assistantPlaceholder, _store.Paths.DataDirectory)
        {
            IsStreaming = true,
            IsTimelineExpanded = false
        };
        Messages.Add(assistantVm);
        ScrollToBottomRequested?.Invoke(true);

        _isTurnActive = true;
        IsStopping = false;
        IsGenerating = true;
        using var turnCts = new CancellationTokenSource();
        _generationCts = turnCts;

        var liveSw = Stopwatch.StartNew();
        var liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        liveTimer.Tick += (_, _) =>
        {
            if (assistantVm.IsStreaming)
            {
                assistantVm.TickStreamingDuration(liveSw.Elapsed.TotalSeconds);
            }
        };
        liveTimer.Start();

        var workspaceRoot = targetConversation.WorktreePath ?? SelectedProject?.LocalPath ?? string.Empty;
        var deltaBuffer = new StreamingDeltaBuffer();

        void ApplyChunksOnUi(IReadOnlyList<(bool IsReasoning, string Delta)> chunks)
        {
            if (chunks.Count == 0) return;

            foreach (var (isReasoning, chunkText) in chunks)
            {
                if (isReasoning)
                {
                    assistantVm.AppendStreamingReasoning(chunkText);
                }
                else
                {
                    assistantVm.AppendStreamingText(chunkText);
                }
            }

            if (ReferenceEquals(_activeConversation, targetConversation))
            {
                ScrollToBottomRequested?.Invoke(false);
            }
        }

        void DrainSmoothFrameOnUi()
        {
            if (!deltaBuffer.HasPending) return;
            ApplyChunksOnUi(deltaBuffer.TakeAdaptiveFrame());
        }

        void FlushBufferedDeltasOnUi() => ApplyChunksOnUi(deltaBuffer.Drain());

        // Pacer adaptif 60 FPS agar token streaming yang tiba terputus-putus tetap mengalir halus
        var streamPacerTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(16),
            DispatcherPriority.Render,
            (_, _) => DrainSmoothFrameOnUi());
        streamPacerTimer.Start();

        try
        {
            var runCtx = new AgentRunContext
            {
                Provider = targetProvider,
                ModelId = targetModel.Id,
                ModelDescriptor = targetModel,
                ThinkingEffort = SelectedThinkingEffort,
                WorkspaceMode = SelectedWorkspaceMode,
                History = [.. targetConversation.Messages],
                WorkspaceRoot = workspaceRoot,
                DataDirectory = _store.Paths.DataDirectory,
                HostMode = SelectedHostMode,
                SshHost = SelectedSshHost,
                PermissionMode = SelectedPermissionMode,
                EnabledPlugins = [.. _plugins.Where(p => p.Enabled)],
                SystemPromptOverride = SystemPromptOverride,
                MaxSteps = MaxAgentSteps,
                SessionApprovedTools = _sessionApprovedTools,
                OnTextDelta = delta => deltaBuffer.AppendText(delta),
                OnReasoningDelta = delta => deltaBuffer.AppendReasoning(delta),
                OnStepUpdated = step => Dispatcher.UIThread.Post(() =>
                {
                    FlushBufferedDeltasOnUi();
                    assistantVm.UpsertStreamingStep(step);
                    if (ReferenceEquals(_activeConversation, targetConversation)) ScrollToBottomRequested?.Invoke(false);
                }),
                OnDiffRecorded = diff => Dispatcher.UIThread.Post(() =>
                {
                    FlushBufferedDeltasOnUi();
                    assistantVm.UpsertFileDiff(diff);
                    if (ReferenceEquals(_activeConversation, targetConversation))
                    {
                        UpsertSessionDiff(diff);
                        SelectedDiffFile = diff;
                        ScrollToBottomRequested?.Invoke(false);
                    }
                    assistantVm.RefreshComputed();
                }),
                OnApprovalRequested = (req, ct) => RequestUserApprovalAsync(req, ct)
            };

            var completed = await _orchestrator.RunTurnAsync(runCtx, turnCts.Token);
            assistantPlaceholder.Content = completed.Content;
            assistantPlaceholder.ReasoningContent = completed.ReasoningContent;
            assistantPlaceholder.Steps = completed.Steps;
            assistantPlaceholder.FileDiffs = completed.FileDiffs;
            assistantPlaceholder.DurationSeconds = completed.DurationSeconds;
            assistantPlaceholder.Usage = completed.Usage;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                streamPacerTimer.Stop();
                FlushBufferedDeltasOnUi();
                assistantVm.DurationSeconds = completed.DurationSeconds;
                assistantVm.FinishStreaming(assistantPlaceholder);
                if (completed.Usage is not null && completed.Usage.TotalTokens > 0)
                {
                    assistantVm.UsageText = $"{completed.Usage.TotalTokens:N0} tok" +
                                            (completed.Usage.EstimatedCostUsd > 0 ? $" · ${completed.Usage.EstimatedCostUsd:0.0000}" : string.Empty);
                }
                assistantVm.RefreshComputed();
                if (ReferenceEquals(_activeConversation, targetConversation)) ScrollToBottomRequested?.Invoke(false);
            });

            var summary = string.IsNullOrWhiteSpace(completed.Content)
                ? $"Completed in {completed.DurationSeconds:0.#}s."
                : completed.Content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Task completed.";
            DesktopNotificationRequested?.Invoke(
                $"Agent Finished ({targetModel.DisplayName})",
                summary,
                DesktopNotificationKind.AgentCompleted,
                false);
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    streamPacerTimer.Stop();
                    FlushBufferedDeltasOnUi();
                    if (string.IsNullOrWhiteSpace(assistantVm.Content))
                    {
                        assistantVm.AppendStreamingText("_Generation cancelled._");
                    }
                    assistantVm.FinishStreaming(assistantPlaceholder);
                    if (ReferenceEquals(_activeConversation, targetConversation)) ScrollToBottomRequested?.Invoke(false);
                });
            }
        }
        catch (Exception ex)
        {
            _log.Error("Chat", "Turn execution failed", ex);
            if (Volatile.Read(ref _disposed) == 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    streamPacerTimer.Stop();
                    FlushBufferedDeltasOnUi();
                    assistantVm.AppendStreamingText($"\n\n> **Error:** {ex.Message}");
                    assistantVm.FinishStreaming(assistantPlaceholder);
                    if (ReferenceEquals(_activeConversation, targetConversation)) ScrollToBottomRequested?.Invoke(false);
                    ShowToast($"Error: {ex.Message}", "error");
                });
            }
        }
        finally
        {
            streamPacerTimer.Stop();
            liveTimer.Stop();
            liveSw.Stop();
            if (ReferenceEquals(_generationCts, turnCts))
            {
                _generationCts = null;
                _isTurnActive = false;
                IsStopping = false;
                IsGenerating = false;
                PendingApproval = null;
            }
            // Cek keberadaan percakapan agar percakapan yang dihapus saat streaming tidak hidup kembali di disk
            var stillExists = _conversations.Any(c => c.Id == targetConversation.Id);
            if (stillExists)
            {
                targetConversation.Messages.Add(assistantPlaceholder);
                _store.SaveConversation(targetConversation);
            }
            if (Volatile.Read(ref _disposed) == 0)
            {
                RebuildSidebarCollections();
                if (ReferenceEquals(_activeConversation, targetConversation))
                {
                    UpdateContextRing();
                    TurnCompletedTrimRequested?.Invoke();
                }
                RefreshUsageSummary();
                _ = RefreshAgyQuotaAsync(force: true);
            }
        }
    }

    [RelayCommand]
    private void StopGeneration()
    {
        var cts = _generationCts;
        if (cts is not null)
        {
            IsStopping = true;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        else
        {
            _isTurnActive = false;
            IsStopping = false;
            IsGenerating = false;
        }

        if (PendingApproval is { } pa)
        {
            pa.Tcs.TrySetResult(ToolApprovalDecision.Deny);
            PendingApproval = null;
        }
    }

    private async Task<ToolApprovalDecision> RequestUserApprovalAsync(ToolApprovalRequest req, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            return ToolApprovalDecision.Deny;
        }

        var vm = new PendingApprovalViewModel
        {
            ToolName = req.ToolName,
            ArgumentsPreview = req.ArgumentsPreview,
            RiskLabel = req.RiskLevel.ToString()
        };

        using var reg = ct.Register(() => vm.Tcs.TrySetResult(ToolApprovalDecision.Deny));

        var shown = false;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                vm.Tcs.TrySetResult(ToolApprovalDecision.Deny);
                return;
            }
            PendingApproval = vm;
            shown = true;
            ScrollToBottomRequested?.Invoke(false);
        });

        if (shown && !ct.IsCancellationRequested && !vm.Tcs.Task.IsCompleted)
        {
            DesktopNotificationRequested?.Invoke(
                "Approval Required",
                $"{req.ToolName} requires your review.",
                DesktopNotificationKind.ApprovalRequired,
                false);
        }

        var decision = await vm.Tcs.Task;
        if (shown && Volatile.Read(ref _disposed) == 0)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(PendingApproval, vm))
                {
                    PendingApproval = null;
                }
            });
        }
        return decision;
    }

    [RelayCommand]
    private void ApproveTool() => PendingApproval?.Tcs.TrySetResult(ToolApprovalDecision.Approve);

    [RelayCommand]
    private void ApproveToolSession() => PendingApproval?.Tcs.TrySetResult(ToolApprovalDecision.ApproveSession);

    [RelayCommand]
    private void DenyTool() => PendingApproval?.Tcs.TrySetResult(ToolApprovalDecision.Deny);

    private async Task<bool> HandleSlashCommandAsync(string cmd)
    {
        var parts = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var lower = parts[0].ToLowerInvariant();
        switch (lower)
        {
            case "/rewind":
            case "/undo":
                var stepsBack = parts.Length >= 2 && int.TryParse(parts[1], out var n) && n > 0 ? n : 1;
                OpenRewindModalCore(targetMessage: null, stepsBackFromLatest: stepsBack);
                return true;
            case "/clear":
                NewConversation();
                return true;
            case "/diff":
                RightPanelTab = "Diff";
                IsRightPanelVisible = true;
                return true;
            case "/git":
                await AttachGitDiffAsync();
                return true;
            case "/usage":
                OpenSettings("Usage");
                return true;
            case "/settings":
                OpenSettings("Providers");
                return true;
            case "/review":
                PromptText = "Review the current project changes and code for bugs, security risks, and maintainability issues.";
                return false;
            case "/help":
                ShowToast("Commands: /rewind /undo /clear /diff /git /usage /settings /review /help", "info");
                return true;
            default:
                return false;
        }
    }

    [RelayCommand]
    private void OpenRewindModal(ChatMessageViewModel? targetMessage = null)
        => OpenRewindModalCore(targetMessage, stepsBackFromLatest: 1);

    private void OpenRewindModalCore(ChatMessageViewModel? targetMessage, int stepsBackFromLatest)
    {
        if (IsGenerating || _isTurnActive)
        {
            ShowToast("Stop the current response before rewinding.", "warn");
            return;
        }

        var checkpoints = ConversationRewindHelper.BuildCheckpoints(_activeConversation);
        if (checkpoints.Count == 0)
        {
            ShowToast("No earlier turns to rewind in this conversation.", "info");
            return;
        }

        RewindCheckpoints.Clear();
        foreach (var cp in checkpoints)
        {
            RewindCheckpoints.Add(new RewindCheckpointViewModel(cp));
        }

        RewindCheckpointViewModel? preselected = null;
        if (targetMessage is not null)
        {
            var userIdx = ConversationRewindHelper.FindPrecedingUserMessageIndex(_activeConversation, targetMessage.Model.Id);
            if (userIdx >= 0)
            {
                preselected = RewindCheckpoints.FirstOrDefault(c => c.MessageIndex == userIdx);
            }
        }

        if (preselected is null)
        {
            var idx = Math.Clamp(stepsBackFromLatest - 1, 0, RewindCheckpoints.Count - 1);
            preselected = RewindCheckpoints[idx];
        }

        SelectedRewindCheckpoint = preselected;
        RewindRestoreFiles = preselected.RevertibleFileCount > 0;
        IsRewindModalOpen = true;
        OnPropertyChanged(nameof(CanConfirmRewind));
    }

    [RelayCommand]
    private void SelectRewindCheckpoint(RewindCheckpointViewModel? item)
    {
        if (item is null) return;
        SelectedRewindCheckpoint = item;
        if (item.RevertibleFileCount == 0)
        {
            RewindRestoreFiles = false;
        }
    }

    [RelayCommand]
    private void CancelRewind()
    {
        IsRewindModalOpen = false;
    }

    [RelayCommand]
    private void ConfirmRewind()
    {
        if (SelectedRewindCheckpoint is not { } selected)
        {
            IsRewindModalOpen = false;
            return;
        }

        if (IsGenerating || _isTurnActive)
        {
            ShowToast("Stop the current response before rewinding.", "warn");
            return;
        }

        var previousDraft = PromptText;
        var shouldRestoreFiles = RewindRestoreFiles && selected.RevertibleFileCount > 0;
        var workspaceRoot = !string.IsNullOrWhiteSpace(_activeConversation.WorktreePath) && Directory.Exists(_activeConversation.WorktreePath)
            ? _activeConversation.WorktreePath
            : SelectedProject?.LocalPath;

        var result = ConversationRewindHelper.Rewind(
            _activeConversation,
            selected.MessageIndex,
            revertWorkspaceFiles: shouldRestoreFiles,
            workspaceRoot: workspaceRoot);

        if (!result.Success)
        {
            // Pulihkan draf prompt jika rewind gagal
            PromptText = previousDraft;
            ShowToast($"Rewind failed: {result.Error}", "error");
            return;
        }

        IsRewindModalOpen = false;

        // Sinkronkan ulang koleksi UI pesan (dengan sliding window) & diff sesi
        PopulateWindowedMessages(_activeConversation);
        SelectedDiffFile = SessionDiffFiles.LastOrDefault();
        OnPropertyChanged(nameof(HasSessionDiffs));

        // Pulihkan teks & lampiran prompt dari turn yang di-rewind ke composer agar siap diedit & dikirim ulang
        ClearComposerAttachments();
        foreach (var att in result.RestoredAttachments)
        {
            Attachments.Add(new AttachmentViewModel(att, _store.Paths.DataDirectory));
        }
        OnPropertyChanged(nameof(HasAttachments));
        PromptText = result.RestoredPrompt;

        if (_conversations.Any(c => c.Id == _activeConversation.Id))
        {
            _store.SaveConversation(_activeConversation);
        }

        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(GreetingText));
        OnPropertyChanged(nameof(BreadcrumbText));
        OnPropertyChanged(nameof(HasBreadcrumb));
        UpdateContextRing();
        RebuildSidebarCollections();
        ScrollToBottomRequested?.Invoke(true);

        var summaryParts = new List<string>
        {
            $"Rewound {result.RemovedMessageCount} {(result.RemovedMessageCount == 1 ? "message" : "messages")}"
        };
        if (result.RestoredFilesCount > 0)
        {
            summaryParts.Add($"restored {result.RestoredFilesCount} {(result.RestoredFilesCount == 1 ? "file" : "files")}");
        }
        if (result.DeletedFilesCount > 0)
        {
            summaryParts.Add($"removed {result.DeletedFilesCount} new {(result.DeletedFilesCount == 1 ? "file" : "files")}");
        }
        if (result.SkippedBinaryCount > 0)
        {
            summaryParts.Add($"{result.SkippedBinaryCount} binary skipped");
        }
        if (result.FailedFiles.Count > 0)
        {
            summaryParts.Add($"{result.FailedFiles.Count} file rollback error(s)");
            _log.Warn("Rewind", $"Some files could not be restored: {string.Join("; ", result.FailedFiles)}");
        }

        ShowToast(string.Join(" · ", summaryParts) + ".", result.FailedFiles.Count > 0 ? "warn" : "success");
    }

    [RelayCommand]
    private void OpenDiffReview(ChatMessageViewModel? msg = null)
    {
        if (msg is not null && msg.FileDiffs.Count > 0)
        {
            var latest = msg.FileDiffs.Last();
            UpsertSessionDiff(latest);
            SelectedDiffFile = latest;
        }
        RightPanelTab = "Diff";
        IsRightPanelVisible = true;
        _settings.RightPanelVisible = true;
        _store.SaveSettings(_settings);
    }

    [RelayCommand]
    private void ToggleDiffList(ChatMessageViewModel msg)
        => msg.IsDiffListExpanded = !msg.IsDiffListExpanded;

    [RelayCommand]
    private void OpenDiffFile(FileDiffItemViewModel? item)
    {
        if (item is null) return;
        UpsertSessionDiff(item.Record);
        SelectedDiffFile = item.Record;
        RightPanelTab = "Diff";
        IsRightPanelVisible = true;
        _settings.RightPanelVisible = true;
        _store.SaveSettings(_settings);
    }

    [RelayCommand]
    private void RevertSelectedDiff()
    {
        if (SelectedDiffFile is null || SelectedProject is null) return;
        var targetRoot = !string.IsNullOrWhiteSpace(_activeConversation.WorktreePath) && Directory.Exists(_activeConversation.WorktreePath)
            ? _activeConversation.WorktreePath
            : SelectedProject.LocalPath;
        var relPath = SelectedDiffFile.RelativePath;
        AskConfirm("Revert File Changes", $"Discard uncommitted Git changes in \"{relPath}\"?", () =>
        {
            _ = ExecuteRevertDiffAsync(targetRoot, relPath);
        });
    }

    private async Task ExecuteRevertDiffAsync(string repoPath, string relativePath)
    {
        var (ok, msg) = await _git.RevertFileAsync(repoPath, relativePath);
        ShowToast(msg, ok ? "success" : "error");
    }

    [RelayCommand]
    private void ToggleTimeline(ChatMessageViewModel msg)
        => msg.IsTimelineExpanded = !msg.IsTimelineExpanded;

    [RelayCommand]
    private void ToggleReasoning(ChatMessageViewModel msg)
        => msg.IsReasoningExpanded = !msg.IsReasoningExpanded;

    [RelayCommand]
    private void ToggleStepDetails(AgentStepViewModel step)
        => step.IsExpanded = !step.IsExpanded;

    [RelayCommand]
    private void SetMessageFeedback(object? parameter)
    {
        if (parameter is string str)
        {
            var parts = str.Split('|');
            if (parts.Length == 2 && Enum.TryParse<MessageFeedback>(parts[1], out var fb))
            {
                var target = Messages.FirstOrDefault(m => m.Model.Id == parts[0]);
                if (target is not null)
                {
                    target.Feedback = target.Feedback == fb ? MessageFeedback.None : fb;
                    target.Model.Feedback = target.Feedback;
                    _store.SaveConversation(_activeConversation);
                }
            }
        }
    }

    [RelayCommand]
    private void ForkConversation(ChatMessageViewModel msg)
    {
        var idx = _activeConversation.Messages.IndexOf(msg.Model);
        if (idx < 0) return;
        var clonedMessages = JsonSerializer.Deserialize<List<ChatMessage>>(
            JsonSerializer.Serialize(_activeConversation.Messages.Take(idx + 1).ToList())) ?? [];
        var forked = new ConversationRecord
        {
            ProjectId = _activeConversation.ProjectId,
            Title = $"{_activeConversation.Title} (fork)",
            HostMode = _activeConversation.HostMode,
            SshHostId = _activeConversation.SshHostId,
            GitBranch = _activeConversation.GitBranch,
            ProviderId = _activeConversation.ProviderId,
            ModelId = _activeConversation.ModelId,
            PermissionMode = _activeConversation.PermissionMode,
            Messages = clonedMessages
        };
        _conversations.Insert(0, forked);
        _store.SaveConversation(forked);
        LoadConversationIntoView(forked);
        ShowToast("Conversation forked.", "success");
    }

    public string ExportConversationMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {_activeConversation.Title}");
        sb.AppendLine();
        foreach (var m in _activeConversation.Messages)
        {
            sb.AppendLine($"## {(m.Role == "user" ? "User" : $"Assistant ({m.ModelDisplay})")}");
            sb.AppendLine();
            sb.AppendLine(m.Content);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private void UpdateContextRing()
    {
        var estTokens = TokenCounterService.CountConversationTokens(_activeConversation, PromptText);
        var window = SelectedModel?.ContextWindow > 0 ? SelectedModel.ContextWindow : 128_000;
        ContextUsageRatio = Math.Clamp((double)estTokens / window, 0, 1);
        var prefix = TokenCounterService.IsUsingAccurateTokenizer ? "" : "~";
        ContextUsageTooltip = $"Context: {prefix}{estTokens:N0} / {window:N0} tokens";
    }

    // ==================== Antigravity CLI (agy) Configuration Commands ====================

    private void PersistAgySettingsFromVm()
    {
        _settings.AgyExecutablePath = AgyExecutablePath.Trim().Trim('"');
        _settings.AgyAuthMode = AgyAuthMode;
        _settings.GeminiBaseUrl = GeminiBaseUrl.Trim();
        _settings.AgyUseSandbox = AgyUseSandbox;
        _settings.AgyDisableTelemetry = AgyDisableTelemetry;

        if (!string.IsNullOrWhiteSpace(GeminiApiKeyInput))
        {
            _settings.EncryptedGeminiApiKey = DpapiSecretStore.Encrypt(GeminiApiKeyInput.Trim());
            GeminiApiKeyInput = string.Empty;
        }

        HasSavedGeminiApiKey = _settings.HasGeminiApiKey;
        _store.SaveSettings(_settings);
    }

    [RelayCommand]
    private async Task SetAgyAuthModeAsync(string mode)
    {
        if (!Enum.TryParse<AgyAuthMode>(mode, ignoreCase: true, out var parsed) || parsed == AgyAuthMode)
        {
            return;
        }

        AgyAuthMode = parsed;
        PersistAgySettingsFromVm();
        await RefreshAgyStatusAsync();

        if (IsAgyCliInstalled && IsAgyReadyForChat)
        {
            await SyncAgyModelsAsync();
            if (IsGoogleAccountAuthMode)
            {
                _ = RefreshAgyQuotaAsync(force: true);
            }
            else
            {
                ClearQuotaDisplayState(
                    planLabel: "Gemini API Key",
                    summary: "Billed to your Gemini Developer API key (view usage in Google AI Studio).",
                    percentText: "API Key");
            }
        }
    }

    [RelayCommand]
    private async Task ClearGeminiApiKeyAsync()
    {
        _settings.EncryptedGeminiApiKey = string.Empty;
        GeminiApiKeyInput = string.Empty;
        HasSavedGeminiApiKey = false;
        _store.SaveSettings(_settings);
        await RefreshAgyStatusAsync();
        ShowToast("Cleared saved Gemini API key.", "info");
    }

    [RelayCommand]
    private async Task SaveAgySettingsAsync()
    {
        var previousMode = _settings.AgyAuthMode;
        var enteredKey = !string.IsNullOrWhiteSpace(GeminiApiKeyInput);
        PersistAgySettingsFromVm();
        await RefreshAgyStatusAsync();
        ShowToast("Saved Antigravity CLI settings.", "success");

        if (IsAgyCliInstalled && IsAgyReadyForChat && (enteredKey || previousMode != AgyAuthMode))
        {
            _ = SyncAgyModelsAsync();
        }
    }

    [RelayCommand]
    private async Task TestAgyConnectionAsync()
    {
        if (IsTestingAgyConnection) return;
        IsTestingAgyConnection = true;
        AgyTestStatusText = "Testing Antigravity CLI...";
        try
        {
            PersistAgySettingsFromVm();

            var (ok, msg) = await _router.TestConnectionAsync(_settings);
            AgyTestStatusText = msg;
            await RefreshAgyStatusAsync();
            ShowToast(msg, ok ? "success" : "warn");
        }
        catch (Exception ex)
        {
            AgyTestStatusText = ex.Message;
            ShowToast($"Test failed: {ex.Message}", "error");
        }
        finally
        {
            IsTestingAgyConnection = false;
        }
    }

    [RelayCommand]
    private async Task SyncAgyModelsAsync()
    {
        if (IsSyncingAgyModels) return;
        var agyProvider = _providers.FirstOrDefault() ?? WorkspaceStore.CreateDefaultProviders()[0];
        if (!_providers.Contains(agyProvider)) _providers.Add(agyProvider);

        IsSyncingAgyModels = true;
        AgyTestStatusText = "Syncing models from agy acp...";
        try
        {
            PersistAgySettingsFromVm();

            var models = await _router.RefreshModelsAsync(agyProvider, _settings, SelectedProject?.LocalPath);
            _store.SaveProviders(_providers);
            if (IsGeminiApiKeyAuthMode)
            {
                AgyPlanLabel = "Gemini API Key";
            }
            else if (!string.IsNullOrWhiteSpace(_settings.AgyPlanLabel))
            {
                AgyPlanLabel = _settings.AgyPlanLabel;
            }
            RebuildProviderCollections();
            AgyTestStatusText = $"Synced {models.Count} models from Antigravity CLI ({(IsGeminiApiKeyAuthMode ? "Gemini API Key" : "Google Account")}).";
            ShowToast(AgyTestStatusText, "success");
        }
        catch (AgyAuthenticationRequiredException)
        {
            if (IsGoogleAccountAuthMode)
            {
                IsAgyAuthenticated = false;
                AgyAuthStatusText = "Not signed in";
                AgyTestStatusText = "Sign in to Antigravity CLI first, then sync models.";
            }
            else
            {
                AgyAuthStatusText = "Gemini API Key required";
                AgyTestStatusText = "Save a valid Gemini API Key first, then sync models.";
            }
            ShowToast(AgyTestStatusText, "warn");
        }
        catch (Exception ex)
        {
            AgyTestStatusText = ex.Message;
            ShowToast($"Model sync failed: {ex.Message}", "error");
        }
        finally
        {
            IsSyncingAgyModels = false;
        }
    }

    [RelayCommand]
    private void DismissAgySetupBanner() => IsAgySetupBannerDismissed = true;

    // ==================== General Settings & Usage ====================

    [RelayCommand]
    private void SaveGeneralSettings()
    {
        _settings.DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? "AKZ" : DisplayName.Trim();
        _settings.PreferredIdeCommand = string.IsNullOrWhiteSpace(PreferredIdeCommand) ? "zed" : PreferredIdeCommand.Trim();
        _settings.ForceSmoothAnimations = ForceSmoothAnimations;
        _settings.ReducedMotion = ReducedMotion;
        _settings.AutoCheckUpdates = AutoCheckUpdates;
        _settings.EnableDesktopNotifications = EnableDesktopNotifications;
        _settings.EnableNotificationSound = EnableNotificationSound;
        _settings.NotifyOnlyWhenUnfocused = NotifyOnlyWhenUnfocused;
        _settings.MaxAgentSteps = Math.Clamp(MaxAgentSteps, 1, 30);
        _settings.SystemPromptOverride = SystemPromptOverride;
        _store.SaveSettings(_settings);
        OnPropertyChanged(nameof(GreetingText));
        ShowToast("Settings saved.", "success");
    }

    [RelayCommand]
    private void TestDesktopNotification()
    {
        DesktopNotificationRequested?.Invoke(
            "AgyDesk — Test Notification",
            "Windows native notification and custom sound are working.",
            DesktopNotificationKind.Test,
            true);
        ShowToast("Sent test Windows notification.", "info");
    }

    private void RefreshUsageSummary()
    {
        var usage = _store.LoadUsage();
        UsageEntries.Clear();
        foreach (var e in usage.Entries.OrderByDescending(x => x.LastUsedAt))
        {
            UsageEntries.Add(e);
        }
        TotalUsageRequests = usage.TotalRequests;
        TotalUsageTokens = usage.TotalTokens;
        TotalUsageCostText = $"${usage.TotalEstimatedCostUsd:0.0000}";

        HoverUsageItems.Clear();
        var maxTokens = Math.Max(1L, usage.Entries.GroupBy(e => e.ProviderId).Select(g => g.Sum(x => x.TotalTokens)).DefaultIfEmpty(0).Max());
        foreach (var provider in _providers.Where(p => p.Enabled))
        {
            var providerEntries = usage.Entries.Where(e => e.ProviderId.Equals(provider.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            var reqs = providerEntries.Sum(e => (long)e.Requests);
            var toks = providerEntries.Sum(e => e.TotalTokens);
            var cost = providerEntries.Sum(e => e.EstimatedCostUsd);
            HoverUsageItems.Add(new ProviderUsageHoverItem
            {
                ProviderName = provider.Name,
                RequestsText = $"{reqs:N0} req",
                TokensText = $"{toks:N0} tok",
                CostText = $"${cost:0.0000}",
                UsageRatio = toks <= 0 ? 0 : Math.Clamp((double)toks / maxTokens, 0.04, 1.0)
            });
        }
    }

    [RelayCommand]
    private void ResetUsageStats()
    {
        AskConfirm("Reset Usage Stats", "Clear local token & cost usage history?", () =>
        {
            _store.SaveUsage(new UsageSummary());
            RefreshUsageSummary();
            ShowToast("Usage stats reset.", "info");
        });
    }

    // ==================== SSH Hosts Commands ====================

    [RelayCommand]
    private void AddSshHost()
    {
        if (string.IsNullOrWhiteSpace(NewSshName) || string.IsNullOrWhiteSpace(NewSshHost))
        {
            ShowToast("SSH name and host are required.", "warn");
            return;
        }
        var cfg = new SshHostConfig
        {
            Name = NewSshName.Trim(),
            Host = NewSshHost.Trim(),
            Port = NewSshPort <= 0 ? 22 : NewSshPort,
            Username = NewSshUser.Trim(),
            IdentityFile = NewSshKeyFile.Trim(),
            DefaultRemotePath = string.IsNullOrWhiteSpace(NewSshRemotePath) ? "~" : NewSshRemotePath.Trim()
        };
        _sshHosts.Add(cfg);
        _store.SaveSshHosts(_sshHosts);
        if (!_projects.Any(p => p.HostMode == HostMode.Ssh && p.SshHostId == cfg.Id))
        {
            _projects.Add(new ProjectItem
            {
                Name = cfg.Name,
                LocalPath = cfg.DefaultRemotePath,
                HostMode = HostMode.Ssh,
                SshHostId = cfg.Id,
                LastOpenedAt = DateTimeOffset.UtcNow
            });
            _store.SaveProjects(_projects);
        }
        NewSshName = NewSshHost = NewSshUser = NewSshKeyFile = string.Empty;
        NewSshPort = 22;
        NewSshRemotePath = "~";
        ReloadAuxCollections();
        RebuildSidebarCollections();
        ShowToast($"Added SSH host '{cfg.Name}'.", "success");
    }

    [RelayCommand]
    private void DeleteSshHost(SshHostConfig host)
    {
        _sshHosts.Remove(host);
        _store.SaveSshHosts(_sshHosts);
        var removedProjectIds = _projects
            .Where(p => p.HostMode == HostMode.Ssh && p.SshHostId == host.Id)
            .Select(p => p.Id)
            .ToHashSet(StringComparer.Ordinal);
        var removedProjects = _projects.RemoveAll(p => removedProjectIds.Contains(p.Id));
        if (removedProjects > 0)
        {
            _store.SaveProjects(_projects);
            if (SelectedProject is not null && SelectedProject.SshHostId == host.Id)
            {
                SelectedProject = null;
            }
        }

        // Lepaskan tautan project/SSH host yang dihapus pada percakapan agar tidak menjadi orphan di sidebar
        foreach (var conv in _conversations)
        {
            var changed = false;
            if (conv.ProjectId is not null && removedProjectIds.Contains(conv.ProjectId))
            {
                conv.ProjectId = null;
                changed = true;
            }
            if (conv.SshHostId == host.Id)
            {
                conv.SshHostId = null;
                conv.HostMode = HostMode.Local;
                changed = true;
            }
            if (changed)
            {
                _store.SaveConversation(conv, touchTimestamp: false);
            }
        }
        if (_activeConversation.ProjectId is not null && removedProjectIds.Contains(_activeConversation.ProjectId))
        {
            _activeConversation.ProjectId = null;
        }
        if (_activeConversation.SshHostId == host.Id)
        {
            _activeConversation.SshHostId = null;
            _activeConversation.HostMode = HostMode.Local;
        }

        if (SelectedSshHost?.Id == host.Id) SelectLocalHost();
        ReloadAuxCollections();
        RebuildSidebarCollections();
        ShowToast($"Removed SSH host '{host.Name}'.", "info");
    }

    // ==================== Automations Commands ====================

    public IReadOnlyList<AutomationTask> GetAutomationsSnapshot()
    {
        lock (_automationsLock)
        {
            return [.. _automations];
        }
    }

    private void SaveAutomationsSafe()
    {
        List<AutomationTask> snapshot;
        lock (_automationsLock)
        {
            snapshot = [.. _automations];
        }
        _store.SaveAutomations(snapshot);
    }

    [RelayCommand]
    private void AddAutomation()
    {
        if (string.IsNullOrWhiteSpace(AutoName) || string.IsNullOrWhiteSpace(AutoPrompt))
        {
            ShowToast("Automation name and prompt are required.", "warn");
            return;
        }
        var cron = AutoCronExpression.Trim();
        if (!string.IsNullOrEmpty(cron) &&
            !AgyDesk.Core.Automations.AutomationSchedulerService.TryParseCron(cron, out _, out var cronErr))
        {
            ShowToast($"Invalid cron expression: {cronErr}", "warn");
            return;
        }

        var task = new AutomationTask
        {
            Name = AutoName.Trim(),
            IntervalMinutes = Math.Max(1, AutoIntervalMinutes),
            CronExpression = cron,
            ScheduleExpression = !string.IsNullOrEmpty(cron)
                ? $"Cron: {cron}"
                : $"Every {Math.Max(1, AutoIntervalMinutes)} min",
            Prompt = AutoPrompt.Trim(),
            ProjectId = SelectedProject?.Id,
            ProviderId = SelectedProvider?.Id,
            ModelId = SelectedModel?.Id,
            PermissionMode = SelectedPermissionMode,
            Enabled = true
        };
        lock (_automationsLock)
        {
            _automations.Add(task);
        }
        SaveAutomationsSafe();
        AutoName = AutoPrompt = AutoCronExpression = string.Empty;
        AutoIntervalMinutes = 60;
        ReloadAuxCollections();
        SelectedAutomation = task;
        ShowToast($"Created automation '{task.Name}'.", "success");
    }

    [RelayCommand]
    private void ToggleAutomation(AutomationTask task)
    {
        lock (_automationsLock)
        {
            task.Enabled = !task.Enabled;
        }
        SaveAutomationsSafe();
        OnPropertyChanged(nameof(EnabledAutomationsCount));
    }

    [RelayCommand]
    private void DeleteAutomation(AutomationTask task)
    {
        lock (_automationsLock)
        {
            _automations.Remove(task);
        }
        SaveAutomationsSafe();
        if (SelectedAutomation?.Id == task.Id) SelectedAutomation = null;
        ReloadAuxCollections();
    }

    [RelayCommand]
    private Task RunAutomationNowAsync(AutomationTask task) => RunAutomationBackgroundAsync(task, CancellationToken.None);

    public async Task RunAutomationBackgroundAsync(AutomationTask task, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested) return;

        // Snapshot seluruh state & koleksi UI (termasuk CachedModels & effort) di UI thread agar aman dari data race
        var (provider, modelId, modelDesc, effort, proj, enabledPlugins, systemPromptOverride) = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var p = _providers.FirstOrDefault(x => x.Id == task.ProviderId) ?? SelectedProvider;
            var resolvedModelId = task.ModelId ?? p?.DefaultModel;
            var desc = (p is not null && !string.IsNullOrWhiteSpace(resolvedModelId))
                ? p.CachedModels.FirstOrDefault(m => m.Id.Equals(resolvedModelId, StringComparison.OrdinalIgnoreCase))
                : null;
            var eff = desc is not null ? GetModelEffort(desc) : ThinkingEffort.Medium;
            var project = task.ProjectId is null ? null : _projects.FirstOrDefault(x => x.Id == task.ProjectId);
            var plugins = _plugins.Where(x => x.Enabled).ToList();
            return (p, resolvedModelId, desc, eff, project, plugins, _settings.SystemPromptOverride);
        });

        if (provider is null || string.IsNullOrWhiteSpace(modelId))
        {
            lock (_automationsLock)
            {
                task.LastRunAt = DateTimeOffset.UtcNow;
                task.LastStatus = "Skipped (no provider/model)";
            }
            SaveAutomationsSafe();
            return;
        }

        if (proj is { HostMode: HostMode.Ssh })
        {
            lock (_automationsLock)
            {
                task.LastRunAt = DateTimeOffset.UtcNow;
                task.LastStatus = "Skipped (SSH remote projects are not supported by scheduled agy acp automations)";
            }
            SaveAutomationsSafe();
            return;
        }

        var logEntry = new AutomationRunLog { StartedAt = DateTimeOffset.UtcNow };
        try
        {
            var msg = await _orchestrator.RunTurnAsync(new AgentRunContext
            {
                Provider = provider,
                ModelId = modelId,
                ModelDescriptor = modelDesc,
                ThinkingEffort = effort,
                History = [new ChatMessage { Role = "user", Content = task.Prompt }],
                WorkspaceRoot = proj?.LocalPath ?? string.Empty,
                DataDirectory = _store.Paths.DataDirectory,
                HostMode = HostMode.Local,
                SystemPromptOverride = systemPromptOverride,
                PermissionMode = task.PermissionMode,
                EnabledPlugins = enabledPlugins,
                MaxSteps = 8
            }, ct);
            var summary = msg.Content.Length > 240 ? msg.Content[..240] + "..." : msg.Content;
            logEntry.Succeeded = !msg.IsError;
            logEntry.Summary = summary;
            lock (_automationsLock)
            {
                task.LastStatus = msg.IsError ? $"Failed: {summary}" : "Succeeded";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            logEntry.Succeeded = false;
            logEntry.Summary = ex.Message;
            lock (_automationsLock)
            {
                task.LastStatus = $"Failed: {ex.Message}";
            }
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0 && !ct.IsCancellationRequested)
            {
                logEntry.FinishedAt = DateTimeOffset.UtcNow;
                string statusSnapshot;
                lock (_automationsLock)
                {
                    task.LastRunAt = logEntry.FinishedAt;
                    task.RunLogs.Insert(0, logEntry);
                    if (task.RunLogs.Count > 20) task.RunLogs.RemoveAt(task.RunLogs.Count - 1);
                    statusSnapshot = task.LastStatus;
                }
                SaveAutomationsSafe();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (Volatile.Read(ref _disposed) != 0) return;
                    ReloadAuxCollections();
                    ShowToast($"Automation '{task.Name}': {statusSnapshot}", logEntry.Succeeded ? "success" : "error");
                });
                DesktopNotificationRequested?.Invoke(
                    $"Automation: {task.Name}",
                    statusSnapshot,
                    DesktopNotificationKind.AutomationCompleted,
                    false);
            }
        }
    }

    // ==================== Plugins (MCP) Commands ====================

    [RelayCommand]
    private void AddPlugin()
    {
        if (string.IsNullOrWhiteSpace(PluginName))
        {
            ShowToast("Plugin name is required.", "warn");
            return;
        }
        if (PluginTransport == McpTransport.Stdio && string.IsNullOrWhiteSpace(PluginCommand))
        {
            ShowToast("Command is required for Stdio transport.", "warn");
            return;
        }
        if (PluginTransport == McpTransport.Http && string.IsNullOrWhiteSpace(PluginUrl))
        {
            ShowToast("HTTP Endpoint URL is required for HTTP transport.", "warn");
            return;
        }
        var plugin = new McpPluginConfig
        {
            Name = PluginName.Trim(),
            Description = PluginDesc.Trim(),
            Transport = PluginTransport,
            Command = PluginCommand.Trim(),
            Arguments = PluginArgs.Trim(),
            EndpointUrl = PluginUrl.Trim(),
            Enabled = true
        };
        _plugins.Add(plugin);
        _store.SavePlugins(_plugins);
        PluginName = PluginDesc = PluginCommand = PluginArgs = PluginUrl = string.Empty;
        ReloadAuxCollections();
        SelectedPlugin = plugin;
        ShowToast($"Added plugin '{plugin.Name}'.", "success");
    }

    [RelayCommand]
    private async Task TestPluginAsync(McpPluginConfig plugin)
    {
        plugin.LastStatus = "Testing...";
        var (ok, tools, status) = await _mcp.DiscoverToolsAsync(plugin);
        plugin.DiscoveredTools = tools;
        plugin.LastStatus = status;
        _store.SavePlugins(_plugins);
        ReloadAuxCollections();
        ShowToast($"{plugin.Name}: {status}", ok ? "success" : "error");
    }

    [RelayCommand]
    private void TogglePlugin(McpPluginConfig plugin)
    {
        plugin.Enabled = !plugin.Enabled;
        _store.SavePlugins(_plugins);
        OnPropertyChanged(nameof(EnabledPluginsCount));
    }

    [RelayCommand]
    private void DeletePlugin(McpPluginConfig plugin)
    {
        _plugins.Remove(plugin);
        _store.SavePlugins(_plugins);
        if (SelectedPlugin?.Id == plugin.Id) SelectedPlugin = null;
        ReloadAuxCollections();
    }

    // ==================== Updater ====================

    [RelayCommand]
    private async Task CheckForUpdatesAsync(bool silentIfUpToDate = false)
    {
        if (IsCheckingUpdate) return;
        IsCheckingUpdate = true;
        UpdateStatusText = "Checking GitHub Releases...";
        try
        {
            var info = await _updater.CheckForUpdatesAsync();
            _lastUpdateInfo = info;
            LatestVersionText = info.LatestVersion;
            IsUpdateAvailable = info.IsUpdateAvailable;
            UpdateStatusText = info.IsUpdateAvailable
                ? $"Update available: v{info.LatestVersion}"
                : $"You are on the latest version (v{AppVersion}).";

            if (info.IsUpdateAvailable || !silentIfUpToDate)
            {
                ShowToast(UpdateStatusText, info.IsUpdateAvailable ? "success" : "info");
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Check failed: {ex.Message}";
            if (!silentIfUpToDate) ShowToast(UpdateStatusText, "warn");
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    [RelayCommand]
    private async Task InstallUpdateAndRestartAsync()
    {
        if (_lastUpdateInfo is null || !_lastUpdateInfo.IsUpdateAvailable || IsInstallingUpdate) return;
        IsInstallingUpdate = true;
        try
        {
            var progress = new Progress<string>(msg => Dispatcher.UIThread.Post(() => UpdateStatusText = msg));
            var (ok, message, scriptPath) = await _updater.DownloadAndPrepareUpdateAsync(_lastUpdateInfo, progress);
            if (!ok || scriptPath is null)
            {
                UpdateStatusText = message;
                ShowToast(message, "error");
                return;
            }

            Program.InstanceGuard?.ReleaseForRestart();
            GitHubUpdateService.LaunchUpdaterScript(scriptPath);
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown(0);
            }
            else
            {
                Environment.Exit(0);
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText = $"Update failed: {ex.Message}";
            ShowToast(UpdateStatusText, "error");
        }
        finally
        {
            IsInstallingUpdate = false;
        }
    }

    // ==================== Modal Confirmation & Toasts ====================

    public void AskConfirm(string title, string message, Action onConfirm)
    {
        ConfirmTitle = title;
        ConfirmMessage = message;
        _confirmAction = onConfirm;
        IsConfirmOpen = true;
    }

    [RelayCommand]
    private void ExecuteConfirm()
    {
        IsConfirmOpen = false;
        var act = _confirmAction;
        _confirmAction = null;
        act?.Invoke();
    }

    [RelayCommand]
    private void CancelConfirm()
    {
        IsConfirmOpen = false;
        _confirmAction = null;
    }

    public void ShowToast(string message, string kind = "info")
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var toast = new ToastItem { Message = message, Kind = kind };
        Toasts.Add(toast);
        _ = DismissToastAfterDelayAsync(toast);
    }

    private async Task DismissToastAfterDelayAsync(ToastItem toast)
    {
        try
        {
            await Task.Delay(3800, _disposeCts.Token);
            if (Volatile.Read(ref _disposed) == 0)
            {
                await Dispatcher.UIThread.InvokeAsync(() => Toasts.Remove(toast));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        if (_logAddedHandler is not null)
        {
            _log.LogAdded -= _logAddedHandler;
            _logAddedHandler = null;
        }

        try { _disposeCts.Cancel(); } catch { }
        StopGeneration();
        _disposeCts.Dispose();

        PreviewImageBitmap?.Dispose();
        PreviewImageBitmap = null;
        ClearComposerAttachments();
        ClearMessagesAndDispose();
    }

    [RelayCommand]
    private void DismissToast(ToastItem toast) => Toasts.Remove(toast);

    [RelayCommand]
    private void ClearLiveLogs()
    {
        _log.ClearBuffer();
        LiveLogs.Clear();
    }

    // ==================== Google Antigravity CLI (agy) Installer, Auth & Live Quota (%) ====================

    private async Task InitializeAgyOnStartupAsync()
    {
        await RefreshAgyStatusAsync();
        if (IsAgyCliInstalled && IsAgyReadyForChat)
        {
            if (IsGoogleAccountAuthMode)
            {
                _ = RefreshAgyQuotaAsync(force: false);
            }
            if (AvailableModels.Count <= 1)
            {
                _ = SyncAgyModelsAsync();
            }
        }
    }

    [RelayCommand]
    private async Task RefreshAgyStatusAsync()
    {
        if (_agyBinary is null) return;
        var customPath = _settings.AgyExecutablePath;
        var status = await _agyBinary.DetectAsync(customPath);

        async Task<AgyAuthStatus?> CheckAuthNullableAsync()
            => await _agyBinary.CheckAuthStatusAsync(customPath);

        var authTask = (status.IsInstalled && _settings.AgyAuthMode == AgyAuthMode.GoogleAccount)
            ? CheckAuthNullableAsync()
            : Task.FromResult<AgyAuthStatus?>(null);
        var manifestTask = status.IsInstalled
            ? _agyBinary.CheckLatestManifestVersionAsync()
            : Task.FromResult((Success: false, LatestVersion: string.Empty, Error: string.Empty));

        await Task.WhenAll(authTask, manifestTask);
        var auth = await authTask;
        var manifest = await manifestTask;

        var portableInstalled = status.IsInstalled &&
            (status.IsPortable || File.Exists(_store.Paths.PortableAgyExecutablePath));
        var updateAvailable = portableInstalled &&
            manifest.Success &&
            AgyCliBinaryService.IsNewerVersion(manifest.LatestVersion, status.Version);
        var targetPathForEnv = status.IsInstalled && !string.IsNullOrWhiteSpace(status.ExecutablePath)
            ? status.ExecutablePath
            : _store.Paths.PortableAgyExecutablePath;
        var inPath = status.IsInstalled && _agyBinary.IsDirectoryInWindowsPath(targetPathForEnv);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            IsAgyCliInstalled = status.IsInstalled;
            IsAgyPortableInstalled = portableInstalled;
            AgyLatestVersion = manifest.Success ? manifest.LatestVersion : string.Empty;
            IsAgyUpdateAvailable = updateAvailable;
            IsAgyInPath = inPath;
            AgyCliDetectedPath = status.ExecutablePath;
            AgyCliSourceLabel = status.SourceLabel;

            if (status.IsInstalled)
            {
                var suffix = updateAvailable
                    ? $" · Update v{manifest.LatestVersion} available"
                    : string.Empty;
                AgyCliStatusText = $"Antigravity CLI v{status.Version} ({status.SourceLabel}){suffix}";
            }
            else
            {
                AgyCliStatusText = "Antigravity CLI (agy) not detected on Windows";
            }

            if (_settings.AgyAuthMode == AgyAuthMode.GeminiApiKey)
            {
                HasSavedGeminiApiKey = _settings.HasGeminiApiKey;
                AgyPlanLabel = "Gemini API Key";
                if (!status.IsInstalled)
                {
                    AgyAuthStatusText = "Install Antigravity CLI first";
                }
                else if (_settings.HasGeminiApiKey)
                {
                    var masked = DpapiSecretStore.Mask(DpapiSecretStore.Decrypt(_settings.EncryptedGeminiApiKey));
                    AgyAuthStatusText = $"API Key configured ({masked})";
                }
                else
                {
                    AgyAuthStatusText = "Gemini API Key not configured";
                }
            }
            else if (auth is not null)
            {
                IsAgyAuthenticated = auth.IsAuthenticated;
                AgyAuthStatusText = FormatAgyAuthStatusText(auth);
            }
            else
            {
                IsAgyAuthenticated = false;
                AgyAuthStatusText = "Install Antigravity CLI first";
            }

            HasCheckedAgyStatus = true;
            NotifyAgyActionStatesChanged();
        });
    }

    [RelayCommand]
    private Task InstallAgyCliPortableAsync()
        => CanInstallAgyCli ? InstallOrUpdatePortableAgyAsync(isUpdate: false) : Task.CompletedTask;

    [RelayCommand]
    private Task UpdateAgyCliPortableAsync()
        => CanUpdateAgyCli ? InstallOrUpdatePortableAgyAsync(isUpdate: true) : Task.CompletedTask;

    [RelayCommand]
    private async Task AddAgyToPathAsync()
    {
        if (_agyBinary is null || !CanAddAgyToPath) return;
        IsAddingAgyToPath = true;
        try
        {
            var targetExe = !string.IsNullOrWhiteSpace(AgyCliDetectedPath)
                ? AgyCliDetectedPath
                : _store.Paths.PortableAgyExecutablePath;

            // Jalankan di thread latar karena Environment.SetEnvironmentVariable(User) mengirim broadcast WM_SETTINGCHANGE
            var (ok, message) = await Task.Run(() => _agyBinary.AddToUserPath(targetExe));
            var inPathNow = _agyBinary.IsDirectoryInWindowsPath(targetExe);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsAgyInPath = inPathNow;
                ShowToast(message, ok ? "success" : "error");
                NotifyAgyActionStatesChanged();
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => ShowToast($"Failed to add to PATH: {ex.Message}", "error"));
        }
        finally
        {
            IsAddingAgyToPath = false;
        }
    }

    private async Task InstallOrUpdatePortableAgyAsync(bool isUpdate)
    {
        if (_agyBinary is null || IsInstallingAgyCli) return;
        IsInstallingAgyCli = true;
        AgyInstallProgressText = isUpdate
            ? "Preparing portable Antigravity CLI update (data/bin/agy.exe)..."
            : "Preparing portable Antigravity CLI install (data/bin/agy.exe)...";
        AgyCliStatusText = AgyInstallProgressText;
        try
        {
            var progress = new Progress<string>(msg => Dispatcher.UIThread.Post(() =>
            {
                AgyInstallProgressText = msg;
                AgyCliStatusText = msg;
            }));

            var (ok, message, status) = await _agyBinary.InstallOrUpdateAsync(installPortable: true, progress);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ok && !string.IsNullOrWhiteSpace(status.ExecutablePath))
                {
                    if (!string.IsNullOrWhiteSpace(_settings.AgyExecutablePath))
                    {
                        _settings.AgyExecutablePath = string.Empty;
                        AgyExecutablePath = string.Empty;
                        _store.SaveSettings(_settings);
                    }
                }

                IsAgyCliInstalled = status.IsInstalled;
                IsAgyPortableInstalled = status.IsInstalled && (status.IsPortable || File.Exists(_store.Paths.PortableAgyExecutablePath));
                AgyCliDetectedPath = status.ExecutablePath;
                AgyCliSourceLabel = status.SourceLabel;
                AgyInstallProgressText = message;
                ShowToast(message, ok ? "success" : "error");
            });

            await RefreshAgyStatusAsync();
            if (ok && IsAgyAuthenticated)
            {
                _ = SyncAgyModelsAsync();
                _ = RefreshAgyQuotaAsync(force: true);
            }
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var action = isUpdate ? "Update" : "Install";
                AgyInstallProgressText = $"{action} failed: {ex.Message}";
                AgyCliStatusText = AgyInstallProgressText;
                ShowToast(AgyInstallProgressText, "error");
            });
        }
        finally
        {
            IsInstallingAgyCli = false;
        }
    }

    private static string FormatAgyAuthStatusText(AgyAuthStatus auth)
    {
        if (auth.IsAuthenticated)
        {
            return $"Signed in · {auth.AccountLabel}";
        }
        return auth.CheckFailed ? "Status check failed" : "Not signed in";
    }

    [RelayCommand]
    private async Task SignInAgyAsync()
    {
        if (_agyBinary is null || IsSigningInAgy) return;
        if (!IsAgyCliInstalled)
        {
            ShowToast("Install Antigravity CLI first before signing in.", "warn");
            return;
        }

        IsSigningInAgy = true;
        AgyAuthStatusText = "Opening browser for Google sign-in...";
        try
        {
            var (ok, message, auth) = await _agyBinary.StartBrowserLoginAsync(_settings.AgyExecutablePath);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsAgyAuthenticated = auth.IsAuthenticated;
                AgyAuthStatusText = FormatAgyAuthStatusText(auth);
                ShowToast(message, ok ? "success" : "warn");
            });

            if (ok)
            {
                _ = SyncAgyModelsAsync();
                _ = RefreshAgyQuotaAsync(force: true);
            }
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                AgyAuthStatusText = "Sign-in failed";
                ShowToast($"Sign-in error: {ex.Message}", "error");
            });
        }
        finally
        {
            IsSigningInAgy = false;
        }
    }

    [RelayCommand]
    private async Task SignOutAgyAsync()
    {
        if (_agyBinary is null || IsSigningInAgy) return;
        IsSigningInAgy = true;
        try
        {
            var (ok, message, auth) = await _agyBinary.LogoutAsync(_settings.AgyExecutablePath);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsAgyAuthenticated = auth.IsAuthenticated;
                AgyAuthStatusText = FormatAgyAuthStatusText(auth);
                ClearQuotaDisplayState(
                    planLabel: "Antigravity CLI",
                    summary: "Sign in to Antigravity CLI to view live quota",
                    percentText: "-");
                ShowToast(message, ok ? "info" : "warn");
            });
        }
        finally
        {
            IsSigningInAgy = false;
        }
    }

    public void OnHoverUsageTriggered()
    {
        _ = RefreshAgyQuotaAsync(force: false);
    }

    [RelayCommand]
    private Task RefreshAgyQuotaAsync() => RefreshAgyQuotaAsync(force: true);

    private void ClearQuotaDisplayState(string? planLabel, string summary, string percentText)
    {
        if (!string.IsNullOrWhiteSpace(planLabel))
        {
            AgyPlanLabel = planLabel;
        }
        HasAgyQuota = false;
        AgyQuotaBuckets.Clear();
        AgyQuotaGroups.Clear();
        OnPropertyChanged(nameof(HasAgyQuotaBuckets));
        OnPropertyChanged(nameof(HasAgyQuotaGroups));
        AgyQuotaSummary = summary;
        AgyQuotaPercentText = percentText;
        AgyQuotaProgressValue = 0;
        AgyQuotaRatio = 0;
        AgyQuotaDetail = string.Empty;
        AgyResetLabel = string.Empty;
        AgyQuotaSource = string.Empty;
    }

    private async Task RefreshAgyQuotaAsync(bool force)
    {
        if (_agyUsage is null || IsRefreshingAgyQuota) return;
        if (!force && (DateTimeOffset.UtcNow - _lastQuotaRefresh).TotalSeconds < 20) return;

        if (_settings.AgyAuthMode == AgyAuthMode.GeminiApiKey)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
                ClearQuotaDisplayState(
                    planLabel: "Gemini API Key",
                    summary: "Using Gemini Developer API Key — view billing & rate limits in Google AI Studio.",
                    percentText: "API Key"));
            return;
        }

        if (!IsAgyCliInstalled)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
                ClearQuotaDisplayState(
                    planLabel: null,
                    summary: "Install Antigravity CLI to inspect live model quotas",
                    percentText: "-"));
            return;
        }

        IsRefreshingAgyQuota = true;
        _lastQuotaRefresh = DateTimeOffset.UtcNow;
        try
        {
            var quota = await _agyUsage.TryFetchRealtimeQuotaAsync(_settings.AgyExecutablePath);
            if (quota is null) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                HasAgyQuota = quota.HasQuota;
                if (!string.IsNullOrWhiteSpace(quota.PlanLabel) &&
                    !quota.PlanLabel.Equals("Antigravity CLI", StringComparison.OrdinalIgnoreCase))
                {
                    AgyPlanLabel = quota.PlanLabel;
                }
                else if (!string.IsNullOrWhiteSpace(_settings.AgyPlanLabel))
                {
                    AgyPlanLabel = _settings.AgyPlanLabel;
                }
                else
                {
                    AgyPlanLabel = "Antigravity CLI";
                }
                AgyQuotaSummary = quota.PrimarySummary;
                AgyQuotaPercentText = quota.PrimaryPercentText;
                AgyQuotaProgressValue = quota.ProgressValue;
                AgyQuotaRatio = quota.QuotaRatio;
                AgyQuotaDetail = quota.PrimaryDetail;
                AgyResetLabel = quota.ResetLabel;
                AgyQuotaSource = quota.SourceLabel;

                AgyQuotaBuckets.Clear();
                foreach (var b in quota.Buckets)
                {
                    AgyQuotaBuckets.Add(b);
                }

                AgyQuotaGroups.Clear();
                foreach (var g in quota.Groups)
                {
                    AgyQuotaGroups.Add(AgyQuotaGroupViewModel.FromModel(g));
                }

                OnPropertyChanged(nameof(HasAgyQuotaBuckets));
                OnPropertyChanged(nameof(HasAgyQuotaGroups));
            });
        }
        finally
        {
            IsRefreshingAgyQuota = false;
        }
    }
}
