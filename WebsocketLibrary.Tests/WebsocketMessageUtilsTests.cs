using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using LucHeart.WebsocketLibrary.Serialization;
using LucHeart.WebsocketLibrary.Utils;

namespace LucHeart.WebsocketLibrary.Tests;

public class WebsocketMessageUtilsTests
{
    private const uint MaxMessageSize = 512_000;

    /// <summary>Passes bytes straight through, so a test asserts on framing rather than a format.</summary>
    private sealed class PassthroughCodec : IWebsocketMessageCodec<byte[], byte[]>
    {
        public WebSocketMessageType MessageType { get; init; } = WebSocketMessageType.Binary;

        public Func<ReadOnlyMemory<byte>, byte[]>? DeserializeOverride { get; init; }

        public byte[]? Deserialize(ReadOnlyMemory<byte> buffer) =>
            DeserializeOverride is not null ? DeserializeOverride(buffer) : buffer.ToArray();

        public void Serialize(byte[] message, IBufferWriter<byte> destination)
        {
            var span = destination.GetSpan(message.Length);
            message.CopyTo(span);
            destination.Advance(message.Length);
        }
    }

    [Test]
    public async Task Send_SplitsIntoChunks_AndOnlyMarksTheLastAsEndOfMessage()
    {
        var socket = new FakeWebSocket();
        var payload = Enumerable.Range(0, 10_000).Select(i => (byte)i).ToArray();

        await WebsocketMessageUtils.SendFullMessageAsync(payload, socket, new PassthroughCodec(), MaxMessageSize,
            CancellationToken.None, chunkSize: 4096);

        await Assert.That(socket.Sent.Count).IsEqualTo(3);
        await Assert.That(socket.Sent.Select(f => f.EndOfMessage)).IsEquivalentTo(new[] { false, false, true });
        await Assert.That(socket.SentPayload()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task Send_UsesTheCodecsMessageType()
    {
        var socket = new FakeWebSocket();
        var codec = new PassthroughCodec { MessageType = WebSocketMessageType.Text };

        await WebsocketMessageUtils.SendFullMessageAsync("hi"u8.ToArray(), socket, codec, MaxMessageSize,
            CancellationToken.None);

        await Assert.That(socket.Sent.All(f => f.Type == WebSocketMessageType.Text)).IsTrue();
    }

    [Test]
    public async Task Send_EmptyPayload_StillSendsOneEndOfMessageFrame()
    {
        var socket = new FakeWebSocket();

        await WebsocketMessageUtils.SendFullMessageAsync([], socket, new PassthroughCodec(), MaxMessageSize,
            CancellationToken.None);

        await Assert.That(socket.Sent.Count).IsEqualTo(1);
        await Assert.That(socket.Sent[0].EndOfMessage).IsTrue();
        await Assert.That(socket.Sent[0].Data.Length).IsEqualTo(0);
    }

    /// <summary>
    /// Regression: the send used to be returned rather than awaited, which handed the pooled
    /// serialization buffer back while the socket was still reading out of it.
    /// </summary>
    [Test]
    public async Task Send_DoesNotCompleteUntilEverySendHasCompleted()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var socket = new FakeWebSocket { SendGate = gate };
        var payload = new byte[10_000];

        var send = WebsocketMessageUtils.SendFullMessageAsync(payload, socket, new PassthroughCodec(), MaxMessageSize,
            CancellationToken.None, chunkSize: 4096);

        await Task.Delay(50);
        await Assert.That(send.IsCompleted).IsFalse();

        gate.SetResult();
        await send;

        await Assert.That(socket.SentPayload().Length).IsEqualTo(payload.Length);
    }

    [Test]
    public async Task Send_LargerThanMax_Throws()
    {
        var socket = new FakeWebSocket();

        await Assert.ThrowsAsync<MessageTooLongException>(() =>
            WebsocketMessageUtils.SendFullMessageAsync(new byte[64], socket, new PassthroughCodec(), 32,
                CancellationToken.None));

        await Assert.That(socket.Sent.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Receive_ReassemblesAMultiFrameMessage()
    {
        var socket = new FakeWebSocket();
        socket.EnqueueReceive("hello "u8.ToArray(), endOfMessage: false);
        socket.EnqueueReceive("world"u8.ToArray());

        var result = await WebsocketMessageUtils.ReceiveFullMessageAsync(socket, new PassthroughCodec(),
            MaxMessageSize, CancellationToken.None);

        await Assert.That(result.IsT0).IsTrue();
        await Assert.That(Encoding.UTF8.GetString(result.AsT0!)).IsEqualTo("hello world");
    }

    [Test]
    public async Task Receive_HandlesAMessageLargerThanTheReadBuffer()
    {
        var socket = new FakeWebSocket();
        var payload = Enumerable.Range(0, 20_000).Select(i => (byte)i).ToArray();
        socket.EnqueueReceive(payload);

        var result = await WebsocketMessageUtils.ReceiveFullMessageAsync(socket, new PassthroughCodec(),
            MaxMessageSize, CancellationToken.None);

        await Assert.That(result.IsT0).IsTrue();
        await Assert.That(result.AsT0!).IsEquivalentTo(payload);
        await Assert.That(socket.ReceiveCallCount).IsGreaterThan(1);
    }

    [Test]
    public async Task Receive_CloseFrame_ReportsClosure()
    {
        var socket = new FakeWebSocket();
        socket.EnqueueClose();

        var result = await WebsocketMessageUtils.ReceiveFullMessageAsync(socket, new PassthroughCodec(),
            MaxMessageSize, CancellationToken.None);

        await Assert.That(result.IsT2).IsTrue();
    }

    [Test]
    public async Task Receive_CodecThrows_ReportsDeserializeFailed()
    {
        var socket = new FakeWebSocket();
        socket.EnqueueReceive("nonsense"u8.ToArray());

        var codec = new PassthroughCodec { DeserializeOverride = _ => throw new InvalidOperationException("bad") };

        var result = await WebsocketMessageUtils.ReceiveFullMessageAsync(socket, codec, MaxMessageSize,
            CancellationToken.None);

        await Assert.That(result.IsT1).IsTrue();
        await Assert.That(result.AsT1.Exception).IsTypeOf<InvalidOperationException>();
    }

    /// <summary>
    /// Regression: the cap used to be checked against the rented buffer's length rather than the
    /// bytes accumulated so far, so it never actually tripped.
    /// </summary>
    [Test]
    public async Task Receive_OverTheCap_Throws()
    {
        var socket = new FakeWebSocket();
        socket.EnqueueReceive(new byte[8192]);

        await Assert.ThrowsAsync<MessageTooLongException>(() =>
            WebsocketMessageUtils.ReceiveFullMessageAsync(socket, new PassthroughCodec(), 4096,
                CancellationToken.None));
    }
}
