using System.Buffers;
using System.Net.WebSockets;
using LucHeart.WebsocketLibrary.Serialization;
using Microsoft.IO;
using OneOf;

namespace LucHeart.WebsocketLibrary.Utils;

/// <summary>
/// Codec agnostic websocket framing. Reads and writes whole messages, chunked so a large payload
/// does not need one contiguous send.
/// </summary>
public static class WebsocketMessageUtils
{
    public static readonly RecyclableMemoryStreamManager RecyclableMemory = new();

    /// <summary>
    /// Reads a full message off the socket and hands it to the codec.
    /// </summary>
    public static async Task<OneOf<TRec?, DeserializeFailed, WebsocketClosure>> ReceiveFullMessageAsync<TRec, TSend>(
        WebSocket socket, IWebsocketMessageCodec<TRec, TSend> codec, uint maxMessageSize,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            ValueWebSocketReceiveResult result;
            await using var message = RecyclableMemory.GetStream();
            var bytes = 0;
            do
            {
                result = await socket.ReceiveAsync(new Memory<byte>(buffer), cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close) return new WebsocketClosure();

                bytes += result.Count;
                // Guard on what has actually been accumulated, not on the rented buffer size.
                if (bytes > maxMessageSize) throw new MessageTooLongException();

                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            try
            {
                return codec.Deserialize(message.GetBuffer().AsMemory(0, bytes));
            }
            catch (Exception e)
            {
                return new DeserializeFailed { Exception = e };
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Serializes and sends a full message.
    /// </summary>
    public static async Task SendFullMessageAsync<TRec, TSend>(TSend message, WebSocket socket,
        IWebsocketMessageCodec<TRec, TSend> codec, uint maxMessageSize, CancellationToken cancellationToken,
        int chunkSize = 4096)
    {
        using var writer = new PooledBufferWriter();
        codec.Serialize(message, writer);

        var payload = writer.WrittenMemory;
        if (payload.Length > maxMessageSize) throw new MessageTooLongException();

        // Awaited inside the using, the pooled buffer must stay ours until the last frame is out.
        await SendFullMessageBytesAsync(payload, socket, codec.MessageType, cancellationToken, chunkSize);
    }

    private static async Task SendFullMessageBytesAsync(ReadOnlyMemory<byte> msg, WebSocket socket,
        WebSocketMessageType messageType, CancellationToken cancellationToken, int chunkSize)
    {
        if (msg.Length == 0)
        {
            await socket.SendAsync(msg, messageType, true, cancellationToken);
            return;
        }

        var doneBytes = 0;

        while (doneBytes < msg.Length)
        {
            var bytesProcessing = Math.Min(chunkSize, msg.Length - doneBytes);
            var buffer = msg.Slice(doneBytes, bytesProcessing);

            doneBytes += bytesProcessing;
            await socket.SendAsync(buffer, messageType, doneBytes >= msg.Length, cancellationToken);
        }
    }
}
