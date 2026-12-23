using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Charter.Tunnel;

/// <summary>
/// The contract between a relayed <c>charter review</c> and the relay service (Charter #279).
/// </summary>
/// <remarks>
/// <para>The authoring machine opens ONE outbound WebSocket to the relay. The relay sends each browser
/// request down it as a <see cref="TunnelMessage"/> of type <see cref="Request"/>; the machine replays it
/// against its own loopback review server and answers with <see cref="ResponseHead"/>, zero or more binary
/// body chunks, then <see cref="End"/>.</para>
/// <para>Text frames are JSON <see cref="TunnelMessage"/>s. Binary frames are response body chunks: an
/// 8-byte big-endian stream id, then the bytes. A request body is small and rides inline in the request
/// frame, base64-encoded.</para>
/// </remarks>
public static class TunnelProtocol
{
    /// <summary>Protocol version sent in <see cref="Hello"/>. Bump on any incompatible change.</summary>
    public const int Version = 1;

    /// <summary>The relay path the authoring machine's WebSocket connects to.</summary>
    public const string TunnelPath = "/tunnel";

    /// <summary>Every relayed review lives under <c>/r/&lt;review id&gt;/</c> on the relay's hostname.</summary>
    public const string ReviewPathPrefix = "/r/";

    /// <summary>
    /// What the relayed page sends where the loopback page sends the capability key. The real key never
    /// leaves the authoring machine: the tunnel client swaps this placeholder for it on each replayed request.
    /// </summary>
    public const string KeyPlaceholder = "relay";

    /// <summary>The largest request body the relay forwards. Review requests are small JSON documents.</summary>
    public const int MaxRequestBodyBytes = 1024 * 1024;

    /// <summary>The largest response body chunk sent in one binary frame.</summary>
    public const int MaxChunkBytes = 32 * 1024;

    /// <summary>The largest text frame either side accepts (a request frame carries a base64 body).</summary>
    public const int MaxTextFrameBytes = (MaxRequestBodyBytes * 4 / 3) + (64 * 1024);

    /// <summary>Machine → relay, first frame: which review this tunnel serves.</summary>
    public const string Hello = "hello";

    /// <summary>Relay → machine: the tunnel is registered; carries the public URL.</summary>
    public const string Ready = "ready";

    /// <summary>Relay → machine: registration refused; carries the reason. The relay then closes.</summary>
    public const string Refused = "refused";

    /// <summary>Relay → machine: one browser request to replay.</summary>
    public const string Request = "req";

    /// <summary>Machine → relay: the status and headers of a response.</summary>
    public const string ResponseHead = "res";

    /// <summary>Machine → relay: the response body is complete.</summary>
    public const string End = "end";

    /// <summary>Machine → relay: the request could not be replayed; carries the reason.</summary>
    public const string Abort = "abort";

    /// <summary>Relay → machine: the browser went away; stop replaying this request.</summary>
    public const string Cancel = "cancel";

    private const int ChunkHeaderBytes = sizeof(long);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// True when <paramref name="reviewId"/> has the shape of a review id: 16 to 64 URL-safe characters. Both
    /// sides check it, because the id becomes a URL path segment.
    /// </summary>
    public static bool IsValidReviewId(string? reviewId)
    {
        if (reviewId is null || reviewId.Length is < 16 or > 64)
        {
            return false;
        }

        foreach (var c in reviewId)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Serialize a text frame.</summary>
    public static byte[] Encode(TunnelMessage message) => JsonSerializer.SerializeToUtf8Bytes(message, Json);

    /// <summary>Parse a text frame, or null when it is not a well-formed message.</summary>
    public static TunnelMessage? Decode(ReadOnlySpan<byte> frame)
    {
        try
        {
            var message = JsonSerializer.Deserialize<TunnelMessage>(frame, Json);
            return string.IsNullOrEmpty(message?.T) ? null : message;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Build a binary body-chunk frame for stream <paramref name="id"/>.</summary>
    public static byte[] EncodeChunk(long id, ReadOnlySpan<byte> body)
    {
        var frame = new byte[ChunkHeaderBytes + body.Length];
        BinaryPrimitives.WriteInt64BigEndian(frame, id);
        body.CopyTo(frame.AsSpan(ChunkHeaderBytes));
        return frame;
    }

    /// <summary>Split a binary frame into its stream id and body. False when the frame is too short.</summary>
    public static bool TryDecodeChunk(ReadOnlyMemory<byte> frame, out long id, out ReadOnlyMemory<byte> body)
    {
        if (frame.Length < ChunkHeaderBytes)
        {
            id = 0;
            body = default;
            return false;
        }

        id = BinaryPrimitives.ReadInt64BigEndian(frame.Span);
        body = frame[ChunkHeaderBytes..];
        return true;
    }
}

/// <summary>One JSON text frame. <see cref="T"/> names the type; the other fields are set per type.</summary>
public sealed record TunnelMessage
{
    /// <summary>The frame type: one of the constants on <see cref="TunnelProtocol"/>.</summary>
    public string T { get; init; } = "";

    /// <summary>The request/response stream this frame belongs to.</summary>
    public long Id { get; init; }

    /// <summary><see cref="TunnelProtocol.Hello"/>: the protocol version the machine speaks.</summary>
    public int? Version { get; init; }

    /// <summary><see cref="TunnelProtocol.Hello"/>: the review this tunnel serves.</summary>
    public string? ReviewId { get; init; }

    /// <summary><see cref="TunnelProtocol.Hello"/>: the plan's file name, shown on the relay's list page.</summary>
    public string? Plan { get; init; }

    /// <summary><see cref="TunnelProtocol.Ready"/>: the public URL of the review.</summary>
    public string? PublicUrl { get; init; }

    /// <summary><see cref="TunnelProtocol.Refused"/> / <see cref="TunnelProtocol.Abort"/>: why.</summary>
    public string? Reason { get; init; }

    /// <summary><see cref="TunnelProtocol.Request"/>: the HTTP method.</summary>
    public string? Method { get; init; }

    /// <summary><see cref="TunnelProtocol.Request"/>: path and query, with the <c>/r/&lt;id&gt;</c> prefix removed.</summary>
    public string? Path { get; init; }

    /// <summary><see cref="TunnelProtocol.ResponseHead"/>: the HTTP status code.</summary>
    public int? Status { get; init; }

    /// <summary>Request or response headers.</summary>
    public Dictionary<string, string>? Headers { get; init; }

    /// <summary><see cref="TunnelProtocol.Request"/>: the request body, base64-encoded, or null for none.</summary>
    public string? Body { get; init; }
}
