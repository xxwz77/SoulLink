#if NATIVE_RDP_CONNECTION_WORKER
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal readonly record struct NativeRdpWorkerMessage(byte Kind, byte[] Payload)
{
    internal T ReadJson<T>() => JsonSerializer.Deserialize<T>(Payload)
        ?? throw new InvalidDataException("Empty RDP worker message.");

    public override string ToString() => nameof(NativeRdpWorkerMessage);
}

internal sealed class NativeRdpWorkerChannel(PipeStream pipe) : IDisposable
{
    internal const int MaximumPayload = 64 * 1024;
    private const byte Version = 1;
    private const int HeaderLength = 6;
    private readonly SemaphoreSlim _writer = new(1, 1);

    internal async ValueTask SendJsonAsync<T>(byte kind, T message, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        try { await SendAsync(kind, payload, cancellationToken).ConfigureAwait(false); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(payload); }
    }

    internal async ValueTask SendAsync(byte kind, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.Length > MaximumPayload) throw new InvalidDataException("RDP worker message exceeds the size limit.");
        var header = new byte[HeaderLength];
        header[0] = Version;
        header[1] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(2), payload.Length);
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await pipe.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            if (!payload.IsEmpty) await pipe.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
        finally { _writer.Release(); }
    }

    // The endpoint owns the single reader. Writers are serialized across callers.
    internal async ValueTask<NativeRdpWorkerMessage?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var header = new byte[HeaderLength];
        byte[]? payload = null;
        try
        {
            if (await pipe.ReadAsync(header.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) == 0)
                return null;
            await pipe.ReadExactlyAsync(header.AsMemory(1), cancellationToken).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(2));
            if (header[0] != Version || length is < 0 or > MaximumPayload)
                throw new InvalidDataException("Invalid RDP worker message header.");
            payload = new byte[length];
            if (length != 0) await pipe.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
            return new(header[1], payload);
        }
        catch
        {
            if (payload != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(payload);
            pipe.Dispose();
            throw;
        }
    }

    public void Dispose() => pipe.Dispose();
}
#endif
