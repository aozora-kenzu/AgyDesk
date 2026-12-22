using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgyDesk.Core.Models;
using AgyDesk.Core.Storage;

namespace AgyDesk.Core.SystemServices;

// Pengecekan, unduh, verifikasi SHA-256, dan restart atomic update portable via GitHub Releases
public sealed class GitHubUpdateService
{
    public const string RepoOwner = "aozora-kenzu";
    public const string RepoName = "AgyDesk";
    public static string CurrentVersion { get; } = ResolveCurrentVersion();

    internal static string ResolveCurrentVersion()
    {
        var entry = Assembly.GetEntryAssembly();
        var asm = entry?.GetName().Name?.StartsWith("AgyDesk", StringComparison.OrdinalIgnoreCase) == true
            ? entry
            : typeof(GitHubUpdateService).Assembly;

        var infoVersion = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            return ExtractCleanVersion(infoVersion);
        }

        var v = asm.GetName().Version;
        return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.0.0";
    }

    internal static string ExtractCleanVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "1.0.0";
        }

        var cleaned = raw.Trim().TrimStart('v', 'V');
        var plusIdx = cleaned.IndexOf('+');
        if (plusIdx >= 0)
        {
            cleaned = cleaned[..plusIdx];
        }
        return string.IsNullOrWhiteSpace(cleaned) ? "1.0.0" : cleaned;
    }

    private readonly HttpClient _http;
    private readonly PortablePaths _paths;
    private readonly AppLogService _log;

    public GitHubUpdateService(HttpClient http, PortablePaths paths, AppLogService log)
    {
        _http = http;
        _paths = paths;
        _log = log;
    }

    public async Task<UpdateInfo> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        var url = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", $"AgyDesk/{CurrentVersion}");
        req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            return new UpdateInfo
            {
                IsUpdateAvailable = false,
                CurrentVersion = CurrentVersion,
                LatestVersion = CurrentVersion,
                ReleaseTitle = $"Unable to check updates (HTTP {(int)resp.StatusCode})"
            };
        }

        var json = await resp.Content.ReadAsStringAsync(ct);
        var root = JsonNode.Parse(json);
        var tag = root?["tag_name"]?.GetValue<string>()?.Trim() ?? CurrentVersion;
        var latest = tag.TrimStart('v', 'V');

        var exeUrl = string.Empty;
        var shaUrl = string.Empty;
        if (root?["assets"] is JsonArray assets)
        {
            foreach (var asset in assets)
            {
                var name = asset?["name"]?.GetValue<string>() ?? string.Empty;
                var dl = asset?["browser_download_url"]?.GetValue<string>() ?? string.Empty;
                if (name.Equals("AgyDesk.exe", StringComparison.OrdinalIgnoreCase))
                {
                    exeUrl = dl;
                }
                else if (name.Equals("AgyDesk.exe.sha256", StringComparison.OrdinalIgnoreCase))
                {
                    shaUrl = dl;
                }
            }
        }

        var info = new UpdateInfo
        {
            CurrentVersion = CurrentVersion,
            LatestVersion = latest,
            IsUpdateAvailable = CompareSemVer(latest, CurrentVersion) > 0,
            ReleaseTitle = root?["name"]?.GetValue<string>() ?? $"AgyDesk v{latest}",
            ReleaseNotes = root?["body"]?.GetValue<string>() ?? string.Empty,
            ReleasePageUrl = root?["html_url"]?.GetValue<string>() ?? $"https://github.com/{RepoOwner}/{RepoName}/releases",
            ExeDownloadUrl = exeUrl,
            Sha256DownloadUrl = shaUrl
        };

        _log.Info("Updater", $"Update check complete: current={CurrentVersion}, latest={latest}, available={info.IsUpdateAvailable}");
        return info;
    }

    public async Task<(bool Success, string Message, string? ScriptPath)> DownloadAndPrepareUpdateAsync(
        UpdateInfo info,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.ExeDownloadUrl))
        {
            return (false, "No AgyDesk.exe asset URL found in the latest release.", null);
        }

        if (string.IsNullOrWhiteSpace(info.Sha256DownloadUrl))
        {
            return (false, "Release is missing AgyDesk.exe.sha256 checksum asset. Update aborted for security.", null);
        }

        if (!IsTrustedUpdateUrl(info.ExeDownloadUrl))
        {
            return (false, "Untrusted AgyDesk.exe asset URL. Only HTTPS GitHub release URLs are allowed.", null);
        }

        if (!IsTrustedUpdateUrl(info.Sha256DownloadUrl))
        {
            return (false, "Untrusted AgyDesk.exe.sha256 checksum URL. Only HTTPS GitHub release URLs are allowed.", null);
        }

        _paths.EnsureDirectories();
        var safeVersion = SanitizeVersionForFileName(info.LatestVersion);
        var stagedExe = Path.Combine(_paths.UpdatesDirectory, $"AgyDesk-{safeVersion}.exe.new");

        try
        {
            progress?.Report("Downloading release binary...");
            using (var resp = await _http.GetAsync(info.ExeDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                var finalExeUri = resp.RequestMessage?.RequestUri?.AbsoluteUri;
                if (!string.IsNullOrWhiteSpace(finalExeUri) && !IsTrustedUpdateUrl(finalExeUri, allowRedirectCdn: true))
                {
                    return (false, "Update download redirected to an untrusted host. Aborted for security.", null);
                }
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(stagedExe);
                await src.CopyToAsync(dst, ct);
            }

            progress?.Report("Verifying SHA-256 checksum...");
            string shaText;
            using (var shaResp = await _http.GetAsync(info.Sha256DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                shaResp.EnsureSuccessStatusCode();
                var finalShaUri = shaResp.RequestMessage?.RequestUri?.AbsoluteUri;
                if (!string.IsNullOrWhiteSpace(finalShaUri) && !IsTrustedUpdateUrl(finalShaUri, allowRedirectCdn: true))
                {
                    try { File.Delete(stagedExe); } catch { }
                    return (false, "Checksum download redirected to an untrusted host. Aborted for security.", null);
                }
                shaText = await shaResp.Content.ReadAsStringAsync(ct);
            }
            var expected = ParseSha256(shaText);
            if (string.IsNullOrWhiteSpace(expected))
            {
                try { File.Delete(stagedExe); } catch { }
                return (false, "Invalid SHA-256 checksum file format. Update aborted for security.", null);
            }

            var actual = await ComputeSha256Async(stagedExe, ct);
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(stagedExe); } catch { }
                return (false, $"SHA-256 mismatch. Expected {expected}, got {actual}.", null);
            }

            var currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
            {
                try { File.Delete(stagedExe); } catch { }
                return (false, "Cannot locate running executable path.", null);
            }

            var backupExe = currentExe + ".bak";
            var workDir = Path.GetDirectoryName(currentExe) ?? _paths.AppDirectory;
            var scriptPath = Path.Combine(_paths.UpdatesDirectory, "apply-update.ps1");
            var pid = Environment.ProcessId;

            var script = $$"""
                $ErrorActionPreference = 'Stop'
                $targetPid = {{pid}}
                $currentExe = '{{currentExe.Replace("'", "''")}}'
                $stagedExe = '{{stagedExe.Replace("'", "''")}}'
                $backupExe = '{{backupExe.Replace("'", "''")}}'
                $workDir = '{{workDir.Replace("'", "''")}}'

                try {
                    Wait-Process -Id $targetPid -Timeout 30 -ErrorAction SilentlyContinue
                } catch { }
                Start-Sleep -Milliseconds 600

                try {
                    if (Test-Path -LiteralPath $backupExe) { Remove-Item -LiteralPath $backupExe -Force -ErrorAction SilentlyContinue }
                    Move-Item -LiteralPath $currentExe -Destination $backupExe -Force
                    Move-Item -LiteralPath $stagedExe -Destination $currentExe -Force
                    Start-Process -FilePath $currentExe -WorkingDirectory $workDir
                    Start-Sleep -Milliseconds 1500
                    if (Test-Path -LiteralPath $backupExe) { Remove-Item -LiteralPath $backupExe -Force -ErrorAction SilentlyContinue }
                } catch {
                    if ((Test-Path -LiteralPath $backupExe) -and -not (Test-Path -LiteralPath $currentExe)) {
                        Move-Item -LiteralPath $backupExe -Destination $currentExe -Force
                    }
                    Start-Process -FilePath $currentExe -WorkingDirectory $workDir
                } finally {
                    if ($PSCommandPath -and (Test-Path -LiteralPath $PSCommandPath)) {
                        Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
                    }
                }
                """;

            // Tulis dengan UTF-8 BOM agar PowerShell 5.1 tetap membaca path non-ASCII dengan benar
            await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);
            return (true, "Update staged and verified. Ready to restart.", scriptPath);
        }
        catch
        {
            if (File.Exists(stagedExe))
            {
                try { File.Delete(stagedExe); } catch { }
            }
            throw;
        }
    }

    internal static bool IsTrustedUpdateUrl(string? url, bool allowRedirectCdn = false)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host;
        var expectedRepoPrefix = $"/{RepoOwner}/{RepoName}/releases/";
        if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsolutePath.StartsWith(expectedRepoPrefix, StringComparison.OrdinalIgnoreCase);
        }

        if (allowRedirectCdn)
        {
            return host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                   || host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                   || host.Equals("github-releases.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    internal static string SanitizeVersionForFileName(string? version)
    {
        var raw = (version ?? string.Empty).Trim().TrimStart('v', 'V');
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_')
            {
                sb.Append(ch);
            }
        }
        var sanitized = sb.ToString();
        while (sanitized.Contains("..", StringComparison.Ordinal))
        {
            sanitized = sanitized.Replace("..", ".", StringComparison.Ordinal);
        }
        sanitized = sanitized.Trim('.');
        return string.IsNullOrWhiteSpace(sanitized) ? "latest" : sanitized;
    }

    // Bersihkan file cadangan .bak dan installer sementara sisa update sebelumnya agar folder portable tetap bersih
    public static void CleanupLeftoverBackups(string? processPath = null, string? updatesDirectory = null)
    {
        var exePath = string.IsNullOrWhiteSpace(processPath) ? Environment.ProcessPath : processPath;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var backupPath = exePath + ".bak";
            if (File.Exists(backupPath))
            {
                try { File.Delete(backupPath); } catch { }
            }
        }

        if (!string.IsNullOrWhiteSpace(updatesDirectory) && Directory.Exists(updatesDirectory))
        {
            var cutoffUtc = DateTime.UtcNow.AddMinutes(-2);
            try
            {
                foreach (var file in Directory.EnumerateFiles(updatesDirectory))
                {
                    var name = Path.GetFileName(file);
                    var isTempUpdaterArtifact = name.Equals("apply-update.ps1", StringComparison.OrdinalIgnoreCase)
                                                || (name.StartsWith("AgyDesk-", StringComparison.OrdinalIgnoreCase)
                                                    && name.EndsWith(".exe.new", StringComparison.OrdinalIgnoreCase))
                                                || (name.StartsWith("AgyDesk-update-", StringComparison.OrdinalIgnoreCase)
                                                    && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                    if (isTempUpdaterArtifact && File.GetLastWriteTimeUtc(file) < cutoffUtc)
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch { }
        }
    }

    public static void LaunchUpdaterScript(string scriptPath)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        Process.Start(psi);
    }

    public static int CompareSemVer(string a, string b)
    {
        var (pa, preA) = ParseSemVer(a);
        var (pb, preB) = ParseSemVer(b);
        for (var i = 0; i < 3; i++)
        {
            var cmp = pa[i].CompareTo(pb[i]);
            if (cmp != 0) return cmp;
        }

        // Rilis stabil (tanpa prerelease) selalu lebih tinggi daripada prerelease dengan angka sama (mis. 1.2.0 > 1.2.0-beta.1)
        if (string.IsNullOrEmpty(preA) && string.IsNullOrEmpty(preB)) return 0;
        if (string.IsNullOrEmpty(preA)) return 1;
        if (string.IsNullOrEmpty(preB)) return -1;

        var partsA = preA.Split('.');
        var partsB = preB.Split('.');
        var maxLen = Math.Max(partsA.Length, partsB.Length);
        for (var i = 0; i < maxLen; i++)
        {
            if (i >= partsA.Length) return -1;
            if (i >= partsB.Length) return 1;

            var numA = int.TryParse(partsA[i], out var intA);
            var numB = int.TryParse(partsB[i], out var intB);
            if (numA && numB)
            {
                var c = intA.CompareTo(intB);
                if (c != 0) return c;
            }
            else if (numA != numB)
            {
                return numA ? -1 : 1;
            }
            else
            {
                var c = string.Compare(partsA[i], partsB[i], StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
            }
        }
        return 0;
    }

    public static string ParseSha256(string shaFileContent)
    {
        if (string.IsNullOrWhiteSpace(shaFileContent)) return string.Empty;
        var token = shaFileContent.Trim().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token)) return string.Empty;
        var normalized = token.Trim().ToLowerInvariant();
        if (normalized.Length != 64) return string.Empty;
        foreach (var ch in normalized)
        {
            if (!Uri.IsHexDigit(ch)) return string.Empty;
        }
        return normalized;
    }

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static (int[] Core, string Prerelease) ParseSemVer(string version)
    {
        var clean = (version ?? string.Empty).Trim().TrimStart('v', 'V');
        var plusIdx = clean.IndexOf('+');
        if (plusIdx >= 0) clean = clean[..plusIdx];

        var dashIdx = clean.IndexOf('-');
        var coreStr = dashIdx >= 0 ? clean[..dashIdx] : clean;
        var preStr = dashIdx >= 0 ? clean[(dashIdx + 1)..] : string.Empty;

        var parts = coreStr.Split('.');
        var result = new int[3];
        for (var i = 0; i < 3 && i < parts.Length; i++)
        {
            int.TryParse(parts[i], out result[i]);
        }
        return (result, preStr);
    }
}
