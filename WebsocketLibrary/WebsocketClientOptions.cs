using System.Text.Json;
using LucHeart.WebsocketLibrary.Reconnection;
using Microsoft.Extensions.Logging;
using OneOf;
using OneOf.Types;

namespace LucHeart.WebsocketLibrary;

public sealed class WebsocketClientOptions
{
    public static readonly TimeSpan DefaultKeepAliveInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultKeepAliveTimeout = TimeSpan.FromSeconds(20);
    public const uint DefaultMaxMessageSize = 512_000; // 512 000 bytes

    public ILogger? Logger { get; set; } = null;

    /// <summary>
    /// Only used by <see cref="JsonWebsocketClient{TRec,TSend}"/>.
    /// </summary>
    public JsonSerializerOptions? JsonSerializerOptions { get; set; } = null;

    public IDictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();
    public IReconnectPolicy ReconnectPolicy { get; set; } = new DefaultReconnectPolicy();

    /// <summary>
    /// How often to send a websocket ping. Together with <see cref="KeepAliveTimeout"/> this is
    /// what detects a half open connection, where the peer is gone but no close frame ever arrives.
    /// </summary>
    public TimeSpan KeepAliveInterval { get; set; } = DefaultKeepAliveInterval;

    /// <summary>
    /// How long to wait for a pong before considering the connection dead. Requires .NET 9 or newer,
    /// ignored on netstandard.
    /// </summary>
    public TimeSpan KeepAliveTimeout { get; set; } = DefaultKeepAliveTimeout;

    /// <summary>
    /// Largest message accepted or sent, in bytes.
    /// </summary>
    public uint MaxMessageSize { get; set; } = DefaultMaxMessageSize;

    /// <summary>
    /// How received messages are handed to the message handlers, see <see cref="MessageDispatchMode"/>.
    /// </summary>
    public MessageDispatchMode MessageDispatch { get; set; } = MessageDispatchMode.Ordered;

    /// <summary>
    /// Most received messages kept waiting for their handlers in
    /// <see cref="MessageDispatchMode.Ordered"/>, null for no limit. Without a limit a handler that
    /// stays slower than the server grows the backlog for as long as it lasts. What happens when the
    /// limit is hit is set by <see cref="ReceiveQueueFullMode"/>. Ignored in
    /// <see cref="MessageDispatchMode.Parallel"/>, which keeps no backlog.
    /// </summary>
    public int? ReceiveQueueCapacity { get; set; } = null;

    /// <summary>
    /// What to do with a received message when <see cref="ReceiveQueueCapacity"/> is reached.
    /// </summary>
    public ReceiveQueueFullMode ReceiveQueueFullMode { get; set; } = ReceiveQueueFullMode.Wait;

    public static readonly TimeSpan DefaultCloseTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long closing waits on each step: sending the close frame, the server answering it, and
    /// the message handlers finishing what was received, see
    /// <see cref="WebsocketClient{TRec,TSend}.CloseAsync"/>. <see cref="Timeout.InfiniteTimeSpan"/>
    /// waits for as long as it takes.
    /// </summary>
    public TimeSpan CloseTimeout { get; set; } = DefaultCloseTimeout;
}

/// <summary>
/// What happens to a received message when <see cref="WebsocketClientOptions.ReceiveQueueCapacity"/>
/// is reached.
/// </summary>
public enum ReceiveQueueFullMode
{
    /// <summary>
    /// Stop receiving until the handlers make room. Nothing is lost, the server is slowed down
    /// through TCP flow control instead. Keepalive pongs are not read meanwhile either, so a
    /// handler stuck for longer than the keepalive timeout gets the connection dropped.
    /// </summary>
    Wait = 0,

    /// <summary>
    /// Drop the oldest waiting message to make room for the new one.
    /// </summary>
    DropOldest = 1,

    /// <summary>
    /// Drop the message that just arrived.
    /// </summary>
    DropIncoming = 2,
}

public readonly struct WebsocketConnectOptions
{
    public Uri Uri { get; init; }
}

public delegate Task<OneOf<WebsocketConnectOptions, Error>> WebsocketConnectHook();
