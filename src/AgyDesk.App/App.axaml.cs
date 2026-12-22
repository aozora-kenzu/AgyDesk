using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using AgyDesk.App.Services;
using AgyDesk.App.ViewModels;
using AgyDesk.App.Views;
using AgyDesk.Core.Agent;
using AgyDesk.Core.Agy;
using AgyDesk.Core.Automations;
using AgyDesk.Core.Git;
using AgyDesk.Core.Mcp;
using AgyDesk.Core.Providers;
using AgyDesk.Core.Security;
using AgyDesk.Core.Storage;
using AgyDesk.Core.SystemServices;

namespace AgyDesk.App;

public sealed class App : Application
{
    private HttpClient? _httpClient;
    private AutomationSchedulerService? _scheduler;
    private WindowsNotificationService? _notifications;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var paths = new PortablePaths();
            GitHubUpdateService.CleanupLeftoverBackups(Environment.ProcessPath, paths.UpdatesDirectory);
            var redactor = new SecretRedactor();
            var log = new AppLogService(paths, redactor);
            var store = new WorkspaceStore(paths, redactor);
            var windowStateService = new WindowStateService(paths);

            _httpClient = new HttpClient(new ResilientHttpHandler(new HttpClientHandler(), log)) { Timeout = TimeSpan.FromMinutes(5) };
            var agyBinary = new AgyCliBinaryService(paths, log, _httpClient);
            var agyUsage = new AgyUsageService(agyBinary, log);
            var agyAcp = new AgyAcpClient(paths, agyBinary, redactor, log);

            var router = new ProviderRouter(store, log, agyBinary, agyUsage, agyAcp);
            var mcp = new McpClientService(_httpClient, log, redactor);
            var orchestrator = new AgentOrchestrator(router, store, log, agyAcp);
            var git = new GitService();
            var updater = new GitHubUpdateService(_httpClient, paths, log);

            var mainVm = new MainWindowViewModel(store, log, router, orchestrator, git, mcp, updater, windowStateService, agyBinary, agyUsage);
            var mainWindow = new MainWindow { DataContext = mainVm };
            desktop.MainWindow = mainWindow;

            _notifications = new WindowsNotificationService(paths.DataDirectory, log);
            _notifications.Register(() =>
                Dispatcher.UIThread.Post(() => WindowsNotificationService.ForceBringToForeground(mainWindow)));
            mainVm.DesktopNotificationRequested = (title, body, kind, forceTest) =>
                _notifications?.Notify(mainWindow, mainVm.CurrentSettings, title, body, kind, forceTest);

            _scheduler = new AutomationSchedulerService(
                () => mainVm.GetAutomationsSnapshot(),
                (task, ct) => mainVm.RunAutomationBackgroundAsync(task, ct),
                (msg, ex) => log.Error("Automation", msg, ex));
            _scheduler.Start();

            if (Program.InstanceGuard is not null)
            {
                Program.InstanceGuard.ActivateRequested += () =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (mainWindow.WindowState == Avalonia.Controls.WindowState.Minimized)
                        {
                            mainWindow.WindowState = Avalonia.Controls.WindowState.Normal;
                        }
                        mainWindow.Show();
                        mainWindow.Activate();
                        mainWindow.Topmost = true;
                        mainWindow.Topmost = false;
                        mainVm.ShowToast("AgyDesk is already running. Focused existing window.", "info");
                    });
                };
                Program.InstanceGuard.StartListening();
            }

            desktop.Exit += (_, _) =>
            {
                _scheduler?.Dispose();
                mainVm.Dispose();
                _notifications?.Dispose();
                store.Dispose();
                _httpClient?.Dispose();
                log.Info("App", "AgyDesk exited cleanly.");
            };

            log.Info("App", $"AgyDesk v{GitHubUpdateService.CurrentVersion} started (portable data: {paths.DataDirectory}).");
        }

        base.OnFrameworkInitializationCompleted();
    }
}
