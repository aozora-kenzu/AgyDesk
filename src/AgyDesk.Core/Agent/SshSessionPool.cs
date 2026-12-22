using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AgyDesk.Core.Models;
using AgyDesk.Core.Security;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace AgyDesk.Core.Agent;

// Kontrak internal untuk pooling SSH/SFTP agar WorkspaceTools dapat diuji secara deterministik
internal interface ISshSessionClient : IDisposable
{
    Task<(bool Handled, int ExitCode, string StdOut, string StdErr)> TryRunCommandAsync(
        SshHostConfig host,
        string command,
        CancellationToken ct = default);

    Task<(bool Handled, bool Exists, string Content, string Error)> TryReadFileAsync(
        SshHostConfig host,
        string remotePath,
        CancellationToken ct = default);

    Task<(bool Handled, string Error)> TryWriteFileAsync(
        SshHostConfig host,
        string remotePath,
        string content,
        CancellationToken ct = default);

    Task<(bool Handled, List<string> Items, string Error)> TryListDirectoryAsync(
        SshHostConfig host,
        string remotePath,
        CancellationToken ct = default);
}

// Pool koneksi SSH & SFTP persisten berbasis SSH.NET (mengurangi handshake berulang tiap tool call)
public sealed class SshSessionPool : ISshSessionClient
{
    private const long MaxSftpReadBytes = 5L * 1024 * 1024;

    private sealed class HostEntry
    {
        public SemaphoreSlim SshGate { get; } = new(1, 1);
        public SemaphoreSlim SftpGate { get; } = new(1, 1);
        public SshClient? Ssh { get; set; }
        public SftpClient? Sftp { get; set; }

        public void CloseClientsSafe()
        {
            if (SshGate.Wait(TimeSpan.FromMilliseconds(250)))
            {
                try { Ssh?.Dispose(); Ssh = null; } catch { }
                finally { SshGate.Release(); }
            }
            if (SftpGate.Wait(TimeSpan.FromMilliseconds(250)))
            {
                try { Sftp?.Dispose(); Sftp = null; } catch { }
                finally { SftpGate.Release(); }
            }
        }
    }

    private readonly ConcurrentDictionary<string, HostEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public async Task<(bool Handled, int ExitCode, string StdOut, string StdErr)> TryRunCommandAsync(
        SshHostConfig host,
        string command,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(host.Host))
        {
            return (false, -1, string.Empty, string.Empty);
        }

        var connPair = ResolveConnectionInfo(host);
        if (connPair is null)
        {
            return (false, -1, string.Empty, string.Empty);
        }

        var (keyPath, connInfo) = connPair.Value;
        var entry = _entries.GetOrAdd(BuildHostKey(host, keyPath), _ => new HostEntry());
        await entry.SshGate.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return (false, -1, string.Empty, string.Empty);
            }

            if (entry.Ssh is null || !entry.Ssh.IsConnected)
            {
                entry.Ssh?.Dispose();
                entry.Ssh = new SshClient(connInfo);
                entry.Ssh.HostKeyReceived += (_, e) => VerifyHostKey(host, e);
                try
                {
                    await entry.Ssh.ConnectAsync(ct);
                }
                catch
                {
                    try { entry.Ssh.Dispose(); } catch { }
                    entry.Ssh = null;
                    throw;
                }
            }

            ct.ThrowIfCancellationRequested();
            var quotedDir = WorkspaceTools.QuotePosixRemotePath(host.DefaultRemotePath);
            var fullCmd = $"cd {quotedDir} && {command}";

            using var sshCmd = entry.Ssh.CreateCommand(fullCmd);
            sshCmd.CommandTimeout = TimeSpan.FromSeconds(120);
            using var cancelReg = ct.Register(() =>
            {
                try { sshCmd.CancelAsync(); } catch { }
            });
            var result = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return sshCmd.Execute();
            }, ct);
            return (true, sshCmd.ExitStatus ?? 0, result ?? string.Empty, sshCmd.Error ?? string.Empty);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is SshAuthenticationException or SshConnectionException)
        {
            try { entry.Ssh?.Dispose(); } catch { }
            entry.Ssh = null;
            return (true, -1, string.Empty, $"SSH connection/authentication failed for '{host.Host}': {ex.Message}");
        }
        catch (Exception ex)
        {
            try { entry.Ssh?.Dispose(); } catch { }
            entry.Ssh = null;
            return (true, -1, string.Empty, $"SSH error on '{host.Host}': {ex.Message}");
        }
        finally
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                try { entry.Ssh?.Dispose(); } catch { }
                entry.Ssh = null;
            }
            entry.SshGate.Release();
        }
    }

    public async Task<(bool Handled, bool Exists, string Content, string Error)> TryReadFileAsync(
        SshHostConfig host,
        string remotePath,
        CancellationToken ct = default)
    {
        var (sftpPrep, acquireError) = await AcquireSftpAsync(host, ct);
        if (sftpPrep is null)
        {
            return string.IsNullOrEmpty(acquireError)
                ? (false, false, string.Empty, string.Empty)
                : (true, false, string.Empty, acquireError);
        }

        var (entry, sftp) = sftpPrep.Value;
        try
        {
            if (!TryResolveRemotePath(host.DefaultRemotePath, remotePath, sftp.WorkingDirectory, out var target, out var pathErr))
            {
                return (true, false, string.Empty, pathErr);
            }

            var exists = await Task.Run(() => sftp.Exists(target), ct);
            if (!exists)
            {
                return (true, false, string.Empty, string.Empty);
            }

            var attrs = await Task.Run(() => sftp.GetAttributes(target), ct);
            if (attrs.Size > MaxSftpReadBytes)
            {
                return (true, true, string.Empty, $"Remote file exceeds {MaxSftpReadBytes:N0} byte limit ({attrs.Size:N0} bytes).");
            }

            using var ms = new MemoryStream();
            await Task.Run(() => sftp.DownloadFile(target, ms), ct);
            return (true, true, Encoding.UTF8.GetString(ms.ToArray()), string.Empty);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SftpPathNotFoundException)
        {
            return (true, false, string.Empty, string.Empty);
        }
        catch (Exception ex)
        {
            ResetSftpIfTransportError(entry, ex);
            return (true, true, string.Empty, ex.Message);
        }
        finally
        {
            ReleaseSftp(entry);
        }
    }

    public async Task<(bool Handled, string Error)> TryWriteFileAsync(
        SshHostConfig host,
        string remotePath,
        string content,
        CancellationToken ct = default)
    {
        var (sftpPrep, acquireError) = await AcquireSftpAsync(host, ct);
        if (sftpPrep is null)
        {
            return string.IsNullOrEmpty(acquireError)
                ? (false, string.Empty)
                : (true, acquireError);
        }

        var (entry, sftp) = sftpPrep.Value;
        try
        {
            if (!TryResolveRemotePath(host.DefaultRemotePath, remotePath, sftp.WorkingDirectory, out var target, out var pathErr))
            {
                return (true, pathErr);
            }

            var bytes = new UTF8Encoding(false).GetBytes(content ?? string.Empty);
            await Task.Run(() =>
            {
                using var ms = new MemoryStream(bytes);
                sftp.UploadFile(ms, target, canOverride: true);
            }, ct);
            return (true, string.Empty);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ResetSftpIfTransportError(entry, ex);
            return (true, ex.Message);
        }
        finally
        {
            ReleaseSftp(entry);
        }
    }

    public async Task<(bool Handled, List<string> Items, string Error)> TryListDirectoryAsync(
        SshHostConfig host,
        string remotePath,
        CancellationToken ct = default)
    {
        var (sftpPrep, acquireError) = await AcquireSftpAsync(host, ct);
        if (sftpPrep is null)
        {
            return string.IsNullOrEmpty(acquireError)
                ? (false, [], string.Empty)
                : (true, [], acquireError);
        }

        var (entry, sftp) = sftpPrep.Value;
        try
        {
            if (!TryResolveRemotePath(host.DefaultRemotePath, remotePath, sftp.WorkingDirectory, out var target, out var pathErr))
            {
                return (true, [], pathErr);
            }

            var items = await Task.Run(() =>
                sftp.ListDirectory(target)
                    .Where(e => e.Name is not ("." or ".."))
                    .OrderByDescending(e => e.IsDirectory)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(e => e.IsDirectory ? $"[DIR]  {e.Name}" : $"[FILE] {e.Name} ({e.Length} bytes)")
                    .ToList(), ct);
            return (true, items, string.Empty);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ResetSftpIfTransportError(entry, ex);
            return (true, [], ex.Message);
        }
        finally
        {
            ReleaseSftp(entry);
        }
    }

    private void ReleaseSftp(HostEntry entry)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            try { entry.Sftp?.Dispose(); } catch { }
            entry.Sftp = null;
        }
        entry.SftpGate.Release();
    }

    private static void ResetSftpIfTransportError(HostEntry entry, Exception ex)
    {
        if (ex is SshConnectionException or IOException or ObjectDisposedException ||
            entry.Sftp is { IsConnected: false })
        {
            try { entry.Sftp?.Dispose(); } catch { }
            entry.Sftp = null;
        }
    }

    private async Task<((HostEntry Entry, SftpClient Sftp)? Result, string Error)> AcquireSftpAsync(SshHostConfig host, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(host.Host))
        {
            return (null, string.Empty);
        }

        var connPair = ResolveConnectionInfo(host);
        if (connPair is null)
        {
            return (null, string.Empty);
        }

        var (keyPath, connInfo) = connPair.Value;
        var entry = _entries.GetOrAdd(BuildHostKey(host, keyPath), _ => new HostEntry());
        await entry.SftpGate.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                entry.SftpGate.Release();
                return (null, string.Empty);
            }

            if (entry.Sftp is null || !entry.Sftp.IsConnected)
            {
                entry.Sftp?.Dispose();
                entry.Sftp = new SftpClient(connInfo);
                entry.Sftp.HostKeyReceived += (_, e) => VerifyHostKey(host, e);
                await entry.Sftp.ConnectAsync(ct);
            }

            return ((entry, entry.Sftp), string.Empty);
        }
        catch (OperationCanceledException)
        {
            try { entry.Sftp?.Dispose(); } catch { }
            entry.Sftp = null;
            entry.SftpGate.Release();
            throw;
        }
        catch (Exception ex)
        {
            try { entry.Sftp?.Dispose(); } catch { }
            entry.Sftp = null;
            entry.SftpGate.Release();
            return (null, $"SFTP connection/authentication failed for '{host.Host}': {ex.Message}");
        }
    }

    internal static List<string> ResolveCandidateIdentityFiles(SshHostConfig host)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(host.IdentityFile))
        {
            candidates.Add(ExpandUserPath(host.IdentityFile.Trim()));
        }
        else
        {
            var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            candidates.Add(Path.Combine(sshDir, "id_ed25519"));
            candidates.Add(Path.Combine(sshDir, "id_rsa"));
            candidates.Add(Path.Combine(sshDir, "id_ecdsa"));
        }

        return candidates.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static string? ResolveIdentityFile(SshHostConfig host)
        => ResolveCandidateIdentityFiles(host).FirstOrDefault();

    private static (string KeyPath, ConnectionInfo ConnectionInfo)? ResolveConnectionInfo(SshHostConfig host)
    {
        foreach (var keyPath in ResolveCandidateIdentityFiles(host))
        {
            var connInfo = BuildConnectionInfo(host, keyPath);
            if (connInfo is not null)
            {
                return (keyPath, connInfo);
            }
        }
        return null;
    }

    private static ConnectionInfo? BuildConnectionInfo(SshHostConfig host, string keyPath)
    {
        try
        {
            var passphrase = string.IsNullOrWhiteSpace(host.EncryptedPassphrase)
                ? string.Empty
                : DpapiSecretStore.Decrypt(host.EncryptedPassphrase);
            var key = string.IsNullOrEmpty(passphrase)
                ? new PrivateKeyFile(keyPath)
                : new PrivateKeyFile(keyPath, passphrase);
            var port = host.Port is > 0 and <= 65535 ? host.Port : 22;
            var user = string.IsNullOrWhiteSpace(host.Username) ? Environment.UserName : host.Username.Trim();
            return new ConnectionInfo(host.Host.Trim(), port, user, new PrivateKeyAuthenticationMethod(user, key))
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
        }
        catch
        {
            return null;
        }
    }

    private static void VerifyHostKey(SshHostConfig host, HostKeyEventArgs e)
    {
        var port = host.Port is > 0 and <= 65535 ? host.Port : 22;
        e.CanTrust = VerifyHostKeyAgainstKnownHosts(
            host.Host,
            port,
            e.HostKeyName,
            e.HostKey,
            host.TrustedHostKeyFingerprint);
    }

    // Verifikasi host key SSH (fail-closed) terhadap TrustedHostKeyFingerprint atau OpenSSH ~/.ssh/known_hosts
    internal static bool VerifyHostKeyAgainstKnownHosts(
        string? hostName,
        int port,
        string? hostKeyName,
        byte[]? hostKey,
        string? trustedFingerprint = null,
        string? knownHostsFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(hostName) || hostKey is null || hostKey.Length == 0)
        {
            return false;
        }

        // 1. Jika user menetapkan fingerprint tepercaya eksplisit pada SshHostConfig, cocokkan SHA-256 (base64/hex) atau MD5 hex
        if (!string.IsNullOrWhiteSpace(trustedFingerprint))
        {
            var expected = trustedFingerprint.Trim();
            var sha256Bytes = SHA256.HashData(hostKey);
            var sha256B64 = "SHA256:" + Convert.ToBase64String(sha256Bytes).TrimEnd('=');
            var sha256Hex = Convert.ToHexString(sha256Bytes);
            var normalizedExpectedHex = expected.Replace(":", string.Empty, StringComparison.Ordinal);

            if (expected.Equals(sha256B64, StringComparison.Ordinal) ||
                normalizedExpectedHex.Equals(sha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (normalizedExpectedHex.Length == 32)
            {
                var md5Hex = Convert.ToHexString(MD5.HashData(hostKey));
                if (normalizedExpectedHex.Equals(md5Hex, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        // 2. Verifikasi terhadap file OpenSSH known_hosts
        var knownHostsPath = string.IsNullOrWhiteSpace(knownHostsFilePath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts")
            : knownHostsFilePath;

        if (!File.Exists(knownHostsPath))
        {
            return false;
        }

        var trimmedHost = hostName.Trim().ToLowerInvariant();
        var hostTokens = port == 22
            ? new[] { trimmedHost, $"[{trimmedHost}]:22" }
            : new[] { $"[{trimmedHost}]:{port}" };

        var matched = false;
        try
        {
            foreach (var rawLine in File.ReadLines(knownHostsPath))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;

                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                var idx = 0;
                var isRevoked = false;
                if (parts.Length > 0 && parts[0].StartsWith('@'))
                {
                    if (parts[0].Equals("@revoked", StringComparison.OrdinalIgnoreCase))
                    {
                        isRevoked = true;
                    }
                    else
                    {
                        continue;
                    }
                    idx = 1;
                }

                if (parts.Length < idx + 3) continue;
                var hostsField = parts[idx];
                var keyType = parts[idx + 1];
                var keyB64 = parts[idx + 2];

                if (!MatchesKnownHostsPattern(hostsField, hostTokens)) continue;
                if (!string.IsNullOrWhiteSpace(hostKeyName) && !keyType.Equals(hostKeyName, StringComparison.Ordinal))
                {
                    continue;
                }

                byte[] entryKeyBytes;
                try { entryKeyBytes = Convert.FromBase64String(keyB64); }
                catch { continue; }

                if (CryptographicOperations.FixedTimeEquals(entryKeyBytes, hostKey))
                {
                    if (isRevoked) return false;
                    matched = true;
                }
            }
        }
        catch
        {
            return false;
        }

        return matched;
    }

    private static bool MatchesKnownHostsPattern(string hostsField, string[] hostTokens)
    {
        var matched = false;
        foreach (var rawPattern in hostsField.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var pattern = rawPattern.Trim();
            if (pattern.Length == 0) continue;

            if (pattern.StartsWith("!"))
            {
                var negated = pattern[1..];
                if (hostTokens.Any(t => t.Equals(negated, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
                continue;
            }

            if (pattern.StartsWith("|1|", StringComparison.Ordinal))
            {
                var hashParts = pattern.Split('|', StringSplitOptions.RemoveEmptyEntries);
                if (hashParts.Length == 3)
                {
                    try
                    {
                        var salt = Convert.FromBase64String(hashParts[1]);
                        var expectedHash = Convert.FromBase64String(hashParts[2]);
                        foreach (var token in hostTokens)
                        {
                            var computed = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(token));
                            if (CryptographicOperations.FixedTimeEquals(computed, expectedHash))
                            {
                                matched = true;
                                break;
                            }
                        }
                    }
                    catch { }
                }
                continue;
            }

            if (hostTokens.Any(t => t.Equals(pattern, StringComparison.OrdinalIgnoreCase)))
            {
                matched = true;
            }
        }
        return matched;
    }

    internal static bool TryResolveRemotePath(
        string? defaultRemotePath,
        string? rawPath,
        string? sftpWorkingDirectory,
        out string resolvedPath,
        out string errorMessage)
    {
        resolvedPath = string.Empty;
        errorMessage = string.Empty;

        var homeDir = string.IsNullOrWhiteSpace(sftpWorkingDirectory)
            ? "/"
            : NormalizePosixPath(sftpWorkingDirectory);

        var rootRaw = (defaultRemotePath ?? string.Empty).Trim().Replace('\\', '/');
        string rootDir;
        if (string.IsNullOrEmpty(rootRaw) || rootRaw == "~" || rootRaw == ".")
        {
            rootDir = homeDir;
        }
        else if (rootRaw.StartsWith("~/", StringComparison.Ordinal))
        {
            rootDir = NormalizePosixPath($"{homeDir.TrimEnd('/')}/{rootRaw[2..]}");
        }
        else if (rootRaw.StartsWith('/'))
        {
            rootDir = NormalizePosixPath(rootRaw);
        }
        else
        {
            rootDir = NormalizePosixPath($"{homeDir.TrimEnd('/')}/{rootRaw}");
        }

        var trimmed = (rawPath ?? string.Empty).Trim().Replace('\\', '/');
        if (string.IsNullOrEmpty(trimmed) || trimmed == ".")
        {
            resolvedPath = rootDir;
            return true;
        }

        string candidate;
        if (trimmed.StartsWith("~/", StringComparison.Ordinal))
        {
            candidate = NormalizePosixPath($"{homeDir.TrimEnd('/')}/{trimmed[2..]}");
        }
        else if (trimmed == "~")
        {
            candidate = homeDir;
        }
        else if (trimmed.StartsWith('/'))
        {
            candidate = NormalizePosixPath(trimmed);
        }
        else
        {
            candidate = NormalizePosixPath($"{rootDir.TrimEnd('/')}/{trimmed}");
        }

        var rootPrefix = rootDir == "/" ? "/" : rootDir + "/";
        if (candidate.Equals(rootDir, StringComparison.Ordinal) ||
            candidate.StartsWith(rootPrefix, StringComparison.Ordinal))
        {
            resolvedPath = candidate;
            return true;
        }

        errorMessage = $"Access denied: remote path '{rawPath}' escapes allowed remote root '{rootDir}'.";
        return false;
    }

    private static string NormalizePosixPath(string path)
    {
        var isAbs = path.StartsWith('/');
        var parts = new List<string>();
        foreach (var seg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".") continue;
            if (seg == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(seg);
        }
        var joined = string.Join('/', parts);
        return isAbs ? "/" + joined : (joined.Length == 0 ? "." : joined);
    }

    private static string ExpandUserPath(string raw)
    {
        if (raw.StartsWith("~/") || raw.StartsWith("~\\"))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, raw[2..]);
        }
        return raw;
    }

    private static string BuildHostKey(SshHostConfig host, string keyPath)
        => $"{host.Host.Trim()}|{host.Port}|{host.Username.Trim()}|{keyPath}";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var entry in _entries.Values)
        {
            try { entry.CloseClientsSafe(); } catch { }
        }
        _entries.Clear();
    }
}
