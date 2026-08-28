using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FlatSharp;
using LucHeart.WebsocketLibrary.Flatbuffers;
using LucHeart.WebsocketLibrary.Serialization;
using LucHeart.WebsocketLibrary.Tests.Schema;
using LucHeart.WebsocketLibrary.Utils;

namespace LucHeart.WebsocketLibrary.Tests;

public class JsonWebsocketMessageCodecTests
{
    private sealed record Payload(int Id, string Name);

    [Test]
    public async Task SendsTextFrames()
    {
        var codec = new JsonWebsocketMessageCodec<Payload, Payload>();

        await Assert.That(codec.MessageType).IsEqualTo(WebSocketMessageType.Text);
    }

    [Test]
    public async Task RoundTripsThroughTheWire()
    {
        var codec = new JsonWebsocketMessageCodec<Payload, Payload>();
        var socket = new FakeWebSocket();
        var message = new Payload(42, "hello");

        await WebsocketMessageUtils.SendFullMessageAsync(message, socket, codec, 512_000, CancellationToken.None);

        socket.EnqueueReceive(socket.SentPayload(), WebSocketMessageType.Text);
        var result = await WebsocketMessageUtils.ReceiveFullMessageAsync(socket, codec, 512_000,
            CancellationToken.None);

        await Assert.That(result.IsT0).IsTrue();
        await Assert.That(result.AsT0).IsEqualTo(message);
    }

    [Test]
    public async Task HonoursTheSuppliedSerializerOptions()
    {
        var codec = new JsonWebsocketMessageCodec<Payload, Payload>(new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        });

        using var writer = new PooledBufferWriter();
        codec.Serialize(new Payload(1, "x"), writer);

        await Assert.That(Encoding.UTF8.GetString(writer.WrittenMemory.ToArray())).Contains("\"name\"");
    }

    [Test]
    public async Task MalformedJson_SurfacesAsDeserializeFailed()
    {
        var codec = new JsonWebsocketMessageCodec<Payload, Payload>();
        var socket = new FakeWebSocket();
        socket.EnqueueReceive("{not json"u8.ToArray(), WebSocketMessageType.Text);

        var result = await WebsocketMessageUtils.ReceiveFullMessageAsync(socket, codec, 512_000,
            CancellationToken.None);

        await Assert.That(result.IsT1).IsTrue();
    }
}

public class FlatbufferWebsocketMessageCodecTests
{
    private static FlatbufferWebsocketMessageCodec<TestMessage, TestMessage> Codec() =>
        new(TestMessage.Serializer, TestMessage.Serializer);

    [Test]
    public async Task SendsBinaryFrames()
    {
        await Assert.That(Codec().MessageType).IsEqualTo(WebSocketMessageType.Binary);
    }

    [Test]
    public async Task RoundTripsThroughTheWire()
    {
        var codec = Codec();
        var socket = new FakeWebSocket();
        var message = new TestMessage { Id = 7, Name = "hub", Payload = new byte[] { 1, 2, 3, 4 } };

        await WebsocketMessageUtils.SendFullMessageAsync(message, socket, codec, 512_000, CancellationToken.None);

        socket.EnqueueReceive(socket.SentPayload());
        var result = await WebsocketMessageUtils.ReceiveFullMessageAsync(socket, codec, 512_000,
            CancellationToken.None);

        await Assert.That(result.IsT0).IsTrue();
        await Assert.That(result.AsT0!.Id).IsEqualTo(7);
        await Assert.That(result.AsT0!.Name).IsEqualTo("hub");
        await Assert.That(result.AsT0!.Payload!.Value.ToArray()).IsEquivalentTo(new byte[] { 1, 2, 3, 4 });
    }

    /// <summary>
    /// The codec advances the writer by what FlatSharp actually wrote, not by the size estimate it
    /// reserved. Getting that wrong appends the slack to the frame and corrupts the message.
    /// </summary>
    [Test]
    public async Task WritesOnlyTheSerializedBytes_NotTheReservedEstimate()
    {
        var codec = Codec();
        var message = new TestMessage { Id = 1, Name = "a", Payload = new byte[] { 9 } };

        using var writer = new PooledBufferWriter();
        codec.Serialize(message, writer);

        var reserved = TestMessage.Serializer.GetMaxSize(message);
        var reference = new byte[reserved];
        var expected = TestMessage.Serializer.Write(reference.AsSpan(), message);

        // Exactly the bytes FlatSharp wrote, with none of the reserved slack trailing behind them.
        await Assert.That(writer.WrittenMemory.Length).IsEqualTo(expected);
        await Assert.That(writer.WrittenMemory.ToArray()).IsEquivalentTo(reference.Take(expected).ToArray());
    }

    [Test]
    public async Task RoundTripsAMessageSpanningManyFrames()
    {
        var codec = Codec();
        var socket = new FakeWebSocket();
        var payload = Enumerable.Range(0, 30_000).Select(i => (byte)i).ToArray();
        var message = new TestMessage { Id = 3, Name = "big", Payload = payload.AsMemory() };

        await WebsocketMessageUtils.SendFullMessageAsync(message, socket, codec, 512_000, CancellationToken.None,
            chunkSize: 4096);

        await Assert.That(socket.Sent.Count).IsGreaterThan(1);

        socket.EnqueueReceive(socket.SentPayload());
        var result = await WebsocketMessageUtils.ReceiveFullMessageAsync(socket, codec, 512_000,
            CancellationToken.None);

        await Assert.That(result.IsT0).IsTrue();
        await Assert.That(result.AsT0!.Payload!.Value.ToArray()).IsEquivalentTo(payload);
    }
}
