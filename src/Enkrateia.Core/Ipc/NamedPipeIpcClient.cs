using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using Enkrateia.Core.Configuration;

namespace Enkrateia.Core.Ipc;

/// <summary>
/// Length-prefixed JSON wire serializer and client for Enkrateia Named Pipe IPC.
/// </summary>
public static class PipeFrameCodec
{
    public const int MaxFrameBytes = 4 * 1024 * 1024; // 4 MB safety cap

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static async Task WriteFrameAsync<T>(Stream stream, T payload, CancellationToken cancellationToken)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        if (utf8.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException($"IPC frame size {utf8.Length} exceeds {MaxFrameBytes} byte maximum.");
        }

        byte[] frame = new byte[4 + utf8.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), utf8.Length);
        Buffer.BlockCopy(utf8, 0, frame, 4, utf8.Length);

        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T?> ReadFrameAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        byte[] header = new byte[4];
        if (!await ReadExactAsync(stream, header, cancellationToken).ConfigureAwait(false))
        {
            return default;
        }

        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > MaxFrameBytes)
        {
            throw new InvalidDataException($"Invalid IPC frame length: {length}.");
        }

        byte[] payload = new byte[length];
        if (!await ReadExactAsync(stream, payload, cancellationToken).ConfigureAwait(false))
        {
            throw new EndOfStreamException("Unexpected EOF while reading IPC frame body.");
        }

        return JsonSerializer.Deserialize<T>(payload, JsonOptions);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken token)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[offset..], token).ConfigureAwait(false);
            if (read == 0)
            {
                return offset == 0 ? false : throw new EndOfStreamException();
            }
            offset += read;
        }
        return true;
    }
}

/// <summary>
/// Named Pipe IPC client used by Enkrateia.UI to query live service state and submit IDLE-only configuration updates.
/// Serializes client calls via SemaphoreSlim with automatic transient retry so 500ms polling and 30s usage flushes never collide.
/// </summary>
public sealed class NamedPipeIpcClient
{
    private readonly string _pipeName;
    private readonly SemaphoreSlim _clientLock = new(1, 1);

    public NamedPipeIpcClient(string pipeName = EnkrateiaPaths.NamedPipeName)
    {
        _pipeName = pipeName;
    }

    public async Task<IpcResponseEnvelope> SendAsync(
        IpcRequestEnvelope request,
        int connectTimeoutMs = 2000,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await _clientLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Exception? lastException = null;
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    await using var pipe = new NamedPipeClientStream(
                        serverName: ".",
                        pipeName: _pipeName,
                        direction: PipeDirection.InOut,
                        options: PipeOptions.Asynchronous);

                    await pipe.ConnectAsync(connectTimeoutMs, cancellationToken).ConfigureAwait(false);
                    await PipeFrameCodec.WriteFrameAsync(pipe, request, cancellationToken).ConfigureAwait(false);

                    IpcResponseEnvelope? response = await PipeFrameCodec
                        .ReadFrameAsync<IpcResponseEnvelope>(pipe, cancellationToken)
                        .ConfigureAwait(false);

                    return response ?? new IpcResponseEnvelope(false, "Empty IPC response from Enkrateia.Service.");
                }
                catch (Exception ex) when (attempt == 1 && ex is TimeoutException or IOException or EndOfStreamException && !cancellationToken.IsCancellationRequested)
                {
                    lastException = ex;
                    await Task.Delay(120, cancellationToken).ConfigureAwait(false);
                }
            }

            throw lastException ?? new TimeoutException("Named pipe connection failed.");
        }
        finally
        {
            _clientLock.Release();
        }
    }
}
