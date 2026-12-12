using System.Buffers;
using System.Net.WebSockets;
using FlatSharp;
using LucHeart.WebsocketLibrary.Serialization;

namespace LucHeart.WebsocketLibrary.Flatbuffers;

/// <summary>
/// FlatSharp backed codec, sending and receiving binary frames.
/// </summary>
/// <typeparam name="TRec">Type of received messages.</typeparam>
/// <typeparam name="TSend">Type of sent messages.</typeparam>
public sealed class FlatbufferWebsocketMessageCodec<TRec, TSend> : IWebsocketMessageCodec<TRec, TSend>
    where TRec : class, IFlatBufferSerializable
    where TSend : class, IFlatBufferSerializable
{
    private readonly ISerializer<TRec> _receiveSerializer;
    private readonly ISerializer<TSend> _sendSerializer;

    public FlatbufferWebsocketMessageCodec(ISerializer<TRec> receiveSerializer, ISerializer<TSend> sendSerializer)
    {
        _receiveSerializer = receiveSerializer;
        _sendSerializer = sendSerializer;
    }

    public WebSocketMessageType MessageType => WebSocketMessageType.Binary;

    /// <remarks>
    /// Parses from a private copy. FlatSharp keeps referencing its input, for byte vectors in every
    /// mode and for every field in lazy and progressive mode, while the buffer handed in here is
    /// recycled as soon as this returns, long before the message handlers have run.
    /// </remarks>
    public TRec? Deserialize(Memory<byte> buffer) => _receiveSerializer.Parse(buffer.ToArray().AsMemory());

    public void Serialize(TSend message, IBufferWriter<byte> destination)
    {
        var maxSize = _sendSerializer.GetMaxSize(message);
        var span = destination.GetSpan(maxSize);
        var written = _sendSerializer.Write(span, message);
        destination.Advance(written);
    }
}
