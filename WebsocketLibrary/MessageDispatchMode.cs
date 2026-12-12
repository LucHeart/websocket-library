namespace LucHeart.WebsocketLibrary;

/// <summary>
/// How received messages are handed to <see cref="WebsocketClient{TRec,TSend}.OnMessage"/>
/// subscribers. In both modes the handlers run on the thread pool, so a slow handler never stalls
/// the receive side.
/// </summary>
public enum MessageDispatchMode
{
    /// <summary>
    /// Messages are handled one after another, in the order they arrived. All subscribers of a
    /// message have finished before the next message is handed out. A slow handler builds a
    /// backlog, and a handler that never completes stops dispatching altogether.
    /// </summary>
    Ordered = 0,

    /// <summary>
    /// Every message is dispatched on its own thread pool task as soon as it arrives. Handlers of
    /// different messages run concurrently and may complete, or even start, out of order.
    /// </summary>
    Parallel = 1,
}
