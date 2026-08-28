using System.Net.WebSockets;

namespace LucHeart.WebsocketLibrary.Tests;

/// <summary>
/// Scriptable <see cref="WebSocket"/> stand-in. Receives come from a queue the test fills, sends
/// are recorded, and a send can be held open to assert that the caller actually awaits it.
/// </summary>
internal sealed class FakeWebSocket : WebSocket
{
    private readonly Queue<Frame> _receives = new();
    private ReadOnlyMemory<byte> _pending;
    private Frame? _pendingFrame;

    public List<Frame> Sent { get; } = [];

    /// <summary>When set, every send waits on it before completing.</summary>
    public TaskCompletionSource? SendGate { get; set; }

    public int ReceiveCallCount { get; private set; }

    internal readonly record struct Frame(byte[] Data, WebSocketMessageType Type, bool EndOfMessage);

    /// <summary>Queues one frame. Split a message across several to exercise reassembly.</summary>
    public void EnqueueReceive(byte[] data, WebSocketMessageType type = WebSocketMessageType.Binary,
        bool endOfMessage = true) => _receives.Enqueue(new Frame(data, type, endOfMessage));

    public void EnqueueClose() =>
        _receives.Enqueue(new Frame([], WebSocketMessageType.Close, true));

    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => WebSocketState.Open;
    public override string? SubProtocol => null;

    public override void Abort()
    {
    }

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public override void Dispose()
    {
    }

    public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        ReceiveCallCount++;
        await Task.Yield();

        if (_pendingFrame is null)
        {
            if (_receives.Count == 0) throw new InvalidOperationException("No receive frame scripted");

            _pendingFrame = _receives.Dequeue();
            _pending = _pendingFrame.Value.Data;
        }

        var frame = _pendingFrame.Value;

        if (frame.Type == WebSocketMessageType.Close)
        {
            _pendingFrame = null;
            return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }

        // A frame larger than the read buffer comes back in pieces, exactly like the real thing.
        var count = Math.Min(buffer.Length, _pending.Length);
        _pending.Span[..count].CopyTo(buffer.Span);
        _pending = _pending[count..];

        var frameDone = _pending.Length == 0;
        if (frameDone) _pendingFrame = null;

        return new ValueWebSocketReceiveResult(count, frame.Type, frameDone && frame.EndOfMessage);
    }

    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType,
        bool endOfMessage, CancellationToken cancellationToken)
    {
        var gate = SendGate;
        if (gate is not null) await gate.Task;

        // Copied only after the await, so a caller that recycles its buffer before awaiting
        // would be recorded with whatever the buffer holds by then.
        Sent.Add(new Frame(buffer.ToArray(), messageType, endOfMessage));
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
        CancellationToken cancellationToken) =>
        SendAsync((ReadOnlyMemory<byte>)buffer.AsMemory(), messageType, endOfMessage, cancellationToken).AsTask();

    /// <summary>Everything that was sent, concatenated back into one payload.</summary>
    public byte[] SentPayload() => Sent.SelectMany(f => f.Data).ToArray();
}
