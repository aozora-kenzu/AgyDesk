using System.Collections.Concurrent;
using Cronos;
using AgyDesk.Core.Models;

namespace AgyDesk.Core.Automations;

// Penjadwal latar untuk tugas Automation berbasis interval menit maupun ekspresi Cron 5-field (Cronos)
public sealed class AutomationSchedulerService : IDisposable
{
    private readonly Func<IReadOnlyList<AutomationTask>> _getTasks;
    private readonly Func<AutomationTask, CancellationToken, Task> _executeTask;
    private readonly Action<string, Exception>? _onError;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, Task> _inFlightTasks = new(StringComparer.OrdinalIgnoreCase);
    private PeriodicTimer? _timer;
    private Task? _loopTask;
    private int _disposed;

    public AutomationSchedulerService(
        Func<IReadOnlyList<AutomationTask>> getTasks,
        Func<AutomationTask, CancellationToken, Task> executeTask,
        Action<string, Exception>? onError = null)
    {
        _getTasks = getTasks;
        _executeTask = executeTask;
        _onError = onError;
    }

    public void Start()
    {
        if (_loopTask is not null || Volatile.Read(ref _disposed) != 0) return;
        _timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        _loopTask = Task.Run(RunLoopAsync);
    }

    private async Task RunLoopAsync()
    {
        try
        {
            while (_timer is not null && await _timer.WaitForNextTickAsync(_cts.Token))
            {
                var now = DateTimeOffset.UtcNow;
                IReadOnlyList<AutomationTask> snapshot;
                try
                {
                    snapshot = _getTasks();
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !_cts.IsCancellationRequested)
                {
                    _onError?.Invoke("Failed to snapshot scheduled automations", ex);
                    continue;
                }

                // Jalankan setiap task yang jatuh tempo secara konkuren per ID agar 1 prompt lama tidak memblokir jadwal lain
                foreach (var task in snapshot.Where(t => IsDue(t, now)))
                {
                    if (_cts.IsCancellationRequested) break;
                    var taskKey = string.IsNullOrWhiteSpace(task.Id) ? task.Name : task.Id;
                    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!_inFlightTasks.TryAdd(taskKey, tcs.Task)) continue;

                    var captured = task;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _executeTask(captured, _cts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                        {
                        }
                        catch (Exception ex)
                        {
                            _onError?.Invoke($"Scheduled automation '{captured.Name}' failed", ex);
                        }
                        finally
                        {
                            _inFlightTasks.TryRemove(taskKey, out _);
                            tcs.TrySetResult();
                        }
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Berhenti normal saat aplikasi ditutup
        }
    }

    public static bool TryParseCron(string? raw, out CronExpression? parsed, out string? error)
    {
        parsed = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        try
        {
            parsed = CronExpression.Parse(raw.Trim(), CronFormat.Standard);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static DateTimeOffset? GetNextOccurrenceUtc(AutomationTask task, DateTimeOffset fromUtc, TimeZoneInfo? timeZone = null)
    {
        var tz = timeZone ?? TimeZoneInfo.Local;
        if (TryParseCron(task.CronExpression, out var cron, out _) && cron is not null)
        {
            return cron.GetNextOccurrence(fromUtc, tz);
        }

        if (task.IntervalMinutes > 0)
        {
            var anchor = task.LastRunAt?.ToUniversalTime() ?? fromUtc;
            return anchor.AddMinutes(task.IntervalMinutes);
        }

        return null;
    }

    public static bool IsDue(AutomationTask task, DateTimeOffset nowUtc, TimeZoneInfo? timeZone = null)
    {
        if (!task.Enabled || string.IsNullOrWhiteSpace(task.Prompt))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(task.CronExpression))
        {
            if (!TryParseCron(task.CronExpression, out var cron, out _) || cron is null)
            {
                return false;
            }

            var tz = timeZone ?? TimeZoneInfo.Local;
            var now = nowUtc.ToUniversalTime();
            // Jangkar cron baru ke waktu dibuat agar tidak langsung misfire saat baru dibuat
            var reference = task.LastRunAt?.ToUniversalTime()
                            ?? (task.CreatedAt != default ? task.CreatedAt.ToUniversalTime() : now);
            var next = cron.GetNextOccurrence(reference, tz);
            return next.HasValue && next.Value <= now;
        }

        if (task.IntervalMinutes <= 0)
        {
            return false;
        }

        if (task.LastRunAt is null)
        {
            return true;
        }

        return (nowUtc - task.LastRunAt.Value).TotalMinutes >= task.IntervalMinutes;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _timer?.Dispose(); } catch { }
        try { _loopTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        var running = _inFlightTasks.Values.ToArray();
        if (running.Length > 0)
        {
            try { Task.WaitAll(running, TimeSpan.FromSeconds(2)); } catch { }
        }
        _cts.Dispose();
    }
}
