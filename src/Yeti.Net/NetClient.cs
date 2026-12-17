using System.Net;
using LiteNetLib;
using Microsoft.Extensions.Logging;

namespace Yeti.Net;

/// <summary>The connection state of a <see cref="NetClient"/>.</summary>
public enum NetClientState : byte
{
    /// <summary>Not connected. <see cref="NetClient.DisconnectReason"/> says why, after a connection ended.</summary>
    Disconnected,

    /// <summary>Connecting: waiting for the server to accept the handshake.</summary>
    Connecting,

    /// <summary>Connected, with a <see cref="NetClient.ConnectionId"/> assigned by the server.</summary>
    Connected,
}

/// <summary>
/// The client side of the network: one connection to a server. A resource added by <see cref="NetClientPlugin"/>;
/// also available as <see cref="NetEndpoint"/>.
/// </summary>
/// <remarks>
/// <para>
/// The client connects on the first frame if <see cref="NetClientConfig.Address"/> is set, or when
/// <see cref="Connect(string, int)"/> is called. <see cref="State"/> becomes <see cref="NetClientState.Connected"/> once the
/// server accepted the handshake and assigned a <see cref="ConnectionId"/>; <see cref="NetEvents.Connected"/>
/// reports it that frame. When the connection ends or fails, <see cref="NetEvents.Disconnected"/> reports it and
/// <see cref="DisconnectCause"/>/<see cref="DisconnectReason"/> say why (e.g. the server's rejection message).
/// See <see cref="NetEndpoint"/> for when messages are received and sent.
/// </para>
/// <para>
/// <b>Secure servers.</b> A server with <see cref="NetSecurity.Tokens"/> only admits clients that connect with
/// <see cref="Connect(ConnectToken)"/>, using a connect token from the game's login service; the session is then
/// encrypted and authenticated. <see cref="Connect(string, int)"/> (and <see cref="NetClientConfig.Address"/>) is for
/// servers without security (<see cref="NetSecurity.None"/>): a secure server rejects it with a clear reason.
/// </para>
/// <para>
/// <b>Server tick.</b> The client pings the server several times a second and estimates the server's current
/// tick in <see cref="ServerTick"/>. The estimate is smooth: it advances at the local clock's rate, nudged by at
/// most 5% toward new measurements, and only snaps on the first measurement or after a large disruption.
/// </para>
/// <para>
/// <b>Replication.</b> Snapshot parts received in <see cref="Phase.First"/> are applied in
/// <see cref="Phase.PreUpdate"/> (<see cref="SystemOrder.Engine"/>): the client creates, updates and deletes mirror
/// entities (with <see cref="NetId"/>, the replicated components, <see cref="NetOwner"/> and the parent link; never
/// touching other components, so the game can add visuals). Replicated <c>Transform2D</c>/<c>Transform3D</c> are
/// then interpolated at <see cref="RenderTick"/> (lerp, shortest-path angle, slerp), extrapolated for up to
/// <see cref="NetClientConfig.MaxExtrapolation"/> when snapshots are late, and snapped across jumps longer than
/// <see cref="NetClientConfig.SnapDistance"/>. The transform and its <c>PreviousTransform2D/3D</c> are both set,
/// like <c>Teleport</c>, so <c>RenderMatrix</c> shows exactly the interpolated value. On disconnect all mirrors are
/// deleted.
/// </para>
/// <para>
/// <b>Prediction.</b> Mirrors tagged <see cref="Predicted"/> (e.g. the player's own, with
/// <see cref="NetClientConfig.PredictOwned"/>) aren't interpolated: the client simulates them every fixed tick with the
/// systems added through <see cref="NetEndpoint.AddPredictedSystem"/> and its own input commands, records the result,
/// and reconciles with the server's state as snapshots arrive (see <see cref="Predicted"/>).
/// </para>
/// </remarks>
public sealed class NetClient : NetEndpoint
{
    private const double FastPingInterval = 0.05;
    private const double PingInterval = 0.2;
    private const int FastPings = 10;

    private readonly NetClientConfig _config;
    private readonly TickEstimator _tick;
    private readonly ClientTransport _net;
    private LiteNetPeer? _peer;
    private (string Address, int Port)? _pendingConnect;
    private bool _started;
    private double _nextPingAt;
    private int _pingsSent;
    private double _lastPongServerTime = -1;
    private double _lastPongReceivedAt;
    private readonly ClientReplicator _replicator;
    private readonly List<GameSystem> _predictedSystems = new();
    private uint _lastAckSent;
    private double _renderLag = -1;
    private double _lastRenderClock;
    private ConnectToken? _token;
    private int _tokenServer;
    private bool _tokenAccepted; // a server accepted this token: never fall back to another one
    private bool _socketAccepted; // a server accepted a connection from this socket (it may still hold a session for it)
    private readonly Dictionary<UInt128, long> _usedTokens = new(); // header nonce -> expiry (Unix seconds)

    internal NetClient(App app, NetClientConfig config)
        : base(app, app.CreateLogger<NetClient>())
    {
        _config = config;
        Validate();
        _net = new ClientTransport(this);
        _tick = new TickEstimator(FixedHz);
        app.Resources.TryGet<Yeti.Assets.AssetServer>(out var assets);
        _replicator = new ClientReplicator(this, app.World, assets, config, _predictedSystems);
        if (!string.IsNullOrEmpty(config.Address))
            Connect(config.Address, config.Port);
    }

    /// <inheritdoc />
    public override bool IsServer => false;

    /// <summary>The connection state.</summary>
    public NetClientState State { get; private set; }

    /// <summary>The id the server assigned to this client; <see cref="ConnectionId.None"/> unless connected.</summary>
    public ConnectionId ConnectionId { get; private set; }

    /// <summary>
    /// The smoothed round-trip time to the server in seconds, measured with the engine's ping messages; 0 when not
    /// connected.
    /// </summary>
    public double Rtt => State == NetClientState.Disconnected ? 0
        : _tick.Rtt > 0 ? _tick.Rtt
        : (_peer?.RoundTripTime ?? 0) / 1000.0;

    /// <summary>Why the last connection ended; <see cref="DisconnectCause.None"/> while connecting or connected.</summary>
    public DisconnectCause DisconnectCause { get; private set; }

    /// <summary>
    /// A readable reason for the last disconnect, e.g. "Protocol version mismatch: server 3, client 2. Update the
    /// client." Null while connecting or connected, or if never connected.
    /// </summary>
    public string? DisconnectReason { get; private set; }

    /// <summary>
    /// The estimated tick the server is simulating right now (its <see cref="Time.FixedTick"/> plus the fraction
    /// towards the next tick), corrected for half the round trip. Updated once per frame in <see cref="Phase.First"/>.
    /// 0 until <see cref="IsServerTickSynced"/>.
    /// </summary>
    public double ServerTick { get; private set; }

    /// <summary>
    /// The server tick replicated transforms are shown at this frame:
    /// <c>ServerTick − (Rtt / 2 + InterpolationDelay) × FixedHz</c>. Rtt / 2 is how old the server's state is when
    /// it arrives, so <see cref="NetClientConfig.InterpolationDelay"/> is a buffer on top of the network latency
    /// (covering the snapshot interval and a lost snapshot), and the client interpolates between received states
    /// instead of extrapolating whatever the latency. Updated once per frame in <see cref="Phase.PreUpdate"/>.
    /// </summary>
    public double RenderTick { get; private set; }

    /// <summary>
    /// The newest of this client's input ticks (its <see cref="Time.FixedTick"/> when the command was sent) that the
    /// server had applied in the latest snapshot; 0 before the first. <c>Time.FixedTick − AcknowledgedInputTick</c> is
    /// how many ticks prediction runs ahead of the server.
    /// </summary>
    public long AcknowledgedInputTick => _replicator.AckedInputTick;

    /// <summary>Whether <see cref="ServerTick"/> has an estimate (the first pong arrived on this connection).</summary>
    public bool IsServerTickSynced => _tick.Synced;

    /// <summary>
    /// The mirror entity of the replicated server entity <paramref name="netId"/>, if this client has it.
    /// </summary>
    public bool TryGetEntity(NetId netId, out Entity entity) => _replicator.TryGetEntity(netId.Value, out entity);

    /// <summary>Whether <paramref name="entity"/> is a mirror owned by this client (it has <see cref="LocallyOwned"/>).</summary>
    public bool IsOwned(Entity entity) => entity.IsAlive && entity.HasTag<LocallyOwned>();

    /// <summary>
    /// Starts connecting to a server. The attempt begins in the next <see cref="Phase.First"/>; the outcome arrives
    /// in <see cref="NetEvents"/>. Unreachable servers fail with <see cref="DisconnectCause.ConnectionFailed"/> after
    /// a few seconds.
    /// </summary>
    /// <exception cref="InvalidOperationException">Already connected or connecting; call <see cref="Disconnect"/> first.</exception>
    /// <exception cref="ArgumentException">The address is empty or the port is out of range.</exception>
    public void Connect(string address, int port)
    {
        if (State != NetClientState.Disconnected)
            throw new InvalidOperationException($"NetClient is already {State}. Call Disconnect() first.");
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "Port must be 1–65535.");
        _token = null;
        StartConnecting(address, port);
    }

    /// <summary>
    /// Starts connecting with a connect token from the game's login service (D-024): tries the token's servers in
    /// order until one accepts, and encrypts the session with the token's keys. The outcome arrives in
    /// <see cref="NetEvents"/>; if every server fails, the last failure is reported. A server that rejects the token
    /// says only "Invalid or expired connect token." (its log has the precise reason).
    /// </summary>
    /// <remarks>
    /// Tokens are single-use and expire within about a minute: fetch a new one for every connection. Once a server has
    /// accepted the token, the client neither falls back to the token's other servers nor connects with it again.
    /// Each server's session uses keys derived for that server's address (<c>HKDF-SHA256</c>), never the token's own.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Already connected or connecting (call <see cref="Disconnect"/>
    /// first), or this client already connected with this token.</exception>
    /// <exception cref="ArgumentException">The token was issued for another game id or protocol version, or has an unusable address.</exception>
    /// <exception cref="PlatformNotSupportedException">This OS has no ChaCha20-Poly1305.</exception>
    public void Connect(ConnectToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (State != NetClientState.Disconnected)
            throw new InvalidOperationException($"NetClient is already {State}. Call Disconnect() first.");
        if (token.GameHash != TokenCrypto.GameHash(_config.GameId, _config.ProtocolVersion))
            throw new ArgumentException($"This token was issued for another game id or protocol version (this client is '{_config.GameId}', protocol {_config.ProtocolVersion}).", nameof(token));
        Crypto.EnsureSupported();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        PurgeUsedTokens(now);
        if (_usedTokens.ContainsKey(TokenKey(token)))
            throw new InvalidOperationException("This connect token was already used for a connection; get a new one from the login service.");
        if (!NetAddress.TryParse(token.ServerAddresses[0], out var host, out var port))
            throw new ArgumentException($"The token's server address '{token.ServerAddresses[0]}' isn't host:port.", nameof(token));
        _token = token;
        _tokenServer = 0;
        _tokenAccepted = false;
        StartConnecting(host, port);
    }

    private static UInt128 TokenKey(ConnectToken token)
    {
        Span<byte> b = stackalloc byte[16];
        b.Clear();
        token.Nonce.CopyTo(b);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(b);
    }

    private void PurgeUsedTokens(long now)
    {
        if (_usedTokens.Count == 0) return;
        List<UInt128>? expired = null;
        foreach (var (key, expires) in _usedTokens)
            if (expires < now) (expired ??= []).Add(key);
        if (expired != null)
            foreach (var key in expired) _usedTokens.Remove(key);
    }

    private void StartConnecting(string address, int port)
    {
        _pendingConnect = (address, port);
        State = NetClientState.Connecting;
        ConnectionId = ConnectionId.None;
        DisconnectCause = DisconnectCause.None;
        DisconnectReason = null;
    }

    /// <summary>
    /// Disconnects politely: the server is told at once instead of waiting for a timeout. <see cref="State"/> becomes
    /// <see cref="NetClientState.Disconnected"/> immediately, and the next frame's <see cref="NetEvents.Disconnected"/>
    /// reports it with <see cref="DisconnectCause.Local"/>. Does nothing when already disconnected.
    /// </summary>
    public void Disconnect()
    {
        if (State == NetClientState.Disconnected) return;
        // Detach first: LiteNetLib reports the disconnect synchronously, and that callback must see an old peer.
        var peer = _peer;
        EndConnection(DisconnectCause.Local, DefaultReason(DisconnectCause.Local, server: false), deferEvent: true);
        if (peer != null)
            _net.Manager?.DisconnectPeer(peer);
    }

    /// <summary>
    /// Queues a message to the server; it goes out at the end of the frame (see <see cref="NetEndpoint"/>).
    /// Returns false, sending nothing, unless <see cref="State"/> is <see cref="NetClientState.Connected"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> isn't registered, or the message is too
    /// large: more than one packet (about 1.2 KB) for an unreliable delivery, more than
    /// <see cref="NetClientConfig.MaxReliableMessageBytes"/> (default 64 KiB) for a reliable one.</exception>
    public bool Send<T>(in T message, Delivery delivery) where T : struct
    {
        if (State != NetClientState.Connected || _peer == null) return false;
        Serialize(in message);
        _net.Send(_peer, SendBuffer, delivery);
        return true;
    }

    private void Validate()
    {
        if (_config.Port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(_config.Port), "Port must be 0–65535.");
        if (!(_config.DisconnectTimeout > 0)) throw new ArgumentOutOfRangeException(nameof(_config.DisconnectTimeout), "DisconnectTimeout must be positive.");
        if (!(_config.InterpolationDelay >= 0)) throw new ArgumentOutOfRangeException(nameof(_config.InterpolationDelay));
        if (!(_config.MaxExtrapolation >= 0)) throw new ArgumentOutOfRangeException(nameof(_config.MaxExtrapolation));
        if (!(_config.SnapDistance >= 0)) throw new ArgumentOutOfRangeException(nameof(_config.SnapDistance));
        if (_config.InputRedundancy is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(_config.InputRedundancy), "Must be 1–16.");
        NetLimits.ValidateReliableBytes(_config.MaxReliableMessageBytes, nameof(_config.MaxReliableMessageBytes));
        if (_config.SimulateLatencyMs < 0) throw new ArgumentOutOfRangeException(nameof(_config.SimulateLatencyMs));
        if (_config.SimulatePacketLoss is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(_config.SimulatePacketLoss), "Must be 0–1.");
        if (!(_config.PredictionTolerance >= 0) || !float.IsFinite(_config.PredictionTolerance)) throw new ArgumentOutOfRangeException(nameof(_config.PredictionTolerance));
        if (_config.PredictionHistory is < 16 or > 4096) throw new ArgumentOutOfRangeException(nameof(_config.PredictionHistory), "Must be 16–4096.");
        if (!(_config.PredictionSmoothing >= 0) || !double.IsFinite(_config.PredictionSmoothing)) throw new ArgumentOutOfRangeException(nameof(_config.PredictionSmoothing));
        Wire.ValidateGameId(_config.GameId, nameof(_config.GameId));
    }

    internal override void Poll()
    {
        BeginFrame();
        if (!_started)
        {
            _started = true;
            Registry.Locked = true;
            if (!_net.Start(0))
                throw new InvalidOperationException("NetClient couldn't open a UDP socket.");
            if (_config.SimulateLatencyMs > 0 || _config.SimulatePacketLoss > 0)
                Log.LogWarning("Simulating {Latency} ms latency and {Loss:P0} packet loss", _config.SimulateLatencyMs, _config.SimulatePacketLoss);
        }
        if (_pendingConnect is { } target)
        {
            _pendingConnect = null;
            BeginConnect(target.Address, target.Port);
        }
        _net.Receive();
        if (_tick.HasSamples)
            ServerTick = _tick.Update(Now);
    }

    internal override void Flush()
    {
        if (_net.Manager == null) return;
        var now = Now;
        if (_peer is { ConnectionState: ConnectionState.Connected } && now >= _nextPingAt)
        {
            var w = BeginEngineMessage(Wire.Ping);
            w.Write(now);
            w.Write(_lastPongServerTime);
            w.Write(_lastPongServerTime >= 0 ? now - _lastPongReceivedAt : 0.0);
            _net.Send(_peer, SendBuffer, Delivery.Unreliable);
            _pingsSent++;
            _nextPingAt = now + (_pingsSent < FastPings ? FastPingInterval : PingInterval);
        }
        if (State == NetClientState.Connected && _peer != null && _replicator.NewestComplete != _lastAckSent)
        {
            _lastAckSent = _replicator.NewestComplete;
            var w = BeginEngineMessage(Wire.Ack);
            w.Write(_lastAckSent);
            _net.Send(_peer, SendBuffer, Delivery.Unreliable);
        }
        _net.Flush();

        SnapshotCount = _replicator.SnapshotsCompleted;
        SnapshotByteTotal = _replicator.SnapshotBytes;
        ExtrapolatedTotal = _replicator.ExtrapolatedFrames;
        CorrectionTotal = _replicator.PredictionCorrections;
        Stats.LastSnapshotBytes = _replicator.LastSnapshotBytes;
        _net.GetTraffic(out var bytesIn, out var bytesOut, out var packetsIn, out var packetsOut);
        UpdateStats(bytesIn, bytesOut, packetsIn, packetsOut, _replicator.MirrorCount);
    }

    /// <summary>
    /// PreUpdate, first: applies the snapshot parts received this frame, then writes interpolated transforms for
    /// render tick <c>ServerTick - InterpolationDelay</c>.
    /// </summary>
    internal void ApplySnapshots()
    {
        try
        {
            _replicator.Apply();
        }
        catch (InvalidDataException e)
        {
            Log.LogWarning("Dropped a malformed snapshot: {Error}", e.Message);
        }
        if (State == NetClientState.Connected)
            _replicator.Reconcile((uint)App.Time.FixedTick, (float)App.Time.FixedDelta, _config.PredictionTolerance,
                _config.SnapDistance, _config.PredictionSmoothing > 0);
        if (!_tick.Synced) return;
        // The lag behind ServerTick follows Rtt, slewed like ServerTick itself (at most 5% of real time) so render
        // time never jumps or runs backwards while the RTT estimate settles or drifts.
        var now = Now;
        var target = (Rtt * 0.5 + _config.InterpolationDelay) * FixedHz;
        if (_renderLag < 0)
        {
            _renderLag = target;
            RenderTick = ServerTick - _renderLag;
        }
        else
        {
            var maxStep = 0.05 * Math.Max(now - _lastRenderClock, 0) * FixedHz;
            _renderLag += Math.Clamp(target - _renderLag, -maxStep, maxStep);
            // ServerTick may hold still (after a server stall) while the lag grows: never render backwards.
            RenderTick = Math.Max(RenderTick, ServerTick - _renderLag);
        }
        _lastRenderClock = now;
        _replicator.Interpolate(RenderTick, _config.MaxExtrapolation * FixedHz, _config.SnapDistance);
    }

    /// <summary>FixedUpdate, last: stamps and sends this tick's input commands and records the predicted state.</summary>
    internal void SendInputs()
    {
        if (State != NetClientState.Connected || _peer == null) return;
        var tick = (uint)App.Time.FixedTick;
        foreach (var t in InputTypes)
        {
            SendBuffer.Reset();
            t.WritePacket(tick, SendBuffer, _config.InputRedundancy);
            _net.Send(_peer, SendBuffer, Delivery.Unreliable);
        }
        _replicator.SavePredicted(tick);
    }

    /// <summary>PostUpdate, after transform propagation: fades prediction corrections out of <c>RenderMatrix</c>.</summary>
    internal void SmoothCorrections() => _replicator.SmoothCorrections((float)App.Time.Delta, _config.PredictionSmoothing);

    private protected override int InputHistoryTicks => _config.PredictionHistory;

    private protected override void OnPredictedSystemAdded(GameSystem system)
    {
        system.RequireTag<Predicted>();
        // Replays run in fixed-update order: by order, then insertion (the phase's own stable sort).
        var at = _predictedSystems.Count;
        while (at > 0 && _predictedSystems[at - 1].Order > system.Order) at--;
        _predictedSystems.Insert(at, system);
    }

    internal override void Shutdown()
    {
        if (_net.Manager == null) return;
        if (_peer != null)
        {
            var peer = _peer;
            _peer = null;
            _net.Manager.DisconnectPeer(peer);
            _net.Flush();
        }
        _net.Manager.Stop();
        _net.Secure?.Clear();
        State = NetClientState.Disconnected;
    }

    private void BeginConnect(string address, int port)
    {
        _tick.Reset();
        _pingsSent = 0;
        _lastPongServerTime = -1;
        ServerTick = 0;

        IPEndPoint endPoint;
        try
        {
            endPoint = NetUtils.MakeEndPoint(address, port);
        }
        catch (Exception e) when (e is ArgumentException or System.Net.Sockets.SocketException)
        {
            if (TryNextTokenServer($"couldn't resolve '{address}'")) return;
            EndConnection(DisconnectCause.ConnectionFailed, $"Couldn't resolve '{address}'.", deferEvent: false);
            return;
        }

        // A token connection needs the secure layer; a plain one runs without (no per-packet copy). Switching
        // reopens the socket. So does a token connection from a socket a server accepted before: that server keeps
        // the old session for a while and ignores plain connect requests from its endpoint.
        if (_net.UseSecureLayer != (_token != null) || (_token != null && _socketAccepted))
        {
            _net.Manager!.Stop();
            _net.UseSecureLayer = _token != null;
            _socketAccepted = false;
            if (!_net.Start(0)) throw new InvalidOperationException("NetClient couldn't open a UDP socket.");
        }
        // A new connection starts a new session: forget the previous one's keys (its disconnect is long sent).
        _net.Secure?.Clear();
        if (_token != null)
        {
            // Keys derived for this server's address: a token another server accepted too never reuses a nonce.
            var canonical = SessionKeys.Canonical(_token.ServerAddresses[_tokenServer]);
            _net.Secure!.SetSession(endPoint,
                SessionKeys.Derive(_token.ClientToServerKey, SessionKeys.ClientToServer, canonical),
                SessionKeys.Derive(_token.ServerToClientKey, SessionKeys.ServerToClient, canonical));
        }
        var handshake = new Handshake(_config.GameId, _config.ProtocolVersion, FixedHz, ProtocolHash(), ProtocolCount);
        handshake.Write(SendBuffer, _token, _tokenServer);
        _peer = _net.Manager!.Connect(endPoint, SendBuffer.Span);
        if (_peer == null)
        {
            EndConnection(DisconnectCause.ConnectionFailed, $"Couldn't start a connection to {endPoint}.", deferEvent: false);
            return;
        }
        Log.LogInformation("Connecting to {EndPoint}", endPoint);
    }

    private void EndConnection(DisconnectCause cause, string reason, bool deferEvent)
    {
        var e = new NetDisconnectedEvent(ConnectionId, cause, reason);
        if (deferEvent) DeferDisconnectEvent(e);
        else Events.DisconnectedBuffer.Add(e);
        State = NetClientState.Disconnected;
        DisconnectCause = cause;
        DisconnectReason = reason;
        ConnectionId = ConnectionId.None;
        _peer = null;
        _pendingConnect = null;
        _replicator.Reset();
        _lastAckSent = 0;
        _renderLag = -1;
        Log.LogInformation("Disconnected: {Cause} ({Reason})", cause, reason);
    }

    private void OnConnectionRequest(LiteConnectionRequest request) => request.RejectForce();

    private void OnPeerConnected(LiteNetPeer peer)
    {
        if (peer != _peer) return;
        _socketAccepted = true;
        if (_token != null)
        {
            // Accepted: the token is spent, and no other server may get it from this client.
            _tokenAccepted = true;
            _usedTokens[TokenKey(_token)] = _token.ExpiresAt.ToUnixTimeSeconds();
        }
        _nextPingAt = 0; // ping right away so the tick estimate is ready soon after the welcome
    }

    private void OnPeerDisconnected(LiteNetPeer peer, DisconnectInfo info)
    {
        if (peer != _peer) return; // an older connection we already left
        var cause = Transport.MapCause(info.Reason);
        if (cause == DisconnectCause.Error && ConnectionId == ConnectionId.None)
            cause = DisconnectCause.ConnectionFailed;
        var reason = Transport.DecodeReason(info);
        if (reason.Length == 0) reason = DefaultReason(cause, server: false);
        if (ConnectionId == ConnectionId.None && TryNextTokenServer(reason)) return;
        EndConnection(cause, reason, deferEvent: false);
    }

    /// <summary>With a token, moves on to its next server after a failed attempt; false when none is left.</summary>
    private bool TryNextTokenServer(string failure)
    {
        if (_token == null || _tokenAccepted || _tokenServer + 1 >= _token.ServerAddresses.Count) return false;
        var failed = _token.ServerAddresses[_tokenServer++];
        var next = _token.ServerAddresses[_tokenServer];
        if (!NetAddress.TryParse(next, out var host, out var port)) return TryNextTokenServer($"bad address '{next}'");
        Log.LogInformation("Couldn't connect to {Failed} ({Reason}); trying {Next}", failed, failure, next);
        _peer = null;
        _pendingConnect = (host, port);
        return true;
    }

    private void HandlePacket(LiteNetPeer peer, ReadOnlySpan<byte> data)
    {
        if (peer != _peer) return;
        try
        {
            var r = new NetReader(data);
            var id = r.ReadUInt16();
            switch (id)
            {
                case Wire.Welcome:
                    ConnectionId = new ConnectionId(r.ReadInt32());
                    State = NetClientState.Connected;
                    Events.ConnectedBuffer.Add(new NetConnectedEvent(ConnectionId));
                    _replicator.RefreshOwnership();
                    Log.LogInformation("Connected as client {Id}", ConnectionId);
                    break;
                case Wire.Pong:
                {
                    var clientTime = r.ReadDouble();
                    var serverHold = r.ReadDouble();
                    var serverTick = r.ReadDouble();
                    var serverTime = r.ReadDouble();
                    var now = Now;
                    _tick.AddSample(now, serverTick, now - clientTime - serverHold);
                    _lastPongServerTime = serverTime;
                    _lastPongReceivedAt = now;
                    break;
                }
                case Wire.Snapshot:
                    _replicator.Enqueue(data);
                    break;
                default:
                    if (!ReceiveUserMessage(id, ConnectionId.Server, ref r))
                        throw new InvalidDataException($"Unknown message id {id}.");
                    break;
            }
        }
        catch (InvalidDataException e)
        {
            // The server is trusted; a bad packet means mismatched builds. Drop it and say so.
            Log.LogWarning("Dropped a malformed message from the server: {Error}", e.Message);
        }
    }

    /// <summary>Routes LiteNetLib callbacks to the client's private handlers.</summary>
    private sealed class ClientTransport(NetClient client)
        : Transport(() => client.Now, client._config.DisconnectTimeout, client._config.SimulateLatencyMs, client._config.SimulatePacketLoss,
            client._config.MaxReliableMessageBytes)
    {
        /// <summary>Whether the socket is (re)opened with the secure layer: for token connections only.</summary>
        public bool UseSecureLayer;

        protected override LiteNetLib.Layers.PacketLayerBase? CreateLayer(double packetLoss) =>
            UseSecureLayer ? new SecureLayer(isServer: false, packetLoss) : base.CreateLayer(packetLoss);

        protected override void HandlePacket(LiteNetPeer peer, ReadOnlySpan<byte> data) => client.HandlePacket(peer, data);

        public override void OnConnectionRequest(LiteConnectionRequest request) => client.OnConnectionRequest(request);

        public override void OnPeerConnected(LiteNetPeer peer) => client.OnPeerConnected(peer);

        public override void OnPeerDisconnected(LiteNetPeer peer, DisconnectInfo disconnectInfo) => client.OnPeerDisconnected(peer, disconnectInfo);
    }
}
