using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AgyDesk.App.ViewModels;
using AgyDesk.Core.Models;
using AgyDesk.Core.SystemServices;

namespace AgyDesk.App.Views;

public sealed partial class MainWindow : Window
{
    private bool _isResizingSidebar;
    private double _resizeStartX;
    private double _resizeStartWidth;
    private bool _isResizingRightPanel;
    private double _rightResizeStartX;
    private double _rightResizeStartWidth;
    private double _lastNormalX = 120;
    private double _lastNormalY = 70;
    private double _lastNormalWidth = 1360;
    private double _lastNormalHeight = 840;
    private MainWindowViewModel? _subscribedVm;
    private PropertyChangedEventHandler? _vmPropertyChangedHandler;
    private long _lastIdleEscapeTickMs;

    public MainWindow()
    {
        InitializeComponent();
        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
        KeyDown += OnGlobalKeyDown;
        PositionChanged += (_, _) => TrackNormalBounds();
        PropertyChanged += (_, args) =>
        {
            if (args.Property == BoundsProperty || args.Property == WindowStateProperty)
            {
                TrackNormalBounds();
            }
        };
    }

    private void TrackNormalBounds()
    {
        if (WindowState == Avalonia.Controls.WindowState.Normal &&
            Width >= 400 &&
            Height >= 300 &&
            WindowStateService.IsValidWindowCoordinates(Position.X, Position.Y))
        {
            _lastNormalX = Position.X;
            _lastNormalY = Position.Y;
            _lastNormalWidth = Width;
            _lastNormalHeight = Height;
        }
    }

    private MainWindowViewModel? Vm => DataContext as MainWindowViewModel;

    private void UnsubscribeVm()
    {
        if (_subscribedVm is not null && _vmPropertyChangedHandler is not null)
        {
            _subscribedVm.PropertyChanged -= _vmPropertyChangedHandler;
        }
        _subscribedVm = null;
        _vmPropertyChangedHandler = null;
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        if (Vm is null) return;
        UnsubscribeVm();
        var vm = Vm;
        _vmPropertyChangedHandler = (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.IsRenameModalOpen) && vm.IsRenameModalOpen)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    RenameTitleBox.Focus();
                    RenameTitleBox.SelectAll();
                });
            }
        };
        vm.PropertyChanged += _vmPropertyChangedHandler;
        _subscribedVm = vm;

        var saved = vm.WindowStateService.Load();

        var screens = Screens.All;
        if (screens.Count > 0)
        {
            var monitors = screens
                .Select(s => new MonitorWorkArea(
                    s.WorkingArea.X,
                    s.WorkingArea.Y,
                    s.WorkingArea.Width,
                    s.WorkingArea.Height,
                    s.Scaling,
                    s.IsPrimary))
                .ToList();
            var clamped = WindowStateService.ClampToMonitors(saved, monitors);
            Width = clamped.Width;
            Height = clamped.Height;
            Position = new PixelPoint((int)clamped.X, (int)clamped.Y);
            _lastNormalX = clamped.X;
            _lastNormalY = clamped.Y;
            _lastNormalWidth = clamped.Width;
            _lastNormalHeight = clamped.Height;
            if (clamped.IsMaximized)
            {
                WindowState = Avalonia.Controls.WindowState.Maximized;
            }
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        UnsubscribeVm();
        if (Vm is null) return;
        var isMax = WindowState == Avalonia.Controls.WindowState.Maximized;
        var useTrackedNormal = WindowState != Avalonia.Controls.WindowState.Normal ||
                               !WindowStateService.IsValidWindowCoordinates(Position.X, Position.Y) ||
                               Width < 400 ||
                               Height < 300;
        var state = new AgyDesk.Core.Models.WindowState
        {
            X = useTrackedNormal ? _lastNormalX : Position.X,
            Y = useTrackedNormal ? _lastNormalY : Position.Y,
            Width = useTrackedNormal ? _lastNormalWidth : Width,
            Height = useTrackedNormal ? _lastNormalHeight : Height,
            IsMaximized = isMax
        };
        Vm.WindowStateService.Save(state);
    }

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.Key == Key.K)
            {
                e.Handled = true;
                Vm.ToggleSearchCommand.Execute(null);
            }
            else if (e.Key == Key.B)
            {
                e.Handled = true;
                Vm.ToggleSidebarCommand.Execute(null);
            }
            else if (e.Key == Key.N)
            {
                e.Handled = true;
                Vm.NewConversationCommand.Execute(null);
            }
        }
        else if (e.Key == Key.Escape)
        {
            // Ikuti urutan z-order overlay dari paling atas ke bawah agar modal teratas tertutup lebih dulu
            // (Overlay MainWindow berada di atas ChatView, sehingga IsImagePreviewOpen di dalam ChatView diperiksa paling akhir)
            if (Vm.IsRewindModalOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.CancelRewindCommand.Execute(null);
            }
            else if (Vm.IsRenameModalOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.CancelRenameConversationCommand.Execute(null);
            }
            else if (Vm.IsConfirmOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.CancelConfirmCommand.Execute(null);
            }
            else if (Vm.IsSearchOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.IsSearchOpen = false;
            }
            else if (Vm.IsAboutOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.IsAboutOpen = false;
            }
            else if (Vm.IsSettingsOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.IsSettingsOpen = false;
            }
            else if (Vm.IsImagePreviewOpen)
            {
                _lastIdleEscapeTickMs = 0;
                e.Handled = true;
                Vm.CloseImagePreviewCommand.Execute(null);
            }
            else if (Vm.IsChatView && !Vm.IsGenerating && Vm.Messages.Count > 0)
            {
                // Double-Esc dalam 450ms membuka picker /rewind (selaras perilaku agy v1.6.2)
                var now = Environment.TickCount64;
                if (_lastIdleEscapeTickMs > 0 && now - _lastIdleEscapeTickMs <= 450)
                {
                    _lastIdleEscapeTickMs = 0;
                    e.Handled = true;
                    Vm.OpenRewindModalCommand.Execute(null);
                }
                else
                {
                    _lastIdleEscapeTickMs = now;
                }
            }
            else
            {
                _lastIdleEscapeTickMs = 0;
            }
        }
    }

    private void OnRenameBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is null) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Vm.ConfirmRenameConversationCommand.Execute(null);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Vm.CancelRenameConversationCommand.Execute(null);
        }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is Border or TextBlock or DockPanel)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Border or TextBlock or DockPanel)
        {
            ToggleMaximize();
        }
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
        => WindowState = Avalonia.Controls.WindowState.Minimized;

    private void OnMaximizeRestoreClick(object? sender, RoutedEventArgs e)
        => ToggleMaximize();

    private void ToggleMaximize()
        => WindowState = WindowState == Avalonia.Controls.WindowState.Maximized
            ? Avalonia.Controls.WindowState.Normal
            : Avalonia.Controls.WindowState.Maximized;

    private void OnCloseClick(object? sender, RoutedEventArgs e)
        => Close();

    private void OnExitClick(object? sender, RoutedEventArgs e)
        => Close();

    private async void OnAddProjectClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is null) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Add Project Folder",
                AllowMultiple = false
            });

            var path = folders.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                Vm.AddProjectFolder(path);
            }
        }
        catch (Exception ex)
        {
            Vm?.ShowToast($"Failed to select project folder: {ex.Message}", "error");
        }
    }

    private async void OnExportMarkdownClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is null) return;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export Conversation",
                SuggestedFileName = "conversation.md",
                DefaultExtension = "md"
            });
            if (file is null) return;

            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(Vm.ExportConversationMarkdown());
            Vm.ShowToast("Conversation exported to Markdown.", "success");
        }
        catch (Exception ex)
        {
            Vm?.ShowToast($"Failed to export conversation: {ex.Message}", "error");
        }
    }

    private void OnOpenGitHubClick(object? sender, RoutedEventArgs e)
        => OpenUrl("https://github.com/aozora-kenzu");

    private void OnOpenTelegramClick(object? sender, RoutedEventArgs e)
        => OpenUrl("https://t.me/AozoraKZ");

    private void OnSidebarResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _isResizingSidebar = true;
        _resizeStartX = e.GetPosition(this).X;
        _resizeStartWidth = Vm.SidebarWidth;
        e.Pointer.Capture(SidebarResizeHandle);
        e.Handled = true;
    }

    private void OnSidebarResizeMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizingSidebar || Vm is null) return;
        var delta = e.GetPosition(this).X - _resizeStartX;
        Vm.SidebarWidth = Math.Clamp(Math.Round(_resizeStartWidth + delta), 200, 480);
        e.Handled = true;
    }

    private void OnSidebarResizeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isResizingSidebar || Vm is null) return;
        _isResizingSidebar = false;
        e.Pointer.Capture(null);
        Vm.SaveSidebarWidth(Vm.SidebarWidth);
        e.Handled = true;
    }

    private void OnSidebarResizeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is null) return;
        Vm.AutoFitSidebarWidth();
        Vm.SaveSidebarWidth(Vm.SidebarWidth);
        e.Handled = true;
    }

    private void OnRightPanelResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _isResizingRightPanel = true;
        _rightResizeStartX = e.GetPosition(this).X;
        _rightResizeStartWidth = Vm.RightPanelWidth;
        e.Pointer.Capture(RightPanelResizeHandle);
        e.Handled = true;
    }

    private void OnRightPanelResizeMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizingRightPanel || Vm is null) return;
        // Arah drag kanan berlawanan dengan sidebar kiri (drag ke kiri = perlebar)
        var delta = e.GetPosition(this).X - _rightResizeStartX;
        var maxAllowed = Math.Min(780, Math.Max(340, Bounds.Width - 420));
        Vm.RightPanelWidth = Math.Clamp(Math.Round(_rightResizeStartWidth - delta), 300, maxAllowed);
        e.Handled = true;
    }

    private void OnRightPanelResizeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isResizingRightPanel || Vm is null) return;
        _isResizingRightPanel = false;
        e.Pointer.Capture(null);
        Vm.SaveRightPanelWidth(Vm.RightPanelWidth);
        e.Handled = true;
    }

    private void OnRightPanelResizeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is null) return;
        Vm.SaveRightPanelWidth(420);
        e.Handled = true;
    }

    private async void OnBrowseAgyExecutableClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Vm is null) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select Antigravity CLI Executable (agy.exe)",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Executable") { Patterns = ["agy.exe", "*.exe", "*.cmd", "*.bat"] },
                    FilePickerFileTypes.All
                ]
            });

            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                Vm.AgyExecutablePath = path;
                await Vm.SaveAgySettingsCommand.ExecuteAsync(null);
            }
        }
        catch (Exception ex)
        {
            Vm?.ShowToast($"Failed to select executable: {ex.Message}", "error");
        }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { /* abaikan bila tidak ada browser default */ }
    }
}
