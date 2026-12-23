using System.Net.WebSockets;

namespace Charter.Tunnel;

/// <summary>Reading one whole WebSocket message, shared by both ends of the tunnel.</summary>
public static class TunnelFrames
{
    /// <summary>
    /// Receive one complete message. Throws <see cref="WebSocketException"/> when a message exceeds
    /// <paramref name="maxBytes"/>, which ends the tunnel: neither side sends a frame that large.
    /// </summary>
    public static async Task<(WebSocketMessageType Type, ReadOnlyMemory<byte> Frame)> ReceiveAsync(
        WebSocket socket, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var length = 0;
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return (WebSocketMessageType.Close, ReadOnlyMemory<byte>.Empty);
            }

            length += result.Count;
            if (result.EndOfMessage)
            {
                return (result.MessageType, buffer.AsMemory(0, length));
            }

            if (length == buffer.Length)
            {
                if (buffer.Length >= maxBytes)
                {
                    throw new WebSocketException(WebSocketError.InvalidMessageType, "tunnel frame too large");
                }

                Array.Resize(ref buffer, Math.Min(buffer.Length * 2, maxBytes));
            }
        }
    }
}
