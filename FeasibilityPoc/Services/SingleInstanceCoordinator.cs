using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace FeasibilityPoc.Services;

/// <summary>
/// Coordinates single-process multi-window execution using a per-user local <see cref="Mutex"/>
/// and <see cref="NamedPipeServerStream"/>. Secondary launches transfer foreground activation
/// permission and forward their command-line arguments to the primary running process.
/// </summary>
internal sealed class SingleInstanceCoordinator : IDisposable
{
    private sealed class ActivationPayload
    {
        public string[] Args { get; set; } = Array.Empty<string>();
        public string WorkingDirectory { get; set; } = string.Empty;
    }

    private readonly Mutex _mutex;
    private readonly bool _ownsMutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private Action<string[], string>? _activationHandler;
    private bool _isDisposed;

    private SingleInstanceCoordinator(Mutex mutex, bool ownsMutex, string pipeName)
    {
        _mutex = mutex;
        _ownsMutex = ownsMutex;
        _pipeName = pipeName;
    }

    public static bool TryAcquirePrimaryOrForward(string[] args, out SingleInstanceCoordinator? primaryCoordinator)
    {
        string userKey = ResolvePerUserKey();
        string mutexName = $"Local\\LumaPDF.SingleInstance.Mutex.{userKey}";
        string pipeName = $"LumaPDF.SingleInstance.Pipe.{userKey}";

        bool createdNew;
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: true, mutexName, out createdNew);
        }
        catch
        {
            primaryCoordinator = null;
            return true;
        }

        if (!createdNew)
        {
            bool acquiredAbandoned = false;
            try
            {
                acquiredAbandoned = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquiredAbandoned = true;
            }

            if (!acquiredAbandoned)
            {
                bool forwarded = TryForwardToPrimary(pipeName, args);
                mutex.Dispose();
                primaryCoordinator = null;
                return !forwarded;
            }
        }

        primaryCoordinator = new SingleInstanceCoordinator(mutex, ownsMutex: true, pipeName);
        return true;
    }

    public void StartListening(Action<string[], string> activationHandler)
    {
        _activationHandler = activationHandler;
        _ = Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        int currentPid = Environment.ProcessId;
        byte[] pidBytes = BitConverter.GetBytes(currentPid);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                await server.WriteAsync(pidBytes, ct).ConfigureAwait(false);
                await server.FlushAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                string? jsonLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(jsonLine))
                {
                    ActivationPayload? payload = JsonSerializer.Deserialize<ActivationPayload>(jsonLine);
                    if (payload is not null)
                    {
                        _activationHandler?.Invoke(payload.Args ?? Array.Empty<string>(), payload.WorkingDirectory ?? string.Empty);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try
                {
                    await Task.Delay(80, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private static bool TryForwardToPrimary(string pipeName, string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.CurrentUserOnly);

            client.Connect(timeout: 1200);

            Span<byte> pidBytes = stackalloc byte[4];
            int totalRead = 0;
            while (totalRead < 4)
            {
                int read = client.Read(pidBytes.Slice(totalRead));
                if (read <= 0)
                    break;
                totalRead += read;
            }

            if (totalRead == 4)
            {
                int primaryPid = BitConverter.ToInt32(pidBytes);
                TaskbarIdentity.GrantForegroundActivationToProcess(primaryPid);
            }

            var payload = new ActivationPayload
            {
                Args = args ?? Array.Empty<string>(),
                WorkingDirectory = Environment.CurrentDirectory
            };
            string jsonLine = JsonSerializer.Serialize(payload);
            using var writer = new StreamWriter(client, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096, leaveOpen: true);
            writer.WriteLine(jsonLine);
            writer.Flush();
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolvePerUserKey()
    {
        try
        {
            string? sid = WindowsIdentity.GetCurrent().User?.Value;
            if (!string.IsNullOrWhiteSpace(sid))
                return sid;
        }
        catch
        {
            // Fallback to username below.
        }

        string raw = Environment.UserName ?? "DefaultUser";
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
                sb.Append(ch);
            else
                sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : "DefaultUser";
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;

        try { _cts.Cancel(); } catch { }
        _cts.Dispose();

        try
        {
            if (_ownsMutex)
                _mutex.ReleaseMutex();
        }
        catch
        {
            // Mutex may be released from another thread during shutdown; safe to ignore.
        }

        _mutex.Dispose();
    }
}
