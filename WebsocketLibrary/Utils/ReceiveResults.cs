namespace LucHeart.WebsocketLibrary.Utils;

/// <summary>
/// When deserializing a received message failed
/// </summary>
public readonly record struct DeserializeFailed(Exception Exception);

/// <summary>
/// When the websocket sent a close frame
/// </summary>
public readonly struct WebsocketClosure;
