namespace v2rayN.CliProtocol;

/// <summary>
/// Frame-level protocol violation (length out of bounds / truncated frame / IO ended mid-frame).
/// The caller closes the connection without a protocol response (spec §4: connection-level failures
/// carry no error code).
/// </summary>
public class CliFrameException : Exception
{
    public CliFrameException(string message) : base(message)
    {
    }

    public CliFrameException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// The frame was fine but its JSON body is malformed. Unlike a frame violation this one
/// gets a protocol answer: 1003 malformed_request (spec §4).
/// </summary>
public sealed class CliRequestException : CliFrameException
{
    public CliRequestException(string message) : base(message)
    {
    }

    public CliRequestException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Binary framing shared by both ends (spec §1): [4-byte little-endian length][UTF-8 JSON body],
/// body capped at 1MB, one request one response.
/// </summary>
public static class CliFrame
{
    public const int MaxFrameBytes = 1024 * 1024;
    private const int PrefixBytes = 4;

    /// <summary>
    /// Read one raw frame. Returns the body bytes, or null on clean EOF at a frame boundary.
    /// Throws CliFrameException on length violations or truncation,
    /// OperationCanceledException when ct fires.
    /// </summary>
    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        var prefix = new byte[PrefixBytes];
        var prefixRead = await ReadExactlyAsync(stream, prefix, ct);
        if (prefixRead == 0)
        {
            return null;
        }
        if (prefixRead < PrefixBytes)
        {
            throw new CliFrameException("truncated length prefix");
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        if (length < 1 || length > MaxFrameBytes)
        {
            throw new CliFrameException($"frame length {length} out of bounds 1..{MaxFrameBytes}");
        }

        var body = new byte[length];
        if (await ReadExactlyAsync(stream, body, ct) < length)
        {
            throw new CliFrameException("truncated frame body");
        }
        return body;
    }

    /// <summary>
    /// Read one frame and deserialize it as CliRequest. Returns null on clean EOF.
    /// Throws CliRequestException for malformed JSON (answer with 1003),
    /// CliFrameException for frame violations (just close).
    /// </summary>
    public static async Task<CliRequest?> ReadRequestAsync(Stream stream, CancellationToken ct = default)
    {
        var body = await ReadFrameAsync(stream, ct);
        return body is null ? null : ParseRequest(body);
    }

    /// <summary>
    /// Parse an already-unframed body as CliRequest.
    /// Throws CliRequestException for malformed JSON (answer with 1003).
    /// </summary>
    public static CliRequest? ParseRequest(byte[] body)
    {
        try
        {
            return JsonSerializer.Deserialize<CliRequest>(body, CliProtocolJson.Options);
        }
        catch (JsonException ex)
        {
            throw new CliRequestException("malformed request json", ex);
        }
    }

    /// <summary>Serialize and write one frame: length prefix + body in a single write.</summary>
    public static async Task WriteFrameAsync<T>(Stream stream, T payload, CancellationToken ct = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, CliProtocolJson.Options);
        if (body.Length is 0 or > MaxFrameBytes)
        {
            throw new CliFrameException($"frame length {body.Length} out of bounds 1..{MaxFrameBytes}");
        }

        var buffer = new byte[PrefixBytes + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)body.Length);
        Array.Copy(body, 0, buffer, PrefixBytes, body.Length);
        await stream.WriteAsync(buffer, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>Read exactly buffer.Length bytes. Returns the total bytes read (0 = clean EOF).</summary>
    private static async Task<int> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), ct);
            if (read <= 0)
            {
                return offset;
            }
            offset += read;
        }
        return offset;
    }
}
