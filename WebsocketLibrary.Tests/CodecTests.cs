using System.Buffers;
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

        // Surfaces the real parse failure instead of an opaque "expected true".
        if (result.IsT1) throw result.AsT1.Exception;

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
        var message = new TestMessage { Id = 7, Name = "hub", Note = "relaying" };

        await WebsocketMessageUtils.SendFullMessageAsync(message, socket, codec, 512_000, CancellationToken.None);

        socket.EnqueueReceive(socket.SentPayload());
        var result = await WebsocketMessageUtils.ReceiveFullMessageAsync(socket, codec, 512_000,
            CancellationToken.None);

        if (result.IsT1) throw result.AsT1.Exception;

        await Assert.That(result.AsT0!.Id).IsEqualTo(7);
        await Assert.That(result.AsT0!.Name).IsEqualTo("hub");
        await Assert.That(result.AsT0!.Note).IsEqualTo("relaying");
    }

    /// <summary>
    /// The codec advances the writer by what FlatSharp actually wrote, not by the size estimate it
    /// reserved. Getting that wrong appends the slack to the frame and corrupts the message.
    /// </summary>
    [Test]
    public async Task WritesOnlyTheSerializedBytes_NotTheReservedEstimate()
    {
        var codec = Codec();
        var message = new TestMessage { Id = 1, Name = "a", Note = "b" };

        using var writer = new PooledBufferWriter();
        codec.Serialize(message, writer);

        var reserved = TestMessage.Serializer.GetMaxSize(message);
        var reference = new byte[reserved];
        var expected = TestMessage.Serializer.Write(reference.AsSpan(), message);

        await Assert.That(writer.WrittenMemory.Length).IsEqualTo(expected);
        await Assert.That(writer.WrittenMemory.ToArray()).IsEquivalentTo(reference.Take(expected).ToArray());
    }

    /// <summary>
    /// Regression: FlatSharp leaves alignment padding untouched, and the writer is pooled, so the
    /// padding used to carry bytes of earlier messages onto the wire. Showed up as the test above
    /// failing only when the pool handed out a used array, on CI but not locally.
    /// </summary>
    [Test]
    public async Task DoesNotLeakStaleBytesFromTheWriter()
    {
        var codec = Codec();
        var message = new TestMessage { Id = 1, Name = "a", Note = "b" };

        var dirty = new DirtyBufferWriter(4096);
        codec.Serialize(message, dirty);

        var reference = new byte[TestMessage.Serializer.GetMaxSize(message)];
        var expected = TestMessage.Serializer.Write(reference.AsSpan(), message);

        await Assert.That(dirty.Written.ToArray()).IsEquivalentTo(reference.Take(expected).ToArray(),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>
    /// Hands out memory full of 0xAA, like a pooled array that held another message before.
    /// </summary>
    private sealed class DirtyBufferWriter(int size) : IBufferWriter<byte>
    {
        private readonly byte[] _buffer = Enumerable.Repeat((byte)0xAA, size).ToArray();
        private int _written;

        public ReadOnlyMemory<byte> Written => _buffer.AsMemory(0, _written);
        public void Advance(int count) => _written += count;
        public Memory<byte> GetMemory(int sizeHint = 0) => _buffer.AsMemory(_written);
        public Span<byte> GetSpan(int sizeHint = 0) => _buffer.AsSpan(_written);
    }

    [Test]
    public async Task RoundTripsAMessageSpanningManyFrames()
    {
        var codec = Codec();
        var socket = new FakeWebSocket();
        var note = new string('x', 30_000);
        var message = new TestMessage { Id = 3, Name = "big", Note = note };

        await WebsocketMessageUtils.SendFullMessageAsync(message, socket, codec, 512_000, CancellationToken.None,
            chunkSize: 4096);

        await Assert.That(socket.Sent.Count).IsGreaterThan(1);

        socket.EnqueueReceive(socket.SentPayload());
        var result = await WebsocketMessageUtils.ReceiveFullMessageAsync(socket, codec, 512_000,
            CancellationToken.None);

        if (result.IsT1) throw result.AsT1.Exception;

        await Assert.That(result.AsT0!.Note).IsEqualTo(note);
    }

    /// <summary>
    /// Regression: the codec used to take a ReadOnlyMemory, which FlatSharp rejects outright for any
    /// schema holding a byte vector ("ReadOnlyMemory inputs may not deserialize writable memory").
    /// </summary>
    [Test]
    public async Task Deserialize_AcceptsSchemasWithByteVectors()
    {
        var codec = new FlatbufferWebsocketMessageCodec<BinaryMessage, BinaryMessage>(
            BinaryMessage.Serializer, BinaryMessage.Serializer);

        var payload = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

        using var writer = new PooledBufferWriter();
        codec.Serialize(new BinaryMessage { Payload = payload }, writer);

        var buffer = writer.WrittenMemory.ToArray().AsMemory();
        var parsed = codec.Deserialize(buffer);

        await Assert.That(parsed!.Payload!.Value.ToArray()).IsEquivalentTo(payload);
    }

    /// <summary>
    /// Regression: the receive buffer is pooled and reused for the next message right after
    /// Deserialize returns, while the handlers run later. A byte vector aliases its input, so the
    /// codec has to parse from its own copy or the handlers see the next message's bytes.
    /// </summary>
    [Test]
    public async Task Deserialize_SurvivesTheBufferBeingReused()
    {
        var codec = new FlatbufferWebsocketMessageCodec<BinaryMessage, BinaryMessage>(
            BinaryMessage.Serializer, BinaryMessage.Serializer);

        var payload = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

        using var writer = new PooledBufferWriter();
        codec.Serialize(new BinaryMessage { Payload = payload }, writer);

        var buffer = writer.WrittenMemory.ToArray().AsMemory();
        var parsed = codec.Deserialize(buffer);

        // What the pool does to the buffer once the next message comes in.
        buffer.Span.Fill(0xFF);

        await Assert.That(parsed!.Payload!.Value.ToArray()).IsEquivalentTo(payload);
    }
}
