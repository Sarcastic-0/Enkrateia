using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Enkrateia.Core.Ipc;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Platform.Linux.Ipc;

/// <summary>
/// Privileged Linux Unix Domain Socket IPC server (/run/enkrateia/enkrateia.sock)
/// using the exact same newline-delimited JSON IpcRequestEnvelope/IpcResponseEnvelope protocol as Windows Named Pipes.
/// </summary>
public sealed class UnixDomainSocketIpcServer : IAsyncDisposable
{
    public const string DefaultSocketPath = "/run/enkrateia/enkrateia.sock";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly Func<IpcRequestEnvelope, CancellationToken, Task<IpcResponseEnvelope>> _handler;
    private readonly string _socketPath;
    private readonly ILogger? _logger;
    private Socket? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public UnixDomainSocketIpcServer(
        Func<IpcRequestEnvelope, CancellationToken, Task<IpcResponseEnvelope>> handler,
        string socketPath = DefaultSocketPath,
        ILogger? logger = null)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _socketPath = socketPath;
        _logger = logger;
    }

    public void Start()
    {
        if (_listener is not null) return;

        string? dir = Path.GetDirectoryName(_socketPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(_socketPath)) File.Delete(_socketPath);

        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
        _listener.Listen(32);

        if (OperatingSystem.IsLinux())
        {
            try
            {
                // Allow interactive desktop user UI to connect to root daemon socket
                File.SetUnixFileMode(
                    _socketPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                    UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Could not chmod Unix socket {Path}.", _socketPath);
            }
        }

        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(ct), CancellationToken.None);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                Socket client = await _listener.AcceptAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Unix socket accept loop transient error.");
            }
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        await using var stream = new NetworkStream(client, ownsSocket: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 8192, leaveOpen: true) { AutoFlush = true };

        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(30));
            string? line = await ReadBoundedLineAsync(reader, MaxRequestChars, readCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line)) return;

            IpcRequestEnvelope? request = JsonSerializer.Deserialize<IpcRequestEnvelope>(line, JsonOptions);
            IpcResponseEnvelope response = request is null
                ? new IpcResponseEnvelope(false, "Malformed IPC JSON request.")
                : await _handler(request, ct).ConfigureAwait(false);

            string responseJson = JsonSerializer.Serialize(response, JsonOptions);
            await writer.WriteLineAsync(responseJson.AsMemory(), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                string errJson = JsonSerializer.Serialize(new IpcResponseEnvelope(false, ex.Message), JsonOptions);
                await writer.WriteLineAsync(errJson.AsMemory(), ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    public const int MaxRequestChars = 1024 * 1024;

    /// <summary>Reads one newline-terminated line, rejecting anything longer than <paramref name="maxChars"/> (local DoS guard).</summary>
    public static async Task<string?> ReadBoundedLineAsync(TextReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder();
        char[] one = new char[1];
        while (true)
        {
            int n = await reader.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0) return sb.Length == 0 ? null : sb.ToString();
            if (one[0] == '\n') return sb.ToString().TrimEnd('\r');
            if (sb.Length >= maxChars) throw new InvalidDataException("IPC request exceeds maximum allowed size.");
            sb.Append(one[0]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Dispose(); } catch { }
        _listener = null;

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }

        _cts?.Dispose();
        _cts = null;

        try { if (File.Exists(_socketPath)) File.Delete(_socketPath); } catch { }
    }
}

/// <summary>
/// Thread-safe Unix Domain Socket IPC client used by Enkrateia.UI.Linux to talk to Enkrateia.Daemon.
/// </summary>
public sealed class UnixDomainSocketIpcClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _socketPath;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public UnixDomainSocketIpcClient(string socketPath = UnixDomainSocketIpcServer.DefaultSocketPath)
    {
        _socketPath = socketPath;
    }

    public async Task<IpcResponseEnvelope> SendAsync(
        IpcRequestEnvelope request,
        int connectTimeoutMs = 2000,
        CancellationToken cancellationToken = default)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(connectTimeoutMs);

            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(_socketPath), timeoutCts.Token).ConfigureAwait(false);

            await using var stream = new NetworkStream(socket, ownsSocket: false);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 8192, leaveOpen: true) { AutoFlush = true };

            string payload = JsonSerializer.Serialize(request, JsonOptions);
            await writer.WriteLineAsync(payload.AsMemory(), timeoutCts.Token).ConfigureAwait(false);

            string? line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
            {
                throw new IOException("Enkrateia.Daemon closed the Unix socket before replying.");
            }

            return JsonSerializer.Deserialize<IpcResponseEnvelope>(line, JsonOptions)
                   ?? new IpcResponseEnvelope(false, "Failed to deserialize daemon response.");
        }
        finally
        {
            _sendLock.Release();
        }
    }
}
