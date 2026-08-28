using FlatSharp;

namespace LucHeart.WebsocketLibrary.Flatbuffers;

/// <summary>
/// FlatBuffers flavour of <see cref="WebsocketClient{TRec,TSend}"/>. Messages are sent as binary
/// frames and parsed with the FlatSharp serializers handed in.
/// </summary>
/// <typeparam name="TRec">Type of received messages.</typeparam>
/// <typeparam name="TSend">Type of sent messages.</typeparam>
public sealed class FlatbufferWebsocketClient<TRec, TSend> : WebsocketClient<TRec, TSend>
    where TRec : class, IFlatBufferSerializable
    where TSend : class, IFlatBufferSerializable
{
    public FlatbufferWebsocketClient(WebsocketConnectHook connectHook, ISerializer<TRec> receiveSerializer,
        ISerializer<TSend> sendSerializer, WebsocketClientOptions? options = null)
        : base(connectHook, new FlatbufferWebsocketMessageCodec<TRec, TSend>(receiveSerializer, sendSerializer),
            options)
    {
    }

    public FlatbufferWebsocketClient(Uri uri, ISerializer<TRec> receiveSerializer, ISerializer<TSend> sendSerializer,
        WebsocketClientOptions? options = null)
        : base(uri, new FlatbufferWebsocketMessageCodec<TRec, TSend>(receiveSerializer, sendSerializer), options)
    {
    }
}
