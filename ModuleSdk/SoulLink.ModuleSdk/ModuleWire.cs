using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoulLink.ModuleSdk;

internal static class ModuleJson
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
}

public static class ModuleWireKinds
{
    public const string Initialize = "initialize";
    public const string Status = "status";
    public const string TaskCompleted = "taskCompleted";
    public const string Stop = "stop";
    public const string Result = "result";
    public const string Error = "error";
}

public sealed record ModuleWireError(string Code, string Message);

public sealed record ModuleWireMessage(string Kind, string RequestId, JsonElement Payload)
{
    public static ModuleWireMessage Create<T>(string kind, string requestId, T payload) =>
        new(kind, requestId, JsonSerializer.SerializeToElement(payload, ModuleJson.Options));

    public T ReadPayload<T>()
    {
        try
        {
            return Payload.Deserialize<T>(ModuleJson.Options)
                ?? throw new InvalidDataException("A module message payload is missing.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("A module message has an invalid payload.", error);
        }
    }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Kind) || Kind.Length > 32 ||
            string.IsNullOrWhiteSpace(RequestId) || RequestId.Length > 128 ||
            Payload.ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException("A module message has an invalid envelope.");
    }
}

/// <summary>UTF-8 JSON framed by a four-byte little-endian payload length.</summary>
public static class ModuleWire
{
    public const int MaximumFrameBytes = 256 * 1024;

    /// <summary>Returns null when the peer closes the stream between frames.</summary>
    public static async ValueTask<ModuleWireMessage?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var header = new byte[sizeof(int)];
        var count = await stream.ReadAtLeastAsync(header, header.Length, false, cancellationToken)
            .ConfigureAwait(false);
        if (count == 0)
            return null;
        if (count != header.Length)
            throw new EndOfStreamException("A module message header was truncated.");

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaximumFrameBytes)
            throw new InvalidDataException("A module message exceeds the frame length limit.");

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        try
        {
            var message = JsonSerializer.Deserialize<ModuleWireMessage>(payload, ModuleJson.Options)
                ?? throw new InvalidDataException("A module message envelope is missing.");
            message.Validate();
            return message;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("A module message contains invalid JSON.", error);
        }
    }

    /// <summary>Writes one message. The caller must serialize concurrent calls for a given stream.</summary>
    public static async ValueTask WriteAsync(Stream stream, ModuleWireMessage message, CancellationToken cancellationToken = default)
    {
        message.Validate();
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, ModuleJson.Options);
        if (payload.Length > MaximumFrameBytes)
            throw new InvalidDataException("A module message exceeds the frame length limit.");

        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
