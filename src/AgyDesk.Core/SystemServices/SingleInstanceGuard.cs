using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace AgyDesk.Core.SystemServices;

// Menjaga agar hanya satu instance portable berjalan per lokasi folder executable
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly string _pipeName;
    private readonly bool _isPrimary;
    private readonly ManualResetEventSlim? _releaseSignal;
    private readonly Thread? _mutexOwnerThread;
    private CancellationTokenSource? _pipeCts;
    private Task? _listenTask;
    private int _released;

    public bool IsPrimaryInstance => _isPrimary;
    public event Action? ActivateRequested;

    public SingleInstanceGuard(string appDirectory)
    {
        var canonical = CanonicalizeDirectoryPath(appDirectory);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..16];
        var sessionId = Process.GetCurrentProcess().SessionId;
        var mutexName = $"Local\\AgyDesk_Instance_{hash}";
        _pipeName = $"AgyDesk_Pipe_S{sessionId}_{hash}";

        // Kelola Mutex di thread khusus agar ReleaseMutex() selalu berjalan di thread pemilik (aman lintas thread)
        var acquired = false;
        using var readySignal = new ManualResetEventSlim(false);
        var releaseSignal = new ManualResetEventSlim(false);
        var ownerThread = new Thread(() =>
        {
            Mutex? mutex = null;
            var createdNew = false;
            try
            {
                mutex = new Mutex(initiallyOwned: true, mutexName, out createdNew);
                acquired = createdNew;
            }
            catch
            {
                acquired = false;
            }
            finally
            {
                readySignal.Set();
            }

            if (createdNew && mutex is not null)
            {
                try
                {
                    releaseSignal.Wait();
                }
                finally
                {
                    try { mutex.ReleaseMutex(); } catch { }
                    try { mutex.Dispose(); } catch { }
                }
            }
            else
            {
                try { mutex?.Dispose(); } catch { }
            }
        })
        {
            IsBackground = true,
            Name = "AgyDesk-SingleInstanceMutex"
        };

        ownerThread.Start();
        readySignal.Wait();
        _isPrimary = acquired;
        if (_isPrimary)
        {
            _releaseSignal = releaseSignal;
            _mutexOwnerThread = ownerThread;
        }
        else
        {
            releaseSignal.Dispose();
        }
    }

    internal static string CanonicalizeDirectoryPath(string appDirectory)
    {
        var raw = (appDirectory ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }
        try
        {
            var full = Path.GetFullPath(raw);
            var root = Path.GetPathRoot(full);
            if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            return full.ToLowerInvariant();
        }
        catch
        {
            return raw.TrimEnd('\\', '/').ToLowerInvariant();
        }
    }

    public void StartListening()
    {
        if (!_isPrimary || _pipeCts is not null || Volatile.Read(ref _released) != 0)
        {
            return;
        }

        _pipeCts = new CancellationTokenSource();
        var token = _pipeCts.Token;
        _listenTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token);
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    readCts.CancelAfter(TimeSpan.FromSeconds(2));
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var msg = await reader.ReadLineAsync(readCts.Token);
                    if (msg == "ACTIVATE")
                    {
                        ActivateRequested?.Invoke();
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    // Timeout baca dari klien yang tidak mengirim data — lanjut ke koneksi berikutnya
                }
                catch
                {
                    try { await Task.Delay(150, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }, token);
    }

    public bool NotifyExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out);
            client.Connect(timeout: 1200);
            using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine("ACTIVATE");
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void ReleaseForRestart()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        try { _pipeCts?.Cancel(); } catch { }
        try { _releaseSignal?.Set(); } catch { }
        try { _mutexOwnerThread?.Join(TimeSpan.FromMilliseconds(500)); } catch { }
    }

    public void Dispose()
    {
        ReleaseForRestart();
        try { _listenTask?.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        try { _pipeCts?.Dispose(); } catch { }
        try { _releaseSignal?.Dispose(); } catch { }
    }
}
