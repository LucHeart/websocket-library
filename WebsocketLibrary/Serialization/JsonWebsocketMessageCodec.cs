using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;

namespace LucHeart.WebsocketLibrary.Serialization;

/// <summary>
/// System.Text.Json backed codec. This is what <see cref="JsonWebsocketClient{TRec,TSend}"/> uses.
/// </summary>
public sealed class JsonWebsocketMessageCodec<TRec, TSend> : IWebsocketMessageCodec<TRec, TSend>
{
    private readonly JsonSerializerOptions _jsonSerializerOptions;

    public JsonWebsocketMessageCodec(JsonSerializerOptions? jsonSerializerOptions = null)
    {
        _jsonSerializerOptions = jsonSerializerOptions ?? JsonSerializerOptions.Default;
    }

    public WebSocketMessageType MessageType => WebSocketMessageType.Text;

    public TRec? Deserialize(ReadOnlyMemory<byte> buffer) =>
        JsonSerializer.Deserialize<TRec>(buffer.Span, _jsonSerializerOptions);

    public void Serialize(TSend message, IBufferWriter<byte> destination)
    {
        using var writer = new Utf8JsonWriter(destination);
        JsonSerializer.Serialize(writer, message, _jsonSerializerOptions);
    }
}
