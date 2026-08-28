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
}

public readonly struct WebsocketConnectOptions
{
    public Uri Uri { get; init; }
}

public delegate Task<OneOf<WebsocketConnectOptions, Error>> WebsocketConnectHook();
