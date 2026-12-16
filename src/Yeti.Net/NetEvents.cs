namespace Yeti.Net;

/// <summary>A connection was established.</summary>
public readonly struct NetConnectedEvent
{
    /// <summary>
    /// On the server, the new client. On the client, the client's own id, as assigned by the server.
    /// </summary>
    public readonly ConnectionId Connection;

    internal NetConnectedEvent(ConnectionId connection) => Connection = connection;
}

/// <summary>A connection ended, or a connection attempt failed.</summary>
public readonly struct NetDisconnectedEvent
{
    /// <summary>
    /// On the server, the client that left. On the client, the client's own id, or <see cref="ConnectionId.None"/>
    /// if the connection never completed (rejected, unreachable).
    /// </summary>
    public readonly ConnectionId Connection;

    /// <summary>Why it ended.</summary>
    public readonly DisconnectCause Cause;

    /// <summary>A human-readable reason, e.g. the server's rejection message or the reason passed to a kick.</summary>
    public readonly string Reason;

    internal NetDisconnectedEvent(ConnectionId connection, DisconnectCause cause, string reason)
    {
        Connection = connection;
        Cause = cause;
        Reason = reason;
    }
}

/// <summary>
/// The connection events of the current frame. A resource added by <see cref="NetServerPlugin"/> and
/// <see cref="NetClientPlugin"/>.
/// </summary>
/// <remarks>
/// The buffers are refilled each frame in <see cref="Phase.First"/> (at <see cref="SystemOrder.Engine"/>) and stay
/// valid until the next frame's <see cref="Phase.First"/>, so every later system of the frame sees them exactly
/// once, in any phase. Fixed systems may see them zero or several times, because a frame can run zero or several
/// fixed steps: react in <see cref="Phase.PreUpdate"/> or <see cref="Phase.Update"/> instead. Disconnects made
/// locally (<see cref="NetServer.Disconnect"/>, <see cref="NetClient.Disconnect"/>) are reported in the next frame.
/// Don't keep the spans.
/// </remarks>
public sealed class NetEvents
{
    internal readonly EventBuffer<NetConnectedEvent> ConnectedBuffer = new();
    internal readonly EventBuffer<NetDisconnectedEvent> DisconnectedBuffer = new();

    internal NetEvents() { }

    /// <summary>Connections established this frame.</summary>
    public ReadOnlySpan<NetConnectedEvent> Connected => ConnectedBuffer.Span;

    /// <summary>Connections that ended (or failed to start) this frame.</summary>
    public ReadOnlySpan<NetDisconnectedEvent> Disconnected => DisconnectedBuffer.Span;

    internal void Clear()
    {
        ConnectedBuffer.Clear();
        DisconnectedBuffer.Clear();
    }
}

/// <summary>A growable array that keeps its storage across clears.</summary>
internal sealed class EventBuffer<T>
{
    private T[] _items = new T[8];
    private int _count;

    public ReadOnlySpan<T> Span => new(_items, 0, _count);

    public int Count => _count;

    public void Add(in T item)
    {
        if (_count == _items.Length)
            Array.Resize(ref _items, _items.Length * 2);
        _items[_count++] = item;
    }

    public void Clear()
    {
        // Clear references (strings, managed message fields) so they can be collected.
        if (System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            Array.Clear(_items, 0, _count);
        _count = 0;
    }
}
