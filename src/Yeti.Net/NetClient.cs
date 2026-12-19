using System.Diagnostics.CodeAnalysis;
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
/// and reconciles with the server's state as snapshots arrive (see <see cref="Predicted"/>). A correction replays the
/// recorded ticks within the frame (in <see cref="Phase.PreUpdate"/>); during it <see cref="NetEndpoint.IsReplaying"/>
/// is true and <see cref="NetEndpoint.ReplayTick"/> names the tick being re-simulated, so predicted systems can skip
/// sounds, particles and other side effects they already produced.
/// </para>
/// </remarks>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The handshake is disposed when the connection ends or the client stops (the app shutdown path).")]
public sealed class NetClient : NetEndpoint
{
    private const double FastPingInterval = 0.05;
    private const double PingInterval = 0.2;
    private const int FastPings = 10;

    private readonly NetClientConfig _config;
    private readonly TickEstimator _tick;
    private readonly INetTransport _net;
    private readonly Listener _listener;
    private TransportPeer _peer;
    private bool _transportConnected; // the transport reported _peer connected
    private MessageSeal? _seal; // engine-sealed token session over a transport that doesn't secure sessions
    private (string Address, int Port)? _pendingConnect;
    private bool _started;
    private double _nextPingAt;
    private int _pingsSent;
    private double _lastPongServerTime = -1;
    private double _lastPongReceivedAt;
    private double _connectStartedAt;
    private SaltHandshake? _handshake; // engine-sealed token session: until a sealed message opens under a server salt
    private readonly List<byte[]> _laterEarly = new();
    private readonly ClientReplicator _replicator;
    private readonly List<GameSystem> _predictedSystems = new();
    private uint _lastAckSent;
    private double _renderLag = -1;
    private double _lastRenderClock;
    private ConnectToken? _token;
    private int _tokenServer;
    private bool _tokenAccepted; // a server accepted this token: never fall back to another one
    private readonly Dictionary<UInt128, long> _usedTokens = new(); // header nonce -> expiry (Unix seconds)

    internal NetClient(App app, NetClientConfig config)
        : base(app, app.CreateLogger<NetClient>())
    {
        _config = config;
        Validate();
        _listener = new Listener(this);
        _net = CreateTransport(config.Transport, new NetTransportSettings
        {
            IsServer = false,
            DisconnectTimeout = config.DisconnectTimeout,
            MaxReliableMessageBytes = config.MaxReliableMessageBytes,
            SimulateLatencyMs = config.SimulateLatencyMs,
            SimulatePacketLoss = config.SimulatePacketLoss,
        });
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
        : _peer.IsValid ? _net.GetRoundTripTime(_peer) : 0;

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
        if (peer.IsValid)
            _net.Disconnect(peer, null);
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
        if (State != NetClientState.Connected || !_peer.IsValid) return false;
        Serialize(in message);
        SendPacket(_net, _peer, _seal, SendBuffer.Span, delivery, _config.MaxReliableMessageBytes);
        return true;
    }

    private void Validate()
    {
        if (_config.Port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(_config.Port), "Port must be 0–65535.");
        if (!(_config.DisconnectTimeout > 0)) throw new ArgumentOutOfRangeException(nameof(_config.DisconnectTimeout), "DisconnectTimeout must be positive.");
        if (!(_config.ConnectTimeout > 0)) throw new ArgumentOutOfRangeException(nameof(_config.ConnectTimeout), "ConnectTimeout must be positive (PositiveInfinity to wait forever).");
        if (_config.EarlySealedMessages < 0) throw new ArgumentOutOfRangeException(nameof(_config.EarlySealedMessages), "Must be at least 0.");
        if (_config.EarlySealedBytes < 0) throw new ArgumentOutOfRangeException(nameof(_config.EarlySealedBytes), "Must be at least 0.");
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
            if (!_net.Start(0, _listener))
                throw new InvalidOperationException("NetClient couldn't open a UDP socket.");
            if (_config.SimulateLatencyMs > 0 || _config.SimulatePacketLoss > 0)
                Log.LogWarning("Simulating {Latency} ms latency and {Loss:P0} packet loss", _config.SimulateLatencyMs, _config.SimulatePacketLoss);
        }
        if (_pendingConnect is { } target)
        {
            _pendingConnect = null;
            BeginConnect(target.Address, target.Port);
        }
        _net.Poll();
        CheckConnectTimeout();
        if (_tick.HasSamples)
            ServerTick = _tick.Update(Now);
    }

    /// <summary>Gives up on an attempt that hasn't been welcomed within <see cref="NetClientConfig.ConnectTimeout"/>.</summary>
    private void CheckConnectTimeout()
    {
        if (State != NetClientState.Connecting || !_peer.IsValid || !(Now - _connectStartedAt >= _config.ConnectTimeout)) return;
        var peer = _peer;
        var reason = $"Timed out after {_config.ConnectTimeout:0.#} s waiting for the server to accept the connection.";
        Log.LogWarning("{Reason}", reason);
        if (TryNextTokenServer(reason))
        {
            _net.Disconnect(peer, null);
            return;
        }
        // Detach first, as Disconnect does: the transport may report the disconnect synchronously.
        EndConnection(DisconnectCause.Timeout, reason, deferEvent: false);
        _net.Disconnect(peer, null);
    }

    internal override void Flush()
    {
        if (!_started) return;
        var now = Now;
        if (_transportConnected && _peer.IsValid && _handshake == null && now >= _nextPingAt)
        {
            var w = BeginEngineMessage(Wire.Ping);
            w.Write(now);
            w.Write(_lastPongServerTime);
            w.Write(_lastPongServerTime >= 0 ? now - _lastPongReceivedAt : 0.0);
            SendPacket(_net, _peer, _seal, SendBuffer.Span, Delivery.Unreliable, _config.MaxReliableMessageBytes);
            _pingsSent++;
            _nextPingAt = now + (_pingsSent < FastPings ? FastPingInterval : PingInterval);
        }
        if (State == NetClientState.Connected && _peer.IsValid && _replicator.NewestComplete != _lastAckSent)
        {
            _lastAckSent = _replicator.NewestComplete;
            var w = BeginEngineMessage(Wire.Ack);
            w.Write(_lastAckSent);
            SendPacket(_net, _peer, _seal, SendBuffer.Span, Delivery.Unreliable, _config.MaxReliableMessageBytes);
        }
        _net.Flush();

        SnapshotCount = _replicator.SnapshotsCompleted;
        SnapshotByteTotal = _replicator.SnapshotBytes;
        ExtrapolatedTotal = _replicator.ExtrapolatedFrames;
        CorrectionTotal = _replicator.PredictionCorrections;
        Stats.LastSnapshotBytes = _replicator.LastSnapshotBytes;
        var traffic = _net.Statistics;
        UpdateStats(traffic.BytesReceived, traffic.BytesSent, traffic.PacketsReceived, traffic.PacketsSent, _replicator.MirrorCount);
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
        if (State != NetClientState.Connected || !_peer.IsValid) return;
        var tick = (uint)App.Time.FixedTick;
        foreach (var t in InputTypes)
        {
            SendBuffer.Reset();
            t.WritePacket(tick, SendBuffer, _config.InputRedundancy);
            SendPacket(_net, _peer, _seal, SendBuffer.Span, Delivery.Unreliable, _config.MaxReliableMessageBytes);
        }
        _replicator.SavePredicted(tick);
    }

    /// <summary>PostUpdate, after transform propagation: fades prediction corrections out of <c>RenderMatrix</c>.</summary>
    internal void SmoothCorrections() => _replicator.SmoothCorrections((float)App.Time.Delta, _config.PredictionSmoothing);

    private protected override int InputHistoryTicks => _config.PredictionHistory;

    private protected override void OnPredictedSystemAdded(GameSystem system)
    {
        if (!system.RequireTag<Predicted>()) // AddPredictedSystem only passes QuerySystems; a safety net
            throw new ArgumentException($"{system.GetType().Name} can't be restricted to Predicted entities; only a QuerySystem<...> can be a predicted system.", nameof(system));
        // Replays run in fixed-update order: by order, then insertion (the phase's own stable sort).
        var at = _predictedSystems.Count;
        while (at > 0 && _predictedSystems[at - 1].Order > system.Order) at--;
        _predictedSystems.Insert(at, system);
    }

    internal override void Shutdown()
    {
        if (!_started) return;
        _started = false;
        if (_peer.IsValid)
        {
            var peer = _peer;
            _peer = TransportPeer.None;
            _net.Disconnect(peer, null);
            _net.Flush();
        }
        _net.Stop();
        _net.Dispose();
        _seal?.Dispose();
        _seal = null;
        _handshake?.Dispose();
        _handshake = null;
        State = NetClientState.Disconnected;
    }

    private void BeginConnect(string address, int port)
    {
        _tick.Reset();
        _pingsSent = 0;
        _lastPongServerTime = -1;
        ServerTick = 0;
        _transportConnected = false;
        _seal?.Dispose();
        _seal = null;
        _handshake?.Dispose();
        _handshake = null;

        NetSessionKeys? keys = null;
        if (_token != null)
        {
            // Keys derived for this server's address: a token another server accepted too never reuses a nonce.
            var canonical = SessionKeys.Canonical(_token.ServerAddresses[_tokenServer]);
            keys = new NetSessionKeys(
                SessionKeys.Derive(_token.ClientToServerKey, SessionKeys.ClientToServer, canonical),
                SessionKeys.Derive(_token.ServerToClientKey, SessionKeys.ServerToClient, canonical));
            // The engine seals this session: it opens once a sealed message verifies under a salt from the server.
            if (!_net.SecuresSessions) _handshake = new SaltHandshake(keys, _config.EarlySealedMessages, _config.EarlySealedBytes);
        }
        var handshake = new Handshake(_config.GameId, _config.ProtocolVersion, FixedHz, ProtocolHash(), ProtocolCount);
        handshake.Write(SendBuffer, _token, _tokenServer);
        if (!_net.TryConnect(address, port, SendBuffer.Span, _net.SecuresSessions ? keys : null, out var peer, out var error))
        {
            error ??= $"Couldn't connect to {address}:{port}.";
            if (TryNextTokenServer(error)) return;
            EndConnection(DisconnectCause.ConnectionFailed, error, deferEvent: false);
            return;
        }
        _peer = peer;
        _connectStartedAt = Now;
        Log.LogInformation("Connecting to {Address}:{Port}", address, port);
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
        _peer = TransportPeer.None;
        _transportConnected = false;
        _pendingConnect = null;
        _replicator.Reset();
        _lastAckSent = 0;
        _renderLag = -1;
        Log.LogInformation("Disconnected: {Cause} ({Reason})", cause, reason);
    }

    private void OnConnected(TransportPeer peer)
    {
        if (peer != _peer) return;
        _transportConnected = true;
        if (_token != null)
        {
            // Accepted: the token is spent, and no other server may get it from this client.
            _tokenAccepted = true;
            _usedTokens[TokenKey(_token)] = _token.ExpiresAt.ToUnixTimeSeconds();
        }
        _nextPingAt = 0; // ping right away so the tick estimate is ready soon after the welcome
    }

    private void OnDisconnected(TransportPeer peer, DisconnectCause cause, string reason)
    {
        if (peer != _peer) return; // an older connection we already left
        if (cause == DisconnectCause.Error && ConnectionId == ConnectionId.None)
            cause = DisconnectCause.ConnectionFailed;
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
        _peer = TransportPeer.None;
        _pendingConnect = (host, port);
        return true;
    }

    private void OnReceive(TransportPeer peer, ReadOnlySpan<byte> data)
    {
        if (peer != _peer || !peer.IsValid) return;
        if (_handshake is { } handshake)
        {
            // Until a sealed message verifies under one of the salts received, nothing is trusted: see SaltHandshake.
            _laterEarly.Clear();
            var committed = data.Length == 1 + SessionKeys.SaltSize && data[0] == Wire.SaltMarker
                ? handshake.AddSalt(data[1..], OpenBuffer, _laterEarly)
                : handshake.AddSealed(data, OpenBuffer);
            if (committed == null) return;
            _seal = committed;
            handshake.Dispose(); // the committed seal is no longer its own
            _handshake = null;
            Handle(OpenBuffer.Span);
            foreach (var early in _laterEarly) // messages kept from before the salt, in arrival order
                if (_peer == peer && _seal != null && _seal.TryOpen(early, OpenBuffer)) Handle(OpenBuffer.Span);
            _laterEarly.Clear();
            return;
        }
        if (_seal != null)
        {
            if (!_seal.TryOpen(data, OpenBuffer)) return; // forged, tampered with or replayed (a repeated salt too)
            data = OpenBuffer.Span;
        }
        Handle(data);
    }

    /// <summary>Handles one opened (or plain) message from the server.</summary>
    private void Handle(ReadOnlySpan<byte> data)
    {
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

    /// <summary>Routes the transport's events to the client's private handlers.</summary>
    private sealed class Listener(NetClient client) : INetTransportListener
    {
        public NetConnectResponse OnConnectRequest(NetConnectRequest request) => NetConnectResponse.Reject("Not a server.", leaveNoTrace: true);

        public void OnConnected(TransportPeer peer) => client.OnConnected(peer);

        public void OnDisconnected(TransportPeer peer, DisconnectCause cause, string reason) => client.OnDisconnected(peer, cause, reason);

        public void OnReceive(TransportPeer peer, ReadOnlySpan<byte> data, Delivery delivery, byte channel) => client.OnReceive(peer, data);
    }
}
