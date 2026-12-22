using AgyDesk.Core.Agy;
using AgyDesk.Core.Models;
using AgyDesk.Core.Providers;
using AgyDesk.Core.Security;

namespace AgyDesk.Core.Storage;

// Repository utama seluruh state portable AgyDesk di folder data/
public sealed class WorkspaceStore : IDisposable
{
    private readonly PortablePaths _paths;
    private readonly SecretRedactor _redactor;
    private readonly ConversationSearchIndex _searchIndex;
    private readonly Lock _secretLock = new();

    public PortablePaths Paths => _paths;
    public ConversationSearchIndex SearchIndex => _searchIndex;

    public WorkspaceStore(PortablePaths paths, SecretRedactor redactor)
    {
        _paths = paths;
        _redactor = redactor;
        _paths.EnsureDirectories();
        _searchIndex = new ConversationSearchIndex(_paths.SearchIndexFile);
    }

    public AppSettings LoadSettings()
    {
        var settings = JsonFileStore.LoadOrDefault(_paths.SettingsFile, () => new AppSettings());
        if (string.IsNullOrWhiteSpace(settings.DefaultProviderId))
        {
            settings.DefaultProviderId = "antigravity-cli";
        }
        if (string.IsNullOrWhiteSpace(settings.DefaultModelId))
        {
            settings.DefaultModelId = AgyAcpClient.AutoModelId;
        }
        if (!File.Exists(_paths.SettingsFile))
        {
            SaveSettings(settings);
        }
        RegisterSettingsSecrets(settings);
        return settings;
    }

    public void SaveSettings(AppSettings settings)
    {
        RegisterSettingsSecrets(settings);
        JsonFileStore.SaveAtomic(_paths.SettingsFile, settings);
    }

    private void RegisterSettingsSecrets(AppSettings settings)
    {
        var plain = settings.HasGeminiApiKey
            ? DpapiSecretStore.Decrypt(settings.EncryptedGeminiApiKey)
            : string.Empty;
        lock (_secretLock)
        {
            _redactor.SetScopedSecrets("settings", string.IsNullOrWhiteSpace(plain) ? [] : [plain]);
        }
    }

    public List<ProviderConfig> LoadProviders()
    {
        var loaded = JsonFileStore.LoadOrDefault(_paths.ProvidersFile, CreateDefaultProviders);
        var agy = loaded.FirstOrDefault(p => p.Kind == ProviderKind.AntigravityCli || p.Id.Equals("antigravity-cli", StringComparison.OrdinalIgnoreCase));
        var needsSave = !File.Exists(_paths.ProvidersFile) || loaded.Count != 1 || agy is null;

        if (agy is null)
        {
            agy = CreateDefaultProviders()[0];
        }

        agy.Id = "antigravity-cli";
        agy.Name = "Antigravity CLI";
        agy.Kind = ProviderKind.AntigravityCli;
        agy.BaseUrl = "Antigravity CLI (agy acp)";
        agy.Enabled = true;

        if (agy.CachedModels.Count == 0 || !agy.CachedModels.Any(m => AgyAcpClient.IsAutoModel(m.Id)))
        {
            var auto = AgyAcpClient.CreateAutoModel(agy);
            agy.CachedModels.Insert(0, auto);
            agy.DefaultModel = AgyAcpClient.AutoModelId;
            needsSave = true;
        }

        // Bersihkan cache lama yang masih menyimpan varian flat (-low/-medium/-high/-xhigh) agar tidak ganda
        var hasFlatSuffixModels = agy.CachedModels.Any(m => !AgyAcpClient.IsAutoModel(m.Id) && AgyAcpClient.SplitModelIdEffortSuffix(m.Id).Effort.HasValue);
        if (hasFlatSuffixModels)
        {
            var nonAuto = agy.CachedModels.Where(m => !AgyAcpClient.IsAutoModel(m.Id)).ToList();
            var collapsed = AgyAcpClient.CollapseFlatModelVariants(nonAuto.Select(m => (m.Id, m.DisplayName)).ToList());
            var cleaned = new List<ModelDescriptor> { AgyAcpClient.CreateAutoModel(agy) };
            foreach (var (baseId, baseName) in collapsed.BaseModels)
            {
                var existing = nonAuto.FirstOrDefault(m => m.Id.Equals(baseId, StringComparison.OrdinalIgnoreCase));
                var desc = existing ?? new ModelDescriptor
                {
                    Id = baseId,
                    DisplayName = baseName,
                    ProviderId = agy.Id,
                    ProviderName = agy.Name,
                    ProviderKind = ProviderKind.AntigravityCli,
                    ContextWindow = 1_000_000,
                    SupportsTools = true,
                    Badge = "agy"
                };
                desc.DisplayName = AgyAcpClient.StripDisplayNameEffortSuffix(string.IsNullOrWhiteSpace(desc.DisplayName) ? baseName : desc.DisplayName);
                if (collapsed.EffortsByBaseId.TryGetValue(baseId, out var effs) && effs.Count > 0)
                {
                    desc.SupportedParameters = ["thought_level"];
                    desc.SupportedEfforts = effs;
                    desc.SupportsReasoning = effs.Any(e => e != ThinkingEffort.Standard);
                }
                cleaned.Add(desc);
            }
            agy.CachedModels = cleaned;
            needsSave = true;
        }

        foreach (var m in agy.CachedModels)
        {
            m.ProviderId = agy.Id;
            m.ProviderName = agy.Name;
            m.ProviderKind = ProviderKind.AntigravityCli;
            if (AgyAcpClient.IsAutoModel(m.Id))
            {
                m.DisplayName = AgyAcpClient.AutoModelDisplayName;
            }
            else if (m.Id.Contains("orchestrator", StringComparison.OrdinalIgnoreCase) && m.SupportedEfforts.Count > 1)
            {
                // Bersihkan cache lama yang sempat memberi thought_level palsu pada model Orchestrator
                m.SupportedParameters.Clear();
                m.SupportedEfforts.Clear();
                needsSave = true;
            }
            ModelEffortDetector.Apply(m);
        }

        var providers = new List<ProviderConfig> { agy };
        if (needsSave)
        {
            SaveProviders(providers);
        }

        RegisterProviderSecrets(providers);
        return providers;
    }

    public void SaveProviders(List<ProviderConfig> providers)
    {
        RegisterProviderSecrets(providers);
        JsonFileStore.SaveAtomic(_paths.ProvidersFile, providers);
    }

    public List<ProjectItem> LoadProjects()
        => JsonFileStore.LoadOrDefault(_paths.ProjectsFile, () => new List<ProjectItem>());

    public void SaveProjects(List<ProjectItem> projects)
        => JsonFileStore.SaveAtomic(_paths.ProjectsFile, projects);

    public List<SshHostConfig> LoadSshHosts()
        => JsonFileStore.LoadOrDefault(_paths.SshHostsFile, () => new List<SshHostConfig>());

    public void SaveSshHosts(List<SshHostConfig> hosts)
        => JsonFileStore.SaveAtomic(_paths.SshHostsFile, hosts);

    public List<AutomationTask> LoadAutomations()
        => JsonFileStore.LoadOrDefault(_paths.AutomationsFile, () => new List<AutomationTask>());

    public void SaveAutomations(List<AutomationTask> tasks)
        => JsonFileStore.SaveAtomic(_paths.AutomationsFile, tasks);

    public List<McpPluginConfig> LoadPlugins()
    {
        var plugins = JsonFileStore.LoadOrDefault(_paths.PluginsFile, () => new List<McpPluginConfig>());
        RegisterPluginSecrets(plugins);
        return plugins;
    }

    public void SavePlugins(List<McpPluginConfig> plugins)
    {
        RegisterPluginSecrets(plugins);
        JsonFileStore.SaveAtomic(_paths.PluginsFile, plugins);
    }

    public UsageSummary LoadUsage()
        => JsonFileStore.LoadOrDefault(_paths.UsageFile, () => new UsageSummary());

    public void SaveUsage(UsageSummary usage)
        => JsonFileStore.SaveAtomic(_paths.UsageFile, usage);

    public List<ConversationRecord> LoadConversations()
    {
        _paths.EnsureDirectories();
        var list = new List<ConversationRecord>();
        foreach (var file in Directory.EnumerateFiles(_paths.ConversationsDirectory, "*.json"))
        {
            var conv = JsonFileStore.LoadOrDefault<ConversationRecord?>(file, () => null);
            if (conv is not null)
            {
                list.Add(conv);
            }
        }
        var ordered = list.OrderByDescending(c => c.UpdatedAt).ToList();
        _searchIndex.SyncAll(ordered);
        return ordered;
    }

    public void SaveConversation(ConversationRecord conversation, bool touchTimestamp = true)
    {
        if (touchTimestamp)
        {
            conversation.UpdatedAt = DateTimeOffset.UtcNow;
        }
        JsonFileStore.SaveAtomic(_paths.GetConversationFile(conversation.Id), conversation);
        _searchIndex.Upsert(conversation);
    }

    public void DeleteConversation(string conversationId)
    {
        var path = _paths.GetConversationFile(conversationId);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
        _searchIndex.Delete(conversationId);
    }

    public List<string> SearchConversationIds(string query, int limit = 25)
        => _searchIndex.SearchIds(query, limit);

    public void Dispose()
    {
        _searchIndex.Dispose();
    }

    private void RegisterProviderSecrets(IEnumerable<ProviderConfig> providers)
    {
        var list = new List<string>();
        foreach (var p in providers)
        {
            if (p.HasApiKey)
            {
                var plain = DpapiSecretStore.Decrypt(p.EncryptedApiKey);
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    list.Add(plain);
                }
            }
        }

        lock (_secretLock)
        {
            _redactor.SetScopedSecrets("providers", list);
        }
    }

    private void RegisterPluginSecrets(IEnumerable<McpPluginConfig> plugins)
    {
        var list = new List<string>();
        foreach (var plugin in plugins)
        {
            foreach (var kv in plugin.EnvironmentVariables)
            {
                if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                var k = kv.Key ?? string.Empty;
                if (k.Contains("KEY", StringComparison.OrdinalIgnoreCase) ||
                    k.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) ||
                    k.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
                    k.Contains("PASS", StringComparison.OrdinalIgnoreCase) ||
                    k.Contains("AUTH", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(kv.Value);
                }
            }
        }

        lock (_secretLock)
        {
            _redactor.SetScopedSecrets("plugins", list);
        }
    }

    public static List<ProviderConfig> CreateDefaultProviders() =>
    [
        new()
        {
            Id = "antigravity-cli",
            Name = "Antigravity CLI",
            Kind = ProviderKind.AntigravityCli,
            BaseUrl = "Antigravity CLI (agy acp)",
            DefaultModel = AgyAcpClient.AutoModelId,
            Enabled = true,
            CachedModels =
            [
                new()
                {
                    Id = AgyAcpClient.AutoModelId,
                    DisplayName = AgyAcpClient.AutoModelDisplayName,
                    ProviderId = "antigravity-cli",
                    ProviderName = "Antigravity CLI",
                    ProviderKind = ProviderKind.AntigravityCli,
                    ContextWindow = 1_000_000,
                    SupportsTools = true,
                    Badge = "Auto"
                }
            ]
        }
    ];
}
