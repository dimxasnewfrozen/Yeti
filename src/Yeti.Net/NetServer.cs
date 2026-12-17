using System.Text;
using LiteNetLib;
using Microsoft.Extensions.Logging;

namespace Yeti.Net;

/// <summary>
/// The server side of the network: accepts clients, tracks their connections, sends and receives messages. A
/// resource added by <see cref="NetServerPlugin"/>; also available as <see cref="NetEndpoint"/>.
/// </summary>
/// <remarks>
/// The server starts listening on the first frame (<see cref="Phase.First"/>). A connecting client is checked
/// against <see cref="NetServerConfig.GameId"/>, <see cref="NetServerConfig.ProtocolVersion"/>, the app's
/// <see cref="AppConfig.FixedHz"/>, the registered message types and <see cref="NetServerConfig.MaxClients"/>;
/// a mismatch is rejected with a reason the client reads from <see cref="NetClient.DisconnectReason"/>. Accepted
/// clients get a fresh <see cref="ConnectionId"/> and appear in <see cref="NetEvents.Connected"/>. See
/// <see cref="NetEndpoint"/> for when messages are received and sent.
/// <para>
/// With <see cref="NetServerConfig.Security"/> = <see cref="NetSecurity.Tokens"/> (D-024), a client must also present
/// a connect token from the game's login service. Connect requests are rate-limited per source IP (about 5 a second,
/// bursts of 10) and ignored from addresses that already have a session. The token is validated in the connection
/// request, before any per-connection state exists: its seal (ChaCha20-Poly1305 under the server key), expiry and
/// creation time (10 s skew allowed), a lifetime of at most <see cref="NetSecurity.MaxTokenLifetime"/>, that the
/// address the client connected to is one of this server's addresses, the game id and protocol, a non-zero user id,
/// and that its id hasn't connected before (a replay cache of 16384 ids, each kept until its token expires; when full
/// the oldest is evicted and a warning logged). Any failure rejects the client with only "Invalid or expired connect
/// token."; the precise reason goes to the server log, at most 10 rejections a second. Accepted sessions are
/// encrypted and authenticated per packet with keys derived for this server, and <see cref="GetUser"/> returns the
/// token's user id and data.
/// </para>
/// </remarks>
public sealed class NetServer : NetEndpoint
{
    private readonly NetServerConfig _config;
    private readonly Dictionary<int, Client> _clients = new();
    private ConnectionId[] _ids = [];
    private int _nextId;
    private Client? _accepting;
    private readonly ServerTransport _net;
    private int _accepted; // accepted peers not yet gone, connected or still completing the handshake
    private bool _started;
    private double _frameStart;
    private readonly ServerReplicator _replicator;
    private readonly int _snapshotInterval;
    private long _nextSnapshotTick;
    private readonly TokenValidator? _tokens;
    private readonly Dictionary<ulong, Client> _users = new();
    private double _rejectLogWindow = double.NegativeInfinity;
    private int _rejectLogCount;
    private int _rejectLogSuppressed;
    private double _nextPurge;
    private long _evictionsWarned;
    private double _nextEvictionWarning = double.NegativeInfinity;

    /// <summary>The generic reason a client gets for any token failure; the server log has the precise one.</summary>
    internal const string InvalidTokenReason = "Invalid or expired connect token.";

    /// <summary>Rejections logged per second at most; the rest are counted and summarized.</summary>
    private const int RejectLogsPerSecond = 10;

    internal NetServer(App app, NetServerConfig config)
        : base(app, app.CreateLogger<NetServer>())
    {
        _config = config;
        Validate();
        if (config.Security.RequiresTokens)
            _tokens = new TokenValidator(config.Security, config.GameId, config.ProtocolVersion);
        _net = new ServerTransport(this);
        app.Resources.TryGet<Yeti.Assets.AssetServer>(out var assets);
        _replicator = new ServerReplicator(this, app.World, assets);
        _snapshotInterval = Math.Max(1, (int)Math.Round(FixedHz / config.SnapshotHz));
    }

    /// <inheritdoc />
    public override bool IsServer => true;

    /// <summary>Whether the server is listening.</summary>
    public bool IsRunning => _net.Manager?.IsRunning == true;

    /// <summary>The UDP port the server listens on (the actual port when configured with 0); 0 before it starts.</summary>
    public int Port => IsRunning ? _net.Manager!.LocalPort : 0;

    /// <summary>Clients connected now.</summary>
    public int ConnectionCount => _ids.Length;

    /// <summary>
    /// The connected clients, oldest first. Allocation-free. The span stays valid while you iterate, even if you
    /// call <see cref="Disconnect"/> in the loop; a disconnected client is removed from later calls immediately.
    /// </summary>
    public ReadOnlySpan<ConnectionId> Connections => _ids;

    /// <summary>
    /// The authenticated identity of a connected client: the user id and user data from its connect token. Without
    /// tokens (<see cref="NetSecurity.None"/>) the user is anonymous: id 0 and empty data; also for a client that isn't
    /// connected. Tokens never carry user id 0.
    /// </summary>
    public NetUser GetUser(ConnectionId connection) =>
        _clients.TryGetValue(connection.Value, out var client) ? client.User : default;

    /// <summary>Whether <paramref name="connection"/> is a currently connected client.</summary>
    public bool IsConnected(ConnectionId connection) => _clients.ContainsKey(connection.Value);

    /// <summary>
    /// Disconnects a client. It receives <paramref name="reason"/> as its <see cref="NetClient.DisconnectReason"/>
    /// (cause <see cref="DisconnectCause.Remote"/>); the server reports <see cref="DisconnectCause.Local"/> in the next
    /// frame's <see cref="NetEvents.Disconnected"/>. Does nothing if the client isn't connected.
    /// </summary>
    public void Disconnect(ConnectionId connection, string reason = "Disconnected by the server.")
    {
        if (_clients.TryGetValue(connection.Value, out var client))
            Kick(client, DisconnectCause.Local, reason ?? "");
    }

    /// <summary>
    /// The smoothed round-trip time to a client in seconds, measured with the engine's ping messages (so it includes
    /// both sides' frame timing and simulated latency). 0 if the client isn't connected.
    /// </summary>
    public double GetRtt(ConnectionId connection)
    {
        if (!_clients.TryGetValue(connection.Value, out var client)) return 0;
        return client.RttSampled ? client.Rtt : client.Peer.RoundTripTime / 1000.0;
    }

    /// <summary>
    /// Queues a message to one client; it goes out at the end of the frame (see <see cref="NetEndpoint"/>).
    /// Returns false, sending nothing, if the client isn't connected (e.g. it just left).
    /// </summary>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> isn't registered, or the message is too
    /// large: more than one packet (about 1.2 KB) for an unreliable delivery, more than
    /// <see cref="NetServerConfig.MaxReliableMessageBytes"/> (default 64 KiB) for a reliable one.</exception>
    public bool Send<T>(ConnectionId connection, in T message, Delivery delivery) where T : struct
    {
        if (!_clients.TryGetValue(connection.Value, out var client)) return false;
        Serialize(in message);
        _net.Send(client.Peer, SendBuffer, delivery);
        return true;
    }

    /// <summary>
    /// Queues a message to every connected client, except <paramref name="except"/> if given. The message is
    /// serialized once. Returns the number of clients it was sent to.
    /// </summary>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> isn't registered, or the message is too
    /// large: more than one packet (about 1.2 KB) for an unreliable delivery, more than
    /// <see cref="NetServerConfig.MaxReliableMessageBytes"/> (default 64 KiB) for a reliable one.</exception>
    public int Broadcast<T>(in T message, Delivery delivery, ConnectionId? except = null) where T : struct
    {
        Serialize(in message);
        var skip = except ?? ConnectionId.None;
        var sent = 0;
        foreach (var id in _ids)
        {
            if (id == skip) continue;
            _net.Send(_clients[id.Value].Peer, SendBuffer, delivery);
            sent++;
        }
        return sent;
    }

    private void Validate()
    {
        if (_config.Port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(_config.Port), "Port must be 0–65535.");
        if (_config.MaxClients < 1) throw new ArgumentOutOfRangeException(nameof(_config.MaxClients), "MaxClients must be at least 1.");
        if (!(_config.DisconnectTimeout > 0)) throw new ArgumentOutOfRangeException(nameof(_config.DisconnectTimeout), "DisconnectTimeout must be positive.");
        if (!(_config.SnapshotHz > 0) || _config.SnapshotHz > FixedHz) throw new ArgumentOutOfRangeException(nameof(_config.SnapshotHz), "SnapshotHz must be positive and at most FixedHz.");
        if (!(_config.AckTimeout > 0)) throw new ArgumentOutOfRangeException(nameof(_config.AckTimeout), "AckTimeout must be positive.");
        NetLimits.ValidateReliableBytes(_config.MaxReliableMessageBytes, nameof(_config.MaxReliableMessageBytes));
        if (_config.SimulateLatencyMs < 0) throw new ArgumentOutOfRangeException(nameof(_config.SimulateLatencyMs));
        if (_config.SimulatePacketLoss is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(_config.SimulatePacketLoss), "Must be 0–1.");
        ArgumentNullException.ThrowIfNull(_config.Security, nameof(_config.Security));
        if (!Enum.IsDefined(_config.DuplicateUserPolicy)) throw new ArgumentOutOfRangeException(nameof(_config.DuplicateUserPolicy));
        Wire.ValidateGameId(_config.GameId, nameof(_config.GameId));
    }

    internal override void Poll()
    {
        _frameStart = Now;
        BeginFrame();
        if (!_started)
        {
            _started = true;
            Registry.Locked = true;
            if (!_net.Start(_config.Port))
                throw new InvalidOperationException($"NetServer couldn't listen on UDP port {_config.Port}. Is it in use?");
            Log.LogInformation("Listening on UDP port {Port} (game {GameId}, protocol {Protocol}, max {Max} clients)",
                Port, _config.GameId, _config.ProtocolVersion, _config.MaxClients);
            if (_config.SimulateLatencyMs > 0 || _config.SimulatePacketLoss > 0)
                Log.LogWarning("Simulating {Latency} ms latency and {Loss:P0} packet loss", _config.SimulateLatencyMs, _config.SimulatePacketLoss);
            if (_tokens == null)
                Log.LogError("SECURITY IS OFF (NetSecurity.None): connections are unauthenticated and unencrypted; any client can connect and read or forge traffic. Fine for development and LAN; production servers must set NetServerConfig.Security = NetSecurity.Tokens(key, addresses).");
            else
                Log.LogInformation("Connect tokens required for {Addresses}; sessions are encrypted", string.Join(", ", _config.Security.ServerAddresses));
        }
        _net.Receive();
    }

    internal override void Flush()
    {
        if (_net.Manager == null) return;
        var now = Now;
        // Clock sync: answer the latest ping of each client. The tick is the server's continuous tick position now:
        // the frame start's tick (FixedTick + FixedAlpha) plus the time spent in this frame since.
        var tick = App.Time.FixedTick + App.Time.FixedAlpha + (now - _frameStart) * FixedHz;
        foreach (var id in _ids)
        {
            var client = _clients[id.Value];
            if (!client.PongPending) continue;
            client.PongPending = false;
            var w = BeginEngineMessage(Wire.Pong);
            w.Write(client.PingClientTime);
            w.Write(now - client.PingReceivedAt);
            w.Write(tick);
            w.Write(now);
            _net.Send(client.Peer, SendBuffer, Delivery.Unreliable);
        }
        _net.Flush();
        if (_net.Secure is { } secure && now >= _nextPurge)
        {
            _nextPurge = now + 1;
            secure.Purge(now);
        }

        _net.GetTraffic(out var bytesIn, out var bytesOut, out var packetsIn, out var packetsOut);
        long repeats = 0, skips = 0;
        foreach (var t in InputTypes)
        {
            repeats += t.Repeats;
            skips += t.Skips;
        }
        InputRepeatTotal = repeats;
        InputSkipTotal = skips;
        UpdateStats(bytesIn, bytesOut, packetsIn, packetsOut, _replicator.Current.Count);
    }

    /// <summary>
    /// PostUpdate, after gameplay: when a snapshot is due, gathers the replicated world and sends every client its
    /// delta.
    /// </summary>
    internal void SendSnapshots()
    {
        if (_net.Manager == null || _ids.Length == 0) return;
        var tick = App.Time.FixedTick;
        if (tick < _nextSnapshotTick) return;
        _nextSnapshotTick = tick + _snapshotInterval;

        _replicator.Gather((uint)tick);
        var largest = 0;
        var now = Now;
        foreach (var id in _ids) // _ids is copy-on-write, so kicking inside the loop is safe
        {
            var client = _clients[id.Value];
            if (_replicator.IsBehind(client.Replication))
            {
                if (double.IsNaN(client.Replication.BehindSince)) client.Replication.BehindSince = now;
                else if (now - client.Replication.BehindSince > _config.AckTimeout)
                {
                    Log.LogWarning("Client {Id} hasn't acknowledged a snapshot in {Seconds:0.#} s; disconnecting it", client.Id, now - client.Replication.BehindSince);
                    Kick(client, DisconnectCause.Local, "Stopped acknowledging snapshots.");
                    continue;
                }
            }
            else
            {
                client.Replication.BehindSince = double.NaN;
            }
            var maxPart = client.Peer.GetMaxSinglePacketSize(LiteNetLib.DeliveryMethod.Unreliable);
            uint inputTick = 0;
            foreach (var t in InputTypes) inputTick = Math.Max(inputTick, t.AppliedTick(client.Id));
            var parts = _replicator.Encode(client.Replication, maxPart, inputTick);
            var total = 0;
            for (var i = 0; i < parts; i++)
            {
                var part = _replicator.Parts[i];
                _net.Send(client.Peer, part, part.Length <= maxPart ? Delivery.Unreliable : Delivery.ReliableUnordered);
                total += part.Length;
            }
            largest = Math.Max(largest, total);
            SnapshotCount++;
            SnapshotByteTotal += total;
        }
        Stats.LastSnapshotBytes = largest;
    }

    /// <summary>FixedUpdate, first: advances every client's input commands to the tick being simulated.</summary>
    internal void AdvanceInputs()
    {
        foreach (var t in InputTypes)
            t.Advance();
    }

    internal override void Shutdown()
    {
        if (_net.Manager == null) return;
        var bytes = Encoding.UTF8.GetBytes("The server shut down.");
        foreach (var id in _ids)
        {
            var client = _clients[id.Value];
            client.Gone = true;
            _net.Manager.DisconnectPeer(client.Peer, bytes);
        }
        _clients.Clear();
        _ids = [];
        _net.Flush();
        _net.Manager.Stop();
        _net.Secure?.Clear();
        _tokens?.Dispose();
        Log.LogInformation("Stopped");
    }

    private void OnConnectionRequest(LiteConnectionRequest request)
    {
        // Everything here runs before any per-connection state exists: a rejected request leaves nothing behind.
        var reason = Handshake.TryRead(request.Data.GetRemainingBytesSpan(), out var hs, out var token);
        string? detail = null;
        TokenGrant? grant = null;
        if (reason == null)
        {
            if (hs.GameId != _config.GameId)
                reason = $"Wrong game: this server runs '{_config.GameId}', the client is '{Truncate(hs.GameId, Wire.MaxGameIdLength)}'.";
            else if (hs.ProtocolVersion != _config.ProtocolVersion)
                reason = $"Protocol version mismatch: server {_config.ProtocolVersion}, client {hs.ProtocolVersion}. Update the {(hs.ProtocolVersion < _config.ProtocolVersion ? "client" : "server")}.";
            else if (!(Math.Abs(hs.FixedHz - FixedHz) <= 1e-6)) // NaN fails too
                reason = $"Tick rate mismatch: server {FixedHz:0.###} Hz, client {hs.FixedHz:0.###} Hz.";
            else if (hs.MessageCount != ProtocolCount || hs.MessageHash != ProtocolHash())
                reason = $"Registered types differ: server has {ProtocolCount} messages, replicated components and inputs, client {hs.MessageCount}. Register the same messages, Replicate<T>() types and inputs in the same order on both sides.";
            else if (_tokens == null && !token.IsEmpty)
                reason = "This server doesn't use connect tokens; connect with its address instead.";
            else if (_tokens != null && token.IsEmpty)
                reason = "This server requires a connect token from the game's login service.";
            else if (_tokens != null && (detail = _tokens.Validate(token, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), out grant)) != null)
                reason = InvalidTokenReason; // the precise reason is for the server log only
            else if (grant != null && _config.DuplicateUserPolicy == DuplicateUserPolicy.RejectNew && _users.ContainsKey(grant.UserId))
                reason = "This account is already connected.";
            else if (_accepted >= _config.MaxClients && !(grant != null && _config.DuplicateUserPolicy == DuplicateUserPolicy.KickOld && _users.ContainsKey(grant.UserId)))
                reason = $"Server is full ({_config.MaxClients} players).";
        }
        if (reason != null)
        {
            LogRejection(request.RemoteEndPoint, detail ?? reason);
            var bytes = Encoding.UTF8.GetBytes(reason);
            if (_tokens != null)
            {
                // The secure layer only passes requests from endpoints without a session, so the reason goes out in
                // the clear; and no reject peer (RejectForce): a rejected token leaves no per-connection state at all.
                request.RejectForce(bytes, 0, bytes.Length);
            }
            else
            {
                request.Reject(bytes);
            }
            return;
        }

        var user = default(NetUser);
        if (grant != null)
        {
            _tokens!.Consume(grant, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            WarnOnReplayEvictions();
            user = new NetUser(grant.UserId, grant.UserData);
            if (_users.TryGetValue(grant.UserId, out var old))
                Kick(old, DisconnectCause.Local, "Signed in from another connection.");
            // Before Accept(): the accept packet itself is already sealed with the session keys.
            _net.Secure!.SetSession(request.RemoteEndPoint, grant.ClientToServerKey, grant.ServerToClientKey);
        }

        // LiteNetLib may raise OnPeerConnected from inside Accept(), before Tag can be set; _accepting bridges that.
        var client = new Client(new ConnectionId(++_nextId)) { User = user, HasGrant = grant != null };
        _accepted++;
        if (grant != null) _users[grant.UserId] = client;
        _accepting = client;
        var peer = request.Accept();
        _accepting = null;
        client.Peer = peer;
        peer.Tag = client;
    }

    /// <summary>
    /// Warns (at most every 10 s) when the replay cache had to evict token ids that hadn't expired: each one could be
    /// replayed until it expires. Raise capacity or lower <see cref="NetSecurity.MaxTokenLifetime"/> if this shows up.
    /// </summary>
    private void WarnOnReplayEvictions()
    {
        var evictions = _tokens!.ReplayEvictions;
        if (evictions == _evictionsWarned) return;
        var now = Now;
        if (now < _nextEvictionWarning) return;
        Log.LogWarning("The connect-token replay cache is full: evicted {Count} unexpired token ids ({Total} in all), which could be replayed until they expire. Lower NetSecurity.MaxTokenLifetime or token lifetimes.",
            evictions - _evictionsWarned, evictions);
        _evictionsWarned = evictions;
        _nextEvictionWarning = now + 10;
    }

    /// <summary>Logs a rejection, at most <see cref="RejectLogsPerSecond"/> a second (a flood can't flood the log).</summary>
    private void LogRejection(System.Net.IPEndPoint endPoint, string reason)
    {
        var now = Now;
        if (now - _rejectLogWindow >= 1)
        {
            if (_rejectLogSuppressed > 0)
                Log.LogWarning("{Count} more connection attempts were rejected in the last second (not logged individually)", _rejectLogSuppressed);
            _rejectLogWindow = now;
            _rejectLogCount = 0;
            _rejectLogSuppressed = 0;
        }
        if (_rejectLogCount++ < RejectLogsPerSecond) Log.LogInformation("Rejected {Endpoint}: {Reason}", endPoint, reason);
        else _rejectLogSuppressed++;
    }

    private void OnPeerConnected(LiteNetPeer peer)
    {
        var client = peer.Tag as Client ?? _accepting;
        if (client == null || client.Gone) return;
        client.Peer = peer;
        peer.Tag = client;
        _clients.Add(client.Id.Value, client);
        var ids = new ConnectionId[_ids.Length + 1]; // copy-on-write keeps spans handed out earlier valid
        _ids.CopyTo(ids, 0);
        ids[^1] = client.Id;
        _ids = ids;

        var w = BeginEngineMessage(Wire.Welcome);
        w.Write(client.Id.Value);
        _net.Send(peer, SendBuffer, Delivery.ReliableOrdered);

        Events.ConnectedBuffer.Add(new NetConnectedEvent(client.Id));
        Log.LogInformation("Client {Id} connected from {Endpoint} ({Count}/{Max})", client.Id, peer, _ids.Length, _config.MaxClients);
    }

    private void OnPeerDisconnected(LiteNetPeer peer, DisconnectInfo info)
    {
        if (peer.Tag is not Client client || client.Gone) return; // kicked locally: already reported
        var cause = Transport.MapCause(info.Reason);
        var reason = Transport.DecodeReason(info);
        if (reason.Length == 0) reason = DefaultReason(cause, server: true);
        Remove(client);
        _net.Secure?.Linger(peer, Now + _config.DisconnectTimeout + 1);
        Events.DisconnectedBuffer.Add(new NetDisconnectedEvent(client.Id, cause, reason));
        Log.LogInformation("Client {Id} disconnected: {Cause} ({Reason})", client.Id, cause, reason);
    }

    private void HandlePacket(LiteNetPeer peer, ReadOnlySpan<byte> data)
    {
        if (peer.Tag is not Client client || client.Gone || !_clients.ContainsKey(client.Id.Value)) return;
        try
        {
            var r = new NetReader(data);
            var id = r.ReadUInt16();
            if (id == Wire.Input)
            {
                var index = r.ReadByte();
                if (index >= InputTypes.Count) throw new InvalidDataException($"Unknown input type {index}.");
                InputTypes[index].Receive(client.Id, ref r);
            }
            else if (id == Wire.Ack)
            {
                var seq = r.ReadUInt32();
                if (seq <= _replicator.Seq) client.Replication.Ack(seq);
            }
            else if (id == Wire.Ping)
            {
                var clientTime = r.ReadDouble();
                var echo = r.ReadDouble();
                var clientHold = r.ReadDouble();
                var now = Now;
                if (!double.IsFinite(clientTime) || !double.IsFinite(echo) || !double.IsFinite(clientHold) || clientHold < 0)
                    throw new InvalidDataException("Ping with non-finite or negative times.");
                if (echo >= 0)
                {
                    var rtt = Math.Max(now - echo - clientHold, 0);
                    client.Rtt = client.RttSampled ? client.Rtt + (rtt - client.Rtt) * 0.1 : rtt;
                    client.RttSampled = true;
                }
                client.PingClientTime = clientTime;
                client.PingReceivedAt = now;
                client.PongPending = true;
            }
            else if (!ReceiveUserMessage(id, client.Id, ref r))
            {
                throw new InvalidDataException($"Unknown message id {id}.");
            }
        }
        catch (InvalidDataException e)
        {
            Log.LogWarning("Client {Id} sent a malformed message ({Error}); disconnecting it", client.Id, e.Message);
            Kick(client, DisconnectCause.Error, "Malformed message.");
        }
    }

    /// <summary>
    /// Shortens client-supplied text echoed in a rejection, so the reason fits the single packet LiteNetLib allows for
    /// it (a longer one is silently dropped and the client sees no reason at all).
    /// </summary>
    private static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : string.Concat(text.AsSpan(0, maxChars), "...");

    private void Kick(Client client, DisconnectCause cause, string reason)
    {
        Remove(client);
        _net.Manager!.DisconnectPeer(client.Peer, Encoding.UTF8.GetBytes(reason));
        _net.Secure?.Linger(client.Peer, Now + _config.DisconnectTimeout + 1);
        DeferDisconnectEvent(new NetDisconnectedEvent(client.Id, cause, reason));
        Log.LogInformation("Disconnected client {Id}: {Reason}", client.Id, reason);
    }

    private void Remove(Client client)
    {
        if (client.Gone) return; // already removed: never count a client out twice
        client.Gone = true;
        _accepted--;
        if (client.HasGrant && _users.TryGetValue(client.User.UserId, out var current) && current == client)
            _users.Remove(client.User.UserId);
        if (!_clients.Remove(client.Id.Value)) return;
        foreach (var t in InputTypes) t.Remove(client.Id);
        var ids = new ConnectionId[_ids.Length - 1];
        var j = 0;
        foreach (var id in _ids)
            if (id != client.Id) ids[j++] = id;
        _ids = ids;
    }

    /// <summary>Routes LiteNetLib callbacks to the server's private handlers.</summary>
    private sealed class ServerTransport(NetServer server)
        : Transport(() => server.Now, server._config.DisconnectTimeout, server._config.SimulateLatencyMs, server._config.SimulatePacketLoss,
            server._config.MaxReliableMessageBytes)
    {
        protected override LiteNetLib.Layers.PacketLayerBase? CreateLayer(double packetLoss) =>
            server._tokens != null ? new SecureLayer(isServer: true, packetLoss, () => server.Now) : base.CreateLayer(packetLoss);

        protected override void HandlePacket(LiteNetPeer peer, ReadOnlySpan<byte> data) => server.HandlePacket(peer, data);

        public override void OnConnectionRequest(LiteConnectionRequest request) => server.OnConnectionRequest(request);

        public override void OnPeerConnected(LiteNetPeer peer) => server.OnPeerConnected(peer);

        public override void OnPeerDisconnected(LiteNetPeer peer, DisconnectInfo disconnectInfo) => server.OnPeerDisconnected(peer, disconnectInfo);
    }

    /// <summary>Per-connection state, stored in the LiteNetLib peer's <c>Tag</c>.</summary>
    private sealed class Client(ConnectionId id)
    {
        public readonly ConnectionId Id = id;
        public LiteNetPeer Peer = null!;
        public bool Gone;
        public double Rtt;
        public bool RttSampled;
        public bool PongPending;
        public double PingClientTime;
        public double PingReceivedAt;
        public readonly ClientReplication Replication = new();
        public NetUser User;
        public bool HasGrant; // connected with a token: tracked in _users
    }
}
