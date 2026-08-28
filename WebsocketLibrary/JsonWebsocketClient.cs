using LucHeart.WebsocketLibrary.Serialization;

namespace LucHeart.WebsocketLibrary;

/// <summary>
/// JSON flavour of <see cref="WebsocketClient{TRec,TSend}"/>. Messages are sent as text frames and
/// deserialized with System.Text.Json.
/// </summary>
/// <typeparam name="TRec">Type of received messages.</typeparam>
/// <typeparam name="TSend">Type of sent messages.</typeparam>
public sealed class JsonWebsocketClient<TRec, TSend> : WebsocketClient<TRec, TSend>
{
    public JsonWebsocketClient(WebsocketConnectHook connectHook, WebsocketClientOptions? options = null)
        : base(connectHook, new JsonWebsocketMessageCodec<TRec, TSend>(options?.JsonSerializerOptions), options)
    {
    }

    public JsonWebsocketClient(Uri uri, WebsocketClientOptions? options = null)
        : base(uri, new JsonWebsocketMessageCodec<TRec, TSend>(options?.JsonSerializerOptions), options)
    {
    }
}
