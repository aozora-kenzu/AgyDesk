using AgyDesk.Core.Models;
using AgyDesk.Core.Storage;

namespace AgyDesk.Core.SystemServices;

// Area kerja monitor dalam piksel fisik beserta faktor skala DPI (1.0, 1.25, 1.5, 2.0, dst.)
public readonly record struct MonitorWorkArea(
    double X,
    double Y,
    double Width,
    double Height,
    double Scaling = 1.0,
    bool IsPrimary = false);

// Penyimpanan dan validasi batas posisi/ukuran window portable terhadap monitor aktif
public sealed class WindowStateService
{
    private const double DefaultWidth = 1360;
    private const double DefaultHeight = 840;
    private const double MinWindowWidth = 920;
    private const double MinWindowHeight = 600;
    private const double MinimizedSentinelThreshold = -10000;

    private readonly PortablePaths _paths;

    public WindowStateService(PortablePaths paths)
    {
        _paths = paths;
    }

    public WindowState Load()
        => JsonFileStore.LoadOrDefault(_paths.WindowStateFile, () => new WindowState());

    public void Save(WindowState state)
        => JsonFileStore.SaveAtomic(_paths.WindowStateFile, state);

    public static bool IsValidWindowCoordinates(double x, double y)
        => double.IsFinite(x) && double.IsFinite(y) && x > MinimizedSentinelThreshold && y > MinimizedSentinelThreshold;

    public static WindowState ClampToVirtualBounds(WindowState state, double minX, double minY, double maxX, double maxY)
    {
        var rawWidth = double.IsFinite(state.Width) && state.Width > 0 ? state.Width : DefaultWidth;
        var rawHeight = double.IsFinite(state.Height) && state.Height > 0 ? state.Height : DefaultHeight;
        var width = Math.Clamp(rawWidth, MinWindowWidth, Math.Max(MinWindowWidth, maxX - minX));
        var height = Math.Clamp(rawHeight, MinWindowHeight, Math.Max(MinWindowHeight, maxY - minY));
        var x = IsValidWindowCoordinates(state.X, state.Y)
            ? Math.Clamp(state.X, minX, Math.Max(minX, maxX - width))
            : minX + Math.Max(0, (maxX - minX - width) / 2.0);
        var y = IsValidWindowCoordinates(state.X, state.Y)
            ? Math.Clamp(state.Y, minY, Math.Max(minY, maxY - height))
            : minY + Math.Max(0, (maxY - minY - height) / 2.0);

        return new WindowState
        {
            X = x,
            Y = y,
            Width = width,
            Height = height,
            IsMaximized = state.IsMaximized
        };
    }

    // Clamp per monitor dengan memperhitungkan DPI scaling (DIP vs physical px) agar window tidak terjebak di dead-zone L-shaped atau koordinat minimized (-32000)
    public static WindowState ClampToMonitors(WindowState state, IReadOnlyList<MonitorWorkArea> monitors)
    {
        var rawWidth = double.IsFinite(state.Width) && state.Width > 0 ? state.Width : DefaultWidth;
        var rawHeight = double.IsFinite(state.Height) && state.Height > 0 ? state.Height : DefaultHeight;

        if (monitors is null || monitors.Count == 0)
        {
            return new WindowState
            {
                X = IsValidWindowCoordinates(state.X, state.Y) ? state.X : 120,
                Y = IsValidWindowCoordinates(state.X, state.Y) ? state.Y : 70,
                Width = Math.Max(MinWindowWidth, rawWidth),
                Height = Math.Max(MinWindowHeight, rawHeight),
                IsMaximized = state.IsMaximized
            };
        }

        var validCoords = IsValidWindowCoordinates(state.X, state.Y);
        MonitorWorkArea target;

        if (!validCoords)
        {
            target = monitors.FirstOrDefault(m => m.IsPrimary);
            if (target.Width <= 0 || target.Height <= 0)
            {
                target = monitors[0];
            }
        }
        else
        {
            target = SelectBestMonitor(state.X, state.Y, rawWidth, rawHeight, monitors);
        }

        var scaling = NormalizeScaling(target.Scaling);
        var logicalMaxW = Math.Max(1.0, target.Width / scaling);
        var logicalMaxH = Math.Max(1.0, target.Height / scaling);
        var minW = Math.Min(MinWindowWidth, logicalMaxW);
        var minH = Math.Min(MinWindowHeight, logicalMaxH);

        var width = Math.Clamp(rawWidth, minW, logicalMaxW);
        var height = Math.Clamp(rawHeight, minH, logicalMaxH);
        var physW = width * scaling;
        var physH = height * scaling;

        double x;
        double y;
        if (!validCoords)
        {
            x = target.X + Math.Max(0, (target.Width - physW) / 2.0);
            y = target.Y + Math.Max(0, (target.Height - physH) / 2.0);
        }
        else
        {
            var maxValidX = Math.Max(target.X, target.X + target.Width - physW);
            var maxValidY = Math.Max(target.Y, target.Y + target.Height - physH);
            x = Math.Clamp(state.X, target.X, maxValidX);
            y = Math.Clamp(state.Y, target.Y, maxValidY);
        }

        return new WindowState
        {
            X = Math.Round(x),
            Y = Math.Round(y),
            Width = Math.Round(width),
            Height = Math.Round(height),
            IsMaximized = state.IsMaximized
        };
    }

    private static MonitorWorkArea SelectBestMonitor(
        double x,
        double y,
        double dipWidth,
        double dipHeight,
        IReadOnlyList<MonitorWorkArea> monitors)
    {
        MonitorWorkArea? bestOverlapMonitor = null;
        double bestOverlapArea = 0;

        MonitorWorkArea? nearestMonitor = null;
        double nearestDistSq = double.MaxValue;

        foreach (var m in monitors)
        {
            if (m.Width <= 0 || m.Height <= 0) continue;
            var scaling = NormalizeScaling(m.Scaling);
            var physW = dipWidth * scaling;
            var physH = dipHeight * scaling;

            var overlapW = Math.Min(x + physW, m.X + m.Width) - Math.Max(x, m.X);
            var overlapH = Math.Min(y + physH, m.Y + m.Height) - Math.Max(y, m.Y);
            if (overlapW > 0 && overlapH > 0)
            {
                var area = overlapW * overlapH;
                if (area > bestOverlapArea)
                {
                    bestOverlapArea = area;
                    bestOverlapMonitor = m;
                }
            }

            // Jika window berada di dead-zone L-shaped / monitor lama sudah dicabut, pilih monitor terdekat
            var centerX = x + (physW / 2.0);
            var centerY = y + (physH / 2.0);
            var clampedX = Math.Clamp(centerX, m.X, m.X + m.Width);
            var clampedY = Math.Clamp(centerY, m.Y, m.Y + m.Height);
            var dx = centerX - clampedX;
            var dy = centerY - clampedY;
            var distSq = (dx * dx) + (dy * dy);
            if (distSq < nearestDistSq)
            {
                nearestDistSq = distSq;
                nearestMonitor = m;
            }
        }

        if (bestOverlapMonitor.HasValue) return bestOverlapMonitor.Value;
        if (nearestMonitor.HasValue) return nearestMonitor.Value;
        return monitors[0];
    }

    private static double NormalizeScaling(double scaling)
        => double.IsFinite(scaling) && scaling > 0.1 ? scaling : 1.0;
}
