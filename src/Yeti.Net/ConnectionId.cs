namespace Yeti.Net;

/// <summary>
/// Identifies one client connection. The server assigns it when the client connects, counting up from 1, and never
/// reuses it, so an id held after its client left can't accidentally address a newer client.
/// </summary>
/// <remarks>
/// <see cref="None"/> (0) means "no connection", e.g. a client that isn't connected yet. On the client, messages
/// received from the server carry <see cref="Server"/> as their sender.
/// </remarks>
public readonly struct ConnectionId : IEquatable<ConnectionId>
{
    /// <summary>No connection (0).</summary>
    public static readonly ConnectionId None = default;

    /// <summary>The server, as seen from a client: the sender of every message a client receives (-1).</summary>
    public static readonly ConnectionId Server = new(-1);

    /// <summary>Wraps a raw id. Ids are normally assigned by the server; use this to restore one from a message.</summary>
    public ConnectionId(int value) => Value = value;

    /// <summary>The raw id: positive for clients, 0 for <see cref="None"/>, -1 for <see cref="Server"/>.</summary>
    public int Value { get; }

    /// <summary>Whether this is a client connection (a positive id).</summary>
    public bool IsClient => Value > 0;

    /// <inheritdoc />
    public bool Equals(ConnectionId other) => Value == other.Value;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ConnectionId other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Value;

    /// <inheritdoc />
    public override string ToString() => Value switch
    {
        0 => "None",
        -1 => "Server",
        _ => "#" + Value,
    };

    /// <summary>Whether two ids are equal.</summary>
    public static bool operator ==(ConnectionId left, ConnectionId right) => left.Value == right.Value;

    /// <summary>Whether two ids differ.</summary>
    public static bool operator !=(ConnectionId left, ConnectionId right) => left.Value != right.Value;
}

/// <summary>How a message is delivered. Pick the cheapest guarantee the message needs.</summary>
public enum Delivery : byte
{
    /// <summary>May be dropped, duplicated or arrive out of order. For data that is resent constantly anyway.</summary>
    Unreliable,

    /// <summary>May be dropped, but never duplicated, and older messages arriving late are discarded. For state where only the latest matters.</summary>
    UnreliableSequenced,

    /// <summary>Always arrives, once, in the order sent. For events and commands; the default choice.</summary>
    ReliableOrdered,

    /// <summary>Always arrives, once, in any order. Slightly cheaper than ordered when order doesn't matter.</summary>
    ReliableUnordered,
}

/// <summary>Why a connection ended.</summary>
public enum DisconnectCause : byte
{
    /// <summary>Not disconnected (or never connected).</summary>
    None,

    /// <summary>This side ended it: <see cref="NetClient.Disconnect"/>, <see cref="NetServer.Disconnect"/> or app shutdown.</summary>
    Local,

    /// <summary>The other side ended it: the server kicked this client or shut down, or the client left.</summary>
    Remote,

    /// <summary>The server refused the handshake (game or protocol mismatch, server full). Client only.</summary>
    Rejected,

    /// <summary>Nothing was heard from the other side for <c>DisconnectTimeout</c> seconds.</summary>
    Timeout,

    /// <summary>The server couldn't be reached. Client only.</summary>
    ConnectionFailed,

    /// <summary>The other side sent data this side couldn't read, or the socket failed.</summary>
    Error,
}
