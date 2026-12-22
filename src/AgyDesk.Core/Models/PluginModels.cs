using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace AgyDesk.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum McpTransport
{
    Stdio,
    Http
}

// Konfigurasi plugin MCP / Custom Tool server (mendukung INotifyPropertyChanged agar UI reaktif saat toggle/discover)
public sealed class McpPluginConfig : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private string _description = string.Empty;
    private McpTransport _transport = McpTransport.Stdio;
    private string _command = string.Empty;
    private string _arguments = string.Empty;
    private string _endpointUrl = string.Empty;
    private bool _enabled;
    private List<McpToolDefinition> _discoveredTools = [];
    private string _lastStatus = "Not tested";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];

    public string Name
    {
        get => _name;
        set => SetField(ref _name, value);
    }

    public string Description
    {
        get => _description;
        set => SetField(ref _description, value);
    }

    public McpTransport Transport
    {
        get => _transport;
        set
        {
            if (SetField(ref _transport, value))
            {
                OnPropertyChanged(nameof(DisplayTarget));
                OnPropertyChanged(nameof(TransportBadge));
            }
        }
    }

    public string Command
    {
        get => _command;
        set
        {
            if (SetField(ref _command, value))
            {
                OnPropertyChanged(nameof(DisplayTarget));
            }
        }
    }

    public string Arguments
    {
        get => _arguments;
        set
        {
            if (SetField(ref _arguments, value))
            {
                OnPropertyChanged(nameof(DisplayTarget));
            }
        }
    }

    public string EndpointUrl
    {
        get => _endpointUrl;
        set
        {
            if (SetField(ref _endpointUrl, value))
            {
                OnPropertyChanged(nameof(DisplayTarget));
            }
        }
    }

    public Dictionary<string, string> EnvironmentVariables { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool Enabled
    {
        get => _enabled;
        set => SetField(ref _enabled, value);
    }

    public List<McpToolDefinition> DiscoveredTools
    {
        get => _discoveredTools;
        set => SetField(ref _discoveredTools, value ?? []);
    }

    public string LastStatus
    {
        get => _lastStatus;
        set => SetField(ref _lastStatus, value);
    }

    [JsonIgnore]
    public string TransportBadge => Transport == McpTransport.Http ? "HTTP" : "Stdio";

    [JsonIgnore]
    public string DisplayTarget => Transport == McpTransport.Http
        ? EndpointUrl
        : (string.IsNullOrWhiteSpace(Arguments) ? Command : $"{Command} {Arguments}".Trim());

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class McpToolDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string InputSchemaJson { get; set; } = "{\"type\":\"object\",\"properties\":{}}";
}
