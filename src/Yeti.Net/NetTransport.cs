namespace Yeti.Net;

/// <summary>
/// The packet layer under <see cref="NetServer"/> and <see cref="NetClient"/>: connections, accepting, sending and
/// receiving byte payloads with a <see cref="Delivery"/> guarantee, disconnecting and statistics. Yeti's own protocol
/// (handshake, connect tokens, snapshots, inputs, messages) runs on top of it, so a game can carry it over anything
/// that can deliver datagrams and reliable messages: a relay service, WebSockets, a platform's P2P sockets.
/// </summary>
/// <remarks>
/// <para>
/// <b>Default.</b> Without <see cref="NetServerConfig.Transport"/>/<see cref="NetClientConfig.Transport"/> the engine
/// uses <see cref="UdpTransport"/> (UDP with reliability, fragmentation and MTU discovery). <see cref="LoopbackNetwork"/>
/// gives in-process transports for tests and tools. Supply your own through the config's factory.
/// </para>
/// <para>
/// <b>Threading.</b> The engine calls every member on the game thread: <see cref="Start"/> on the first frame,
/// <see cref="Poll"/> once per frame in <see cref="Phase.First"/>, <see cref="Send"/> from any phase, and
/// <see cref="Flush"/> once per frame at the end of <see cref="Phase.PostUpdate"/>. Report events to the listener given
/// to <see cref="Start"/> from inside <see cref="Poll"/> (or synchronously from inside <see cref="Disconnect"/>,
/// <see cref="Flush"/> or <see cref="Stop"/>), never from another thread.
/// </para>
/// <para>
/// <b>Connecting.</b> A client calls <see cref="TryConnect"/> with the engine's connect request bytes. The server's
/// transport hands those bytes to <see cref="INetTransportListener.OnConnectRequest"/>; the engine validates the
/// handshake and the connect token there and answers with a <see cref="NetConnectResponse"/>. On accept both sides
/// report <see cref="INetTransportListener.OnConnected"/>; on reject the client reports
/// <see cref="INetTransportListener.OnDisconnected"/> with <see cref="DisconnectCause.Rejected"/> and the reason text.
/// </para>
/// <para>
/// <b>Security (D-024).</b> Connect tokens are checked by the engine whatever the transport. Session traffic is
/// protected in one of two ways. A transport whose <see cref="SecuresSessions"/> is true gets the session keys (in
/// <see cref="TryConnect"/> and <see cref="NetConnectResponse.Keys"/>) and must encrypt and authenticate every packet
/// of that session itself, as <see cref="UdpTransport"/> does. Otherwise the engine seals every message it sends
/// (ChaCha20-Poly1305 with a per-message sequence number and replay window, 25 bytes of overhead) and drops any it
/// can't open; the transport's own control traffic (connect, disconnect, acknowledgements) is then only as safe as
/// the transport, which matters little over a relay or TLS that already protects it.
/// </para>
/// </remarks>
public interface INetTransport : IDisposable
{
    /// <summary>Whether the transport is started and can connect, accept and send.</summary>
    bool IsRunning { get; }

    /// <summary>The local port (or the transport's equivalent) it listens on; 0 when not running or not applicable.</summary>
    int LocalPort { get; }

    /// <summary>
    /// Whether this transport encrypts and authenticates the traffic of sessions opened with
    /// <see cref="NetSessionKeys"/> itself. When false, the engine seals each message instead (see the remarks).
    /// </summary>
    bool SecuresSessions { get; }

    /// <summary>How many channels <see cref="Send"/> accepts (at least 1). Ordering holds per channel and delivery.</summary>
    int ChannelCount { get; }

    /// <summary>
    /// Starts the transport. A server listens on <paramref name="port"/> (0 = any free port); a client passes 0.
    /// Returns false if it couldn't start (e.g. the port is in use).
    /// </summary>
    /// <param name="port">The port to listen on.</param>
    /// <param name="listener">Receives this transport's events; keep it until <see cref="Stop"/>.</param>
    bool Start(int port, INetTransportListener listener);

    /// <summary>
    /// Client: starts connecting to a server. Returns false, with a readable <paramref name="error"/>, when the attempt
    /// can't even start (an address that doesn't resolve); otherwise the outcome arrives later as
    /// <see cref="INetTransportListener.OnConnected"/> or <see cref="INetTransportListener.OnDisconnected"/> for
    /// <paramref name="peer"/>.
    /// </summary>
    /// <param name="address">A host name or address, as the game gave it.</param>
    /// <param name="port">The server's port.</param>
    /// <param name="request">The engine's connect request; deliver it unchanged to the server's
    /// <see cref="INetTransportListener.OnConnectRequest"/>.</param>
    /// <param name="keys">The session keys of a connect-token connection, or null for a plain one. Used only when
    /// <see cref="SecuresSessions"/> is true.</param>
    /// <param name="peer">The connection, when the attempt started.</param>
    /// <param name="error">Why it couldn't start, otherwise null.</param>
    bool TryConnect(string address, int port, ReadOnlySpan<byte> request, NetSessionKeys? keys, out TransportPeer peer, out string? error);

    /// <summary>Receives pending traffic and reports it to the listener. Called once per frame.</summary>
    void Poll();

    /// <summary>
    /// Queues <paramref name="data"/> to <paramref name="peer"/>. The data is copied before this returns. The engine has
    /// already checked the sizes (<see cref="GetMaxUnreliableSize"/>, <see cref="NetTransportSettings.MaxReliableMessageBytes"/>).
    /// Sending to a peer that is gone does nothing.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="channel"/> is not below <see cref="ChannelCount"/>.</exception>
    void Send(TransportPeer peer, ReadOnlySpan<byte> data, Delivery delivery, byte channel);

    /// <summary>Sends what <see cref="Send"/> queued and runs timers (keepalive, resends, timeouts). Called once per frame.</summary>
    void Flush();

    /// <summary>
    /// Ends a connection, telling the other side <paramref name="reason"/> when the transport can (it arrives there
    /// as <see cref="DisconnectCause.Remote"/>). Whether this side then reports
    /// <see cref="INetTransportListener.OnDisconnected"/> for it doesn't matter: the engine has already forgotten it.
    /// </summary>
    void Disconnect(TransportPeer peer, string? reason);

    /// <summary>Closes every connection and stops. <see cref="Start"/> may be called again afterwards.</summary>
    void Stop();

    /// <summary>The largest payload one <see cref="Delivery.Unreliable"/> send to <paramref name="peer"/> can carry.</summary>
    int GetMaxUnreliableSize(TransportPeer peer);

    /// <summary>The transport's own round-trip estimate to <paramref name="peer"/>, in seconds; 0 if unknown.</summary>
    double GetRoundTripTime(TransportPeer peer);

    /// <summary>A readable address of <paramref name="peer"/> for logs, e.g. <c>203.0.113.5:51234</c>.</summary>
    string GetRemoteAddress(TransportPeer peer);

    /// <summary>Cumulative traffic counters since <see cref="Start"/>.</summary>
    NetTransportStatistics Statistics { get; }
}

/// <summary>Receives the events of an <see cref="INetTransport"/>. Implemented by the engine.</summary>
public interface INetTransportListener
{
    /// <summary>
    /// Server: a client asks to connect. Return <see cref="NetConnectResponse.Accept"/> or
    /// <see cref="NetConnectResponse.Reject"/>; the transport then accepts (reporting <see cref="OnConnected"/> for
    /// <see cref="NetConnectRequest.Peer"/>) or rejects with the reason. Nothing about the request may be kept by the
    /// transport when it is rejected.
    /// </summary>
    NetConnectResponse OnConnectRequest(NetConnectRequest request);

    /// <summary>A connection is established (server: an accepted client; client: the server accepted).</summary>
    void OnConnected(TransportPeer peer);

    /// <summary>A connection ended or a connection attempt failed.</summary>
    /// <param name="peer">The connection.</param>
    /// <param name="cause">Why: <see cref="DisconnectCause.Remote"/>, <see cref="DisconnectCause.Rejected"/>,
    /// <see cref="DisconnectCause.Timeout"/>, <see cref="DisconnectCause.ConnectionFailed"/> or
    /// <see cref="DisconnectCause.Error"/>.</param>
    /// <param name="reason">The text the other side gave, or empty.</param>
    void OnDisconnected(TransportPeer peer, DisconnectCause cause, string reason);

    /// <summary>A payload arrived. <paramref name="data"/> is valid only during the call.</summary>
    void OnReceive(TransportPeer peer, ReadOnlySpan<byte> data, Delivery delivery, byte channel);
}

/// <summary>One connection inside an <see cref="INetTransport"/>, chosen by the transport. 0 is <see cref="None"/>.</summary>
public readonly struct TransportPeer : IEquatable<TransportPeer>
{
    /// <summary>No connection.</summary>
    public static readonly TransportPeer None = default;

    /// <summary>Wraps a transport's connection id; any value but 0, unique among that transport's live connections.</summary>
    public TransportPeer(int id) => Id = id;

    /// <summary>The transport's id for the connection.</summary>
    public int Id { get; }

    /// <summary>Whether this names a connection (not <see cref="None"/>).</summary>
    public bool IsValid => Id != 0;

    /// <inheritdoc />
    public bool Equals(TransportPeer other) => Id == other.Id;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is TransportPeer other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Id;

    /// <inheritdoc />
    public override string ToString() => "peer " + Id;

    /// <summary>Whether two peers are equal.</summary>
    public static bool operator ==(TransportPeer left, TransportPeer right) => left.Id == right.Id;

    /// <summary>Whether two peers differ.</summary>
    public static bool operator !=(TransportPeer left, TransportPeer right) => left.Id != right.Id;
}

/// <summary>A client's request to connect, as a server transport hands it to <see cref="INetTransportListener.OnConnectRequest"/>.</summary>
public readonly ref struct NetConnectRequest
{
    /// <summary>Creates a request.</summary>
    /// <param name="peer">The id the connection gets if it is accepted.</param>
    /// <param name="remoteAddress">A readable address of the client, for logs and rate limits.</param>
    /// <param name="data">The request bytes the client passed to <see cref="INetTransport.TryConnect"/>.</param>
    public NetConnectRequest(TransportPeer peer, string remoteAddress, ReadOnlySpan<byte> data)
    {
        Peer = peer;
        RemoteAddress = remoteAddress;
        Data = data;
    }

    /// <summary>The id the connection gets if it is accepted.</summary>
    public TransportPeer Peer { get; }

    /// <summary>A readable address of the client.</summary>
    public string RemoteAddress { get; }

    /// <summary>The engine's connect request bytes.</summary>
    public ReadOnlySpan<byte> Data { get; }
}

/// <summary>The engine's answer to a <see cref="NetConnectRequest"/>.</summary>
public readonly struct NetConnectResponse
{
    private NetConnectResponse(bool accepted, string? reason, NetSessionKeys? keys, bool silent)
    {
        Accepted = accepted;
        Reason = reason;
        Keys = keys;
        LeaveNoTrace = silent;
    }

    /// <summary>Accept the connection, with the session keys of a connect token (null for a plain connection).</summary>
    public static NetConnectResponse Accept(NetSessionKeys? keys) => new(true, null, keys, false);

    /// <summary>Reject the connection; the client gets <paramref name="reason"/>.</summary>
    /// <param name="reason">The reason the client sees.</param>
    /// <param name="leaveNoTrace">The transport should keep no per-connection state at all for the rejection (a
    /// server with connect tokens, D-024), even if the reason then arrives less reliably.</param>
    public static NetConnectResponse Reject(string reason, bool leaveNoTrace = false) => new(false, reason, null, leaveNoTrace);

    /// <summary>Whether the connection is accepted.</summary>
    public bool Accepted { get; }

    /// <summary>The rejection reason; null when accepted.</summary>
    public string? Reason { get; }

    /// <summary>The session keys for a connect-token connection the transport secures itself; null otherwise.</summary>
    public NetSessionKeys? Keys { get; }

    /// <summary>For a rejection: keep no per-connection state (see <see cref="Reject"/>).</summary>
    public bool LeaveNoTrace { get; }
}

/// <summary>
/// The two 32-byte ChaCha20-Poly1305 keys of one connect-token session (D-024), derived for one server address. A
/// transport whose <see cref="INetTransport.SecuresSessions"/> is true encrypts what this side sends with its send
/// key and opens what it receives with the other. Never log them.
/// </summary>
/// <remarks>
/// <para>
/// <b>Server salt.</b> The server mixes a random salt of its own into the keys of every session it accepts, so a
/// restarted server never reuses a session's keys. A server transport gets the salted keys, with the salt in
/// <see cref="ServerSalt"/>, and must deliver the salt to the client in the clear before the client's first sealed
/// packet (the built-in UDP transport prefixes it to its sealed packets until the client's first sealed packet
/// verifies). A client transport gets unsalted keys (<see cref="ServerSalt"/> empty), and seals and opens nothing
/// until it has the salt and called <see cref="WithServerSalt"/>.
/// </para>
/// </remarks>
public sealed class NetSessionKeys
{
    private readonly byte[] _clientToServer;
    private readonly byte[] _serverToClient;
    private readonly byte[] _salt;

    internal NetSessionKeys(byte[] clientToServer, byte[] serverToClient, byte[]? salt = null)
    {
        _clientToServer = clientToServer;
        _serverToClient = serverToClient;
        _salt = salt ?? [];
    }

    /// <summary>The number of bytes in a server salt.</summary>
    public const int ServerSaltSize = SessionKeys.SaltSize;

    /// <summary>
    /// The server's salt already mixed into these keys (server side), which the transport must deliver to the client;
    /// empty for a client's unsalted keys.
    /// </summary>
    public ReadOnlySpan<byte> ServerSalt => _salt;

    /// <summary>Client side: the session's real keys, once the server's <paramref name="salt"/> arrived.</summary>
    /// <exception cref="InvalidOperationException">These keys are already salted.</exception>
    /// <exception cref="ArgumentException"><paramref name="salt"/> isn't <see cref="ServerSaltSize"/> bytes.</exception>
    public NetSessionKeys WithServerSalt(ReadOnlySpan<byte> salt)
    {
        if (_salt.Length != 0) throw new InvalidOperationException("These session keys are already salted.");
        return new NetSessionKeys(
            SessionKeys.Salt(_clientToServer, SessionKeys.ClientToServer, salt),
            SessionKeys.Salt(_serverToClient, SessionKeys.ServerToClient, salt),
            salt.ToArray());
    }

    internal byte[] SaltArray => _salt;

    /// <summary>The key of traffic from the client to the server.</summary>
    public ReadOnlySpan<byte> ClientToServer => _clientToServer;

    /// <summary>The key of traffic from the server to the client.</summary>
    public ReadOnlySpan<byte> ServerToClient => _serverToClient;

    internal byte[] ClientToServerArray => _clientToServer;
    internal byte[] ServerToClientArray => _serverToClient;

    /// <inheritdoc />
    public override string ToString() => "NetSessionKeys(redacted)";
}

/// <summary>
/// What the engine tells a transport it creates through <see cref="NetServerConfig.Transport"/> or
/// <see cref="NetClientConfig.Transport"/>: its role and the endpoint's settings.
/// </summary>
public sealed record NetTransportSettings
{
    /// <summary>True for a server's transport, false for a client's.</summary>
    public bool IsServer { get; init; }

    /// <summary>
    /// Server: whether clients connect with connect tokens (<see cref="NetSecurity.Tokens"/>). A transport that secures
    /// sessions itself then admits only a token-carrying connect request from an address without a session, and only
    /// sealed traffic after it.
    /// </summary>
    public bool RequiresTokens { get; init; }

    /// <summary>
    /// Server: the per-address connect request limit (<see cref="NetServerConfig.ConnectRateLimit"/>; null = none). A
    /// transport that secures sessions itself applies it before any other work on a connect request; for other
    /// transports the engine applies it in <see cref="INetTransportListener.OnConnectRequest"/>.
    /// </summary>
    public NetConnectRateLimit? ConnectRateLimit { get; init; } = NetConnectRateLimit.Default;

    /// <summary>Seconds without traffic before a connection times out.</summary>
    public double DisconnectTimeout { get; init; } = 5;

    /// <summary>The largest reliable message, in bytes, the engine sends or accepts; bound reassembly buffers by it.</summary>
    public int MaxReliableMessageBytes { get; init; } = NetLimits.DefaultMaxReliableMessageBytes;

    /// <summary>Debugging: milliseconds of extra delay on received traffic (0 = off). The built-in transports honor it.</summary>
    public int SimulateLatencyMs { get; init; }

    /// <summary>Debugging: the chance (0–1) that a received packet is dropped. The built-in transports honor it.</summary>
    public double SimulatePacketLoss { get; init; }

    /// <summary>The endpoint's monotonic clock in seconds, for timers and simulated latency.</summary>
    public Func<double> Clock { get; init; } = static () => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
}

/// <summary>Cumulative traffic counters of a transport.</summary>
public readonly record struct NetTransportStatistics(long BytesReceived, long BytesSent, long PacketsReceived, long PacketsSent);
