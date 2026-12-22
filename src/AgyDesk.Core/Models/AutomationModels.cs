using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AgyDesk.Core.Models;

// Tugas otomatisasi terjadwal (mendukung INotifyPropertyChanged agar status & tombol toggle di UI langsung terbarui)
public sealed class AutomationTask : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private string _scheduleExpression = "Every 60 min";
    private string _cronExpression = string.Empty;
    private int _intervalMinutes = 60;
    private string _prompt = string.Empty;
    private bool _enabled;
    private DateTimeOffset? _lastRunAt;
    private string _lastStatus = "Never run";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];

    public string Name
    {
        get => _name;
        set => SetField(ref _name, value);
    }

    public string ScheduleExpression
    {
        get => _scheduleExpression;
        set => SetField(ref _scheduleExpression, value);
    }

    public string CronExpression
    {
        get => _cronExpression;
        set => SetField(ref _cronExpression, value);
    }

    public int IntervalMinutes
    {
        get => _intervalMinutes;
        set => SetField(ref _intervalMinutes, value);
    }

    public string? ProjectId { get; set; }
    public string? ProviderId { get; set; }
    public string? ModelId { get; set; }

    public string Prompt
    {
        get => _prompt;
        set => SetField(ref _prompt, value);
    }

    public PermissionMode PermissionMode { get; set; } = PermissionMode.RequestReview;

    public bool Enabled
    {
        get => _enabled;
        set => SetField(ref _enabled, value);
    }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? LastRunAt
    {
        get => _lastRunAt;
        set => SetField(ref _lastRunAt, value);
    }

    public string LastStatus
    {
        get => _lastStatus;
        set => SetField(ref _lastStatus, value);
    }

    public List<AutomationRunLog> RunLogs { get; set; } = [];

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }
}

public sealed class AutomationRunLog
{
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset FinishedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool Succeeded { get; set; }
    public string Summary { get; set; } = string.Empty;
}
