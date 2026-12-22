using System.Text.RegularExpressions;
using AgyDesk.Core.Models;

namespace AgyDesk.Core.Agent;

public enum ToolRiskLevel
{
    ReadOnly,
    FileWrite,
    ShellSafe,
    ShellSensitive
}

// Evaluasi izin lokal (RequestReview / Auto / Turbo) untuk setiap pemanggilan tool
public static partial class PermissionPolicy
{
    public static ToolRiskLevel Classify(string toolName, string? commandText = null)
    {
        return toolName.ToLowerInvariant() switch
        {
            "read_file" or "list_directory" or "search_files" or "git_status" or "git_diff" => ToolRiskLevel.ReadOnly,
            "write_file" or "edit_file" => ToolRiskLevel.FileWrite,
            "run_command" => IsSensitiveCommand(commandText) ? ToolRiskLevel.ShellSensitive : ToolRiskLevel.ShellSafe,
            _ => ToolRiskLevel.ShellSensitive
        };
    }

    public static bool RequiresApproval(PermissionMode mode, ToolRiskLevel risk) => mode switch
    {
        PermissionMode.Turbo => false,
        PermissionMode.Auto => risk == ToolRiskLevel.ShellSensitive,
        _ => risk != ToolRiskLevel.ReadOnly
    };

    private static bool IsSensitiveCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            // Fail-closed: perintah shell kosong/tidak diketahui tetap dianggap sensitif
            return true;
        }

        try
        {
            return DestructiveCommandRegex().IsMatch(command);
        }
        catch (RegexMatchTimeoutException)
        {
            // Fail-closed bila input memicu timeout regex
            return true;
        }
    }

    [GeneratedRegex(
        @"\b(?:" +
        @"rm(?:\.exe)?\s+(?:[^\r\n;|&]*?(?:-(?:[a-z]*r[a-z]*f|[a-z]*f[a-z]*r)|--recursive\b|--force\b|-recurse\b|-force\b|-r\s+-f\b|-f\s+-r\b))" +
        @"|(?:remove-item|ri|del|erase|rmdir|rd)(?:\.exe)?\s+(?:[^\r\n;|&]*?(?:/[sqf]\b|-recurse\b|-force\b|-r\b))" +
        @"|format(?:\.com)?\s+[a-z]:" +
        @"|diskpart(?:\.exe)?" +
        @"|reg(?:\.exe)?\s+(?:delete|add|import|restore)\b" +
        @"|git(?:\.exe)?\s+(?:push\s+[^\r\n;|&]*?(?:--force\b|--force-with-lease\b|-f\b)|reset\s+--hard\b|clean\s+[^\r\n;|&]*?-[a-z]*f)" +
        @"|shutdown(?:\.exe)?\b|restart-computer\b|stop-computer\b" +
        @"|netsh(?:\.exe)?\b|bcdedit(?:\.exe)?\b|icacls(?:\.exe)?\b|takeown(?:\.exe)?\b" +
        @"|sc(?:\.exe)?\s+(?:delete|stop|config|create)\b" +
        @"|chmod\s+(?:[^\r\n;|&]*?\b777\b)" +
        @"|(?:curl|wget)(?:\.exe)?\s+[^|\r\n]*\|\s*(?:/[^\s|]*/)?(?:sh|bash|zsh|pwsh|powershell|iex)\b" +
        @"|(?:irm|iwr|invoke-restmethod|invoke-webrequest)\b[^|\r\n]*\|\s*(?:iex|invoke-expression|pwsh|powershell)\b" +
        @")",
        RegexOptions.IgnoreCase | RegexOptions.Singleline,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex DestructiveCommandRegex();
}
