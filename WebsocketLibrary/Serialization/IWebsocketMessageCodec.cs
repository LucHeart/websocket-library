using System.Buffers;
using System.Net.WebSockets;

namespace LucHeart.WebsocketLibrary.Serialization;

/// <summary>
/// Translates between wire bytes and message objects. Implement this to run
/// <see cref="WebsocketClient{TRec,TSend}"/> over a serialization format of your choosing.
/// </summary>
/// <typeparam name="TRec">Type of received messages.</typeparam>
/// <typeparam name="TSend">Type of sent messages.</typeparam>
public interface IWebsocketMessageCodec<TRec, in TSend>
{
    /// <summary>
    /// Frame type used for outgoing messages, text for human readable formats such as JSON,
    /// binary for everything else.
    /// </summary>
    WebSocketMessageType MessageType { get; }

    /// <summary>
    /// Deserializes a fully received message.
    /// </summary>
    TRec? Deserialize(ReadOnlyMemory<byte> buffer);

    /// <summary>
    /// Serializes a message into the given writer. The writer is owned by the caller and its
    /// memory is only valid until the send completes.
    /// </summary>
    void Serialize(TSend message, IBufferWriter<byte> destination);
}
