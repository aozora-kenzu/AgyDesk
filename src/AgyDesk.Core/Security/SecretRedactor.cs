using System.Text.RegularExpressions;

namespace AgyDesk.Core.Security;

// Redaksi otomatis API key, OAuth token, JWT, header rahasia, dan secret yang terdaftar sebelum ditulis ke log
public sealed partial class SecretRedactor
{
    public const string Replacement = "[REDACTED]";
    public const string DefaultScope = "default";
    private readonly Lock _lock = new();
    private readonly Dictionary<string, HashSet<string>> _scopedSecrets = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex[] SecretPatterns =
    [
        OpenAiOrAntRegex(),
        OpenRouterRegex(),
        GitHubClassicRegex(),
        GitHubFineGrainedRegex(),
        GeminiKeyRegex(),
        GoogleOAuthAccessRegex(),
        GoogleOAuthRefreshRegex(),
        JwtTokenRegex(),
        BearerHeaderRegex(),
        ApiKeyHeaderRegex(),
        JsonSecretFieldRegex()
    ];

    public void RegisterSecret(string? secret, string scope = DefaultScope)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Trim().Length < 8)
        {
            return;
        }

        var scopeKey = string.IsNullOrWhiteSpace(scope) ? DefaultScope : scope.Trim();
        lock (_lock)
        {
            if (!_scopedSecrets.TryGetValue(scopeKey, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _scopedSecrets[scopeKey] = set;
            }
            set.Add(secret.Trim());
        }
    }

    public void SetScopedSecrets(string scope, IEnumerable<string?> secrets)
    {
        var scopeKey = string.IsNullOrWhiteSpace(scope) ? DefaultScope : scope.Trim();
        var next = new HashSet<string>(StringComparer.Ordinal);
        if (secrets is not null)
        {
            foreach (var s in secrets)
            {
                if (!string.IsNullOrWhiteSpace(s) && s.Trim().Length >= 8)
                {
                    next.Add(s.Trim());
                }
            }
        }

        lock (_lock)
        {
            if (next.Count == 0)
            {
                _scopedSecrets.Remove(scopeKey);
            }
            else
            {
                _scopedSecrets[scopeKey] = next;
            }
        }
    }

    public void ClearScope(string scope)
    {
        var scopeKey = string.IsNullOrWhiteSpace(scope) ? DefaultScope : scope.Trim();
        lock (_lock)
        {
            _scopedSecrets.Remove(scopeKey);
        }
    }

    public void ClearRegistered()
    {
        lock (_lock)
        {
            _scopedSecrets.Clear();
        }
    }

    public string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var result = input;

        string[] snapshot;
        lock (_lock)
        {
            if (_scopedSecrets.Count == 0)
            {
                snapshot = [];
            }
            else
            {
                var merged = new HashSet<string>(StringComparer.Ordinal);
                foreach (var set in _scopedSecrets.Values)
                {
                    merged.UnionWith(set);
                }
                snapshot = merged.Count == 0 ? [] : [.. merged.OrderByDescending(s => s.Length)];
            }
        }

        foreach (var secret in snapshot)
        {
            if (result.Contains(secret, StringComparison.Ordinal))
            {
                result = result.Replace(secret, Replacement, StringComparison.Ordinal);
            }
        }

        foreach (var regex in SecretPatterns)
        {
            result = regex.Replace(result, match =>
            {
                if (match.Groups.Count > 1 && match.Groups["secret"].Success)
                {
                    return match.Value.Replace(match.Groups["secret"].Value, Replacement, StringComparison.Ordinal);
                }
                return Replacement;
            });
        }

        return result;
    }

    [GeneratedRegex(@"\bsk-(?:ant-|proj-)?[A-Za-z0-9\-_]{16,}\b")]
    private static partial Regex OpenAiOrAntRegex();

    [GeneratedRegex(@"\bsk-or-v1-[A-Za-z0-9]{16,}\b")]
    private static partial Regex OpenRouterRegex();

    [GeneratedRegex(@"\bgh[pousr]_[A-Za-z0-9]{20,}\b")]
    private static partial Regex GitHubClassicRegex();

    [GeneratedRegex(@"\bgithub_pat_[A-Za-z0-9_]{20,}\b")]
    private static partial Regex GitHubFineGrainedRegex();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z\-_]{25,}\b")]
    private static partial Regex GeminiKeyRegex();

    [GeneratedRegex(@"\bya29\.[0-9A-Za-z\-_]{20,}\b")]
    private static partial Regex GoogleOAuthAccessRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])1//[0-9A-Za-z\-_]{20,}\b")]
    private static partial Regex GoogleOAuthRefreshRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9\-_]{10,}\.eyJ[A-Za-z0-9\-_]{10,}\.[A-Za-z0-9\-_]{10,}\b")]
    private static partial Regex JwtTokenRegex();

    [GeneratedRegex(@"(?i)(Authorization\s*:\s*Bearer\s+)(?<secret>[^\s""',;}]{12,})")]
    private static partial Regex BearerHeaderRegex();

    [GeneratedRegex(@"(?i)((?:x-goog-api-key|x-api-key)\s*[:=]\s*""?)(?<secret>[^\s""',;}]{12,})")]
    private static partial Regex ApiKeyHeaderRegex();

    [GeneratedRegex(@"(?i)(""(?:access_token|refresh_token|id_token|api_key|apiKey|client_secret)""\s*:\s*"")(?<secret>[^""\\]{10,})("")")]
    private static partial Regex JsonSecretFieldRegex();
}
