using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Friflo.Engine.ECS;
using Microsoft.Extensions.Logging;
using FTags = Friflo.Engine.ECS.Tags;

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
/// token's user id and data. (The session-address checks are the default <see cref="UdpTransport"/>'s, as is the per-IP
/// rate limit; over a transport that doesn't secure sessions the server rate-limits connect requests itself, per
/// <see cref="NetConnectRequest.RemoteAddress"/> (<see cref="NetServerConfig.ConnectRateLimit"/>). Token validation and
/// encryption work over any <see cref="INetTransport"/>.)
/// </para>
/// <para>
/// <b>Host mode.</b> With <see cref="NetServerConfig.LocalPlayer"/> the app also plays: a local player with no socket
/// connects on the first frame as <see cref="LocalConnection"/>. Gameplay treats it like any client: it is in
/// <see cref="Connections"/> and <see cref="NetEvents"/>, owns entities through <see cref="NetOwner"/>, and
/// <see cref="NetEndpoint.TryGetCommand{TCommand}"/> returns its <see cref="NetInput{TCommand}"/> command live. The
/// server tags the entities it owns <see cref="LocallyOwned"/>, as a client would. It shares the server's world, so it
/// gets no snapshots and needs no prediction. Messages the server sends it arrive in
/// <see cref="ReceivedByLocalPlayer{T}"/>, and it sends with <see cref="SendFromLocalPlayer{T}"/>; both arrive in the
/// next frame's <see cref="Phase.First"/>, like network messages.
/// </para>
/// <para>
/// <b>Transport.</b> Packets go through <see cref="NetServerConfig.Transport"/> (<see cref="UdpTransport"/> by
/// default); see <see cref="INetTransport"/>. <b>Interest management:</b> see <see cref="Relevance"/>.
/// </para>
/// </remarks>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The token validator is disposed when the server stops (the app shutdown path).")]
public sealed class NetServer : NetEndpoint
{
    private readonly NetServerConfig _config;
    private readonly Dictionary<int, Client> _clients = new();
    private readonly Dictionary<int, Client> _byPeer = new();
    private ConnectionId[] _ids = [];
    private int _nextId;
    private readonly INetTransport _net;
    private readonly Listener _listener;
    private int _accepted; // accepted clients not yet gone, connected or still completing the handshake
    private int _remote;   // connected clients with a transport connection (not the local player)
    private bool _started;
    private bool _stopped;
    private double _frameStart;
    private readonly ServerReplicator _replicator;
    private readonly int _snapshotInterval;
    private long _nextSnapshotTick;
    private readonly TokenValidator? _tokens;
    private readonly Dictionary<ulong, Client> _users = new();
    private readonly ConnectRateLimiter<string>? _connectLimiter; // transports that don't limit connect requests themselves
    private double _rejectLogWindow = double.NegativeInfinity;
    private int _rejectLogCount;
    private int _rejectLogSuppressed;
    private long _evictionsWarned;
    private double _nextEvictionWarning = double.NegativeInfinity;

    // Host mode.
    private Client? _local;
    private bool _localPending;
    private NetUser _localPendingUser;
    private MessageRegistry? _localInbox;
    private readonly ByteBuffer _toLocal = new();
    private readonly ByteBuffer _fromLocal = new();
    private readonly ArchetypeQuery _owners;
    private readonly ArchetypeQuery _ownedTagged;
    private readonly List<Entity> _ownershipChanges = new();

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
        _listener = new Listener(this);
        _net = CreateTransport(config.Transport, new NetTransportSettings
        {
            IsServer = true,
            RequiresTokens = _tokens != null,
            ConnectRateLimit = config.ConnectRateLimit,
            DisconnectTimeout = config.DisconnectTimeout,
            MaxReliableMessageBytes = config.MaxReliableMessageBytes,
            SimulateLatencyMs = config.SimulateLatencyMs,
            SimulatePacketLoss = config.SimulatePacketLoss,
        });
        // A transport that secures sessions limits connect requests in its own packet layer (UDP: per source IP).
        if (config.ConnectRateLimit != null && !_net.SecuresSessions)
            _connectLimiter = new ConnectRateLimiter<string>(config.ConnectRateLimit);
        app.Resources.TryGet<Yeti.Assets.AssetServer>(out var assets);
        _replicator = new ServerReplicator(this, app.World, assets, config.MaxReliableMessageBytes, Log);
        _snapshotInterval = Math.Max(1, (int)Math.Round(FixedHz / config.SnapshotHz));
        _owners = app.World.Store.Query().AllComponents(ComponentTypes.Get<NetOwner>());
        _ownedTagged = app.World.Store.Query().AllTags(FTags.Get<LocallyOwned>());
    }

    /// <inheritdoc />
    public override bool IsServer => true;

    /// <summary>Whether the server is listening.</summary>
    public bool IsRunning => _net.IsRunning;

    /// <summary>The port the server listens on (the actual port when configured with 0); 0 before it starts.</summary>
    public int Port => _net.LocalPort;

    /// <summary>Clients connected now, the host's local player included.</summary>
    public int ConnectionCount => _ids.Length;

    /// <summary>
    /// The connected clients, oldest first, the host's local player included. Allocation-free. The span stays valid
    /// while you iterate, even if you call <see cref="Disconnect"/> in the loop; a disconnected client is removed from
    /// later calls immediately.
    /// </summary>
    public ReadOnlySpan<ConnectionId> Connections => _ids;

    /// <summary>
    /// Host mode: the local player's connection while it is connected (see <see cref="NetServerConfig.LocalPlayer"/>);
    /// <see cref="ConnectionId.None"/> otherwise.
    /// </summary>
    public ConnectionId LocalConnection => _local?.Id ?? ConnectionId.None;

    /// <summary>Whether <paramref name="connection"/> is the host's local player.</summary>
    public bool IsLocal(ConnectionId connection) => _local != null && connection == _local.Id;

    /// <summary>
    /// Interest management: decides which replicated entities each remote client is sent (see
    /// <see cref="IRelevanceFilter"/>). Null (the default) sends every replicated entity to every client. May be
    /// changed at any time; it applies from the next snapshot.
    /// </summary>
    public IRelevanceFilter? Relevance { get; set; }

    /// <summary>
    /// With a <see cref="Relevance"/> filter: whether a client's own entities (its <see cref="NetOwner"/>) are always
    /// relevant to it, whatever the filter says, so a client never loses its own (possibly predicted) entities. Default
    /// true; set false to let the filter decide for owned entities too. May be changed at any time.
    /// </summary>
    public bool OwnerAlwaysRelevant { get; set; } = true;

    /// <summary>
    /// The authenticated identity of a connected client: the user id and user data from its connect token. Without
    /// tokens (<see cref="NetSecurity.None"/>) the user is anonymous: id 0 and empty data; also for a client that isn't
    /// connected. Tokens never carry user id 0. The local player has the user given to <see cref="ConnectLocal"/>.
    /// </summary>
    public NetUser GetUser(ConnectionId connection) =>
        _clients.TryGetValue(connection.Value, out var client) ? client.User : default;

    /// <summary>Whether <paramref name="connection"/> is a currently connected client.</summary>
    public bool IsConnected(ConnectionId connection) => _clients.ContainsKey(connection.Value);

    /// <summary>
    /// Disconnects a client. It receives <paramref name="reason"/> as its <see cref="NetClient.DisconnectReason"/>
    /// (cause <see cref="DisconnectCause.Remote"/>); the server reports <see cref="DisconnectCause.Local"/> in the next
    /// frame's <see cref="NetEvents.Disconnected"/>. Does nothing if the client isn't connected. Works for the local
    /// player too; <see cref="ConnectLocal"/> brings it back with a new id.
    /// </summary>
    public void Disconnect(ConnectionId connection, string reason = "Disconnected by the server.")
    {
        if (_clients.TryGetValue(connection.Value, out var client))
            Kick(client, DisconnectCause.Local, reason ?? "");
    }

    /// <summary>
    /// Host mode: connects the local player in the next frame's <see cref="Phase.First"/>, where it appears in
    /// <see cref="NetEvents.Connected"/> with a new <see cref="ConnectionId"/>. With
    /// <see cref="NetServerConfig.LocalPlayer"/> this already happens on the first frame, as an anonymous user; call it
    /// after disconnecting the local player, e.g. to reconnect it as a <paramref name="user"/>.
    /// </summary>
    /// <remarks>
    /// The local player takes one of <see cref="NetServerConfig.MaxClients"/>, reserved from this call on. A non-zero
    /// <see cref="NetUser.UserId"/> is subject to <see cref="NetServerConfig.DuplicateUserPolicy"/> like a token user:
    /// with <see cref="DuplicateUserPolicy.KickOld"/> a remote client signed in as the same user is disconnected when the
    /// local player connects, and a later remote sign-in as that user disconnects the local player.
    /// </remarks>
    /// <param name="user">What <see cref="GetUser"/> returns for the local player.</param>
    /// <exception cref="InvalidOperationException">Not in host mode; the local player is connected or already pending;
    /// the server is full; or the user is connected and the policy is <see cref="DuplicateUserPolicy.RejectNew"/>.</exception>
    public void ConnectLocal(NetUser user = default)
    {
        if (!_config.LocalPlayer) throw new InvalidOperationException("This server has no local player; set NetServerConfig.LocalPlayer.");
        if (_local != null || (_localPending && _started)) throw new InvalidOperationException("The local player is already connected or connecting.");
        if (user.UserId != 0 && _config.DuplicateUserPolicy == DuplicateUserPolicy.RejectNew && _users.ContainsKey(user.UserId))
            throw new InvalidOperationException($"User {user.UserId} is already connected (DuplicateUserPolicy.RejectNew).");
        if (!_localPending)
        {
            if (_accepted >= _config.MaxClients)
                throw new InvalidOperationException($"Server is full ({_config.MaxClients} players, the local player included).");
            _accepted++; // hold the local player's slot until it connects
        }
        _localPending = true;
        _localPendingUser = user;
    }

    /// <summary>
    /// The smoothed round-trip time to a client in seconds, measured with the engine's ping messages (so it includes
    /// both sides' frame timing and simulated latency). 0 if the client isn't connected, and for the local player.
    /// </summary>
    public double GetRtt(ConnectionId connection)
    {
        if (!_clients.TryGetValue(connection.Value, out var client) || client.IsLocal) return 0;
        return client.RttSampled ? client.Rtt : _net.GetRoundTripTime(client.Peer);
    }

    /// <summary>
    /// Queues a message to one client; it goes out at the end of the frame (see <see cref="NetEndpoint"/>). To the
    /// host's local player it arrives in next frame's <see cref="ReceivedByLocalPlayer{T}"/>. Returns false, sending
    /// nothing, if the client isn't connected (e.g. it just left).
    /// </summary>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> isn't registered, or the message is too
    /// large: more than one packet (about 1.2 KB) for an unreliable delivery, more than
    /// <see cref="NetServerConfig.MaxReliableMessageBytes"/> (default 64 KiB) for a reliable one.</exception>
    public bool Send<T>(ConnectionId connection, in T message, Delivery delivery) where T : struct
    {
        if (!_clients.TryGetValue(connection.Value, out var client)) return false;
        Serialize(in message);
        SendTo(client, delivery);
        return true;
    }

    /// <summary>
    /// Queues a message to every connected client, the host's local player included, except <paramref name="except"/>
    /// if given. The message is serialized once. Returns the number of clients it was sent to.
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
            SendTo(_clients[id.Value], delivery);
            sent++;
        }
        return sent;
    }

    /// <summary>
    /// Host mode: the messages of type <typeparamref name="T"/> the server sent the local player
    /// (<see cref="Send{T}"/>, <see cref="Broadcast{T}"/>), received this frame with sender
    /// <see cref="ConnectionId.Server"/>: what <see cref="NetEndpoint.Received{T}"/> is on a client. Valid until the
    /// next frame's <see cref="Phase.First"/>; empty without a local player.
    /// </summary>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> isn't registered.</exception>
    public ReadOnlySpan<NetMessage<T>> ReceivedByLocalPlayer<T>() where T : struct
    {
        if (_localInbox != null) return _localInbox.Get<T>().Span;
        Registry.Get<T>(); // throws for an unregistered type, as Received<T>() does
        return default;
    }

    /// <summary>
    /// Host mode: queues a message from the local player to the server, what <see cref="NetClient.Send{T}"/> is on a
    /// client. It arrives in next frame's <see cref="NetEndpoint.Received{T}"/>, sent by <see cref="LocalConnection"/>,
    /// and is always delivered, in order, unless the local player disconnects first (then, as with a remote client, its
    /// undelivered messages are dropped). Returns false, sending nothing, without a connected local player.
    /// </summary>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> isn't registered, or the message is larger
    /// than <see cref="NetServerConfig.MaxReliableMessageBytes"/>.</exception>
    public bool SendFromLocalPlayer<T>(in T message) where T : struct
    {
        if (_local == null) return false;
        Serialize(in message);
        CheckLocalSize();
        Queue(_fromLocal);
        return true;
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
        _config.ConnectRateLimit?.Validate(nameof(_config.ConnectRateLimit));
        Wire.ValidateGameId(_config.GameId, nameof(_config.GameId));
    }

    private protected override bool HasLocalPlayer => _config.LocalPlayer;

    internal override void Poll()
    {
        _frameStart = Now;
        BeginFrame();
        _localInbox?.ClearAll();
        if (_stopped) return;
        if (!_started)
        {
            _started = true;
            Registry.Locked = true;
            if (!_net.Start(_config.Port, _listener))
                throw new InvalidOperationException($"NetServer couldn't listen on port {_config.Port}. Is it in use?");
            Log.LogInformation("Listening on UDP port {Port} (game {GameId}, protocol {Protocol}, max {Max} clients)",
                Port, _config.GameId, _config.ProtocolVersion, _config.MaxClients);
            if (_config.SimulateLatencyMs > 0 || _config.SimulatePacketLoss > 0)
                Log.LogWarning("Simulating {Latency} ms latency and {Loss:P0} packet loss", _config.SimulateLatencyMs, _config.SimulatePacketLoss);
            if (_tokens == null)
                Log.LogError("SECURITY IS OFF (NetSecurity.None): connections are unauthenticated and unencrypted; any client can connect and read or forge traffic. Fine for development and LAN; production servers must set NetServerConfig.Security = NetSecurity.Tokens(key, addresses).");
            else
                Log.LogInformation("Connect tokens required for {Addresses}; sessions are encrypted", string.Join(", ", _config.Security.ServerAddresses));
            if (_config.LocalPlayer)
            {
                _localInbox = Registry.CloneTypes();
                if (!_localPending) _accepted++; // its slot (ConnectLocal before the start already took it)
                _localPending = true;
            }
        }
        if (_localPending)
        {
            _localPending = false;
            AddLocal(_localPendingUser);
        }
        DeliverLocal();
        _net.Poll();
    }

    internal override void Flush()
    {
        if (!_started || _stopped) return;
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
            SendTo(client, Delivery.Unreliable);
        }
        _net.Flush();

        var traffic = _net.Statistics;
        long repeats = 0, skips = 0;
        foreach (var t in InputTypes)
        {
            repeats += t.Repeats;
            skips += t.Skips;
        }
        InputRepeatTotal = repeats;
        InputSkipTotal = skips;
        UpdateStats(traffic.BytesReceived, traffic.BytesSent, traffic.PacketsReceived, traffic.PacketsSent, _replicator.Current.Count);
    }

    /// <summary>
    /// PostUpdate, after gameplay: when a snapshot is due, gathers the replicated world and sends every remote client
    /// its delta (only what <see cref="Relevance"/> lets it see).
    /// </summary>
    internal void SendSnapshots()
    {
        if (!_net.IsRunning || _remote == 0) return;
        var tick = App.Time.FixedTick;
        if (tick < _nextSnapshotTick) return;
        _nextSnapshotTick = tick + _snapshotInterval;

        _replicator.Gather((uint)tick);
        var largest = 0;
        var now = Now;
        var relevance = Relevance;
        foreach (var id in _ids) // _ids is copy-on-write, so kicking inside the loop is safe
        {
            var client = _clients[id.Value];
            if (client.IsLocal) continue; // shares the server's world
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
            var maxPart = MaxUnreliable(_net, client.Peer, client.Seal);
            var parts = _replicator.Encode(client.Replication, maxPart, AppliedInputTick(client.Id), relevance, client.Id,
                OwnerAlwaysRelevant);
            var total = 0;
            for (var i = 0; i < parts; i++)
            {
                var part = _replicator.Parts[i];
                SendPacket(_net, client.Peer, client.Seal, part.Span, part.Length <= maxPart ? Delivery.Unreliable : Delivery.ReliableUnordered,
                    _config.MaxReliableMessageBytes);
                total += part.Length;
            }
            largest = Math.Max(largest, total);
            SnapshotCount++;
            SnapshotByteTotal += total;
        }
        Stats.LastSnapshotBytes = largest;
    }

    /// <summary>
    /// The client input tick a snapshot reports as applied (what the client reconciles against). Each input type's
    /// queue advances on its own, so with several types they can be at different ticks: this is the <b>oldest</b> of
    /// the current commands' ticks, over the types that have one. Every type has then applied its command of that tick
    /// (or a later one), so the client never compares against a tick some type hadn't reached yet; at worst a type that
    /// ran ahead costs an extra correction. 0 before any command.
    /// </summary>
    private uint AppliedInputTick(ConnectionId connection)
    {
        var tick = uint.MaxValue;
        foreach (var t in InputTypes)
        {
            var applied = t.AppliedTick(connection);
            if (applied != 0) tick = Math.Min(tick, applied);
        }
        return tick == uint.MaxValue ? 0 : tick;
    }

    /// <summary>FixedUpdate, first: advances every client's input commands to the tick being simulated.</summary>
    internal void AdvanceInputs()
    {
        foreach (var t in InputTypes)
            t.Advance();
    }

    /// <summary>
    /// Host mode, PreUpdate, after each fixed step, and PostUpdate: tags the entities the local player owns <see cref="LocallyOwned"/> and
    /// untags the rest, as a client does with its mirrors.
    /// </summary>
    internal void TagLocalOwnership()
    {
        var local = LocalConnection;
        _ownershipChanges.Clear();
        foreach (var fe in _owners.Entities)
        {
            var entity = new Entity(fe);
            if ((local.IsClient && entity.Get<NetOwner>().Owner == local) != entity.HasTag<LocallyOwned>())
                _ownershipChanges.Add(entity);
        }
        foreach (var fe in _ownedTagged.Entities)
        {
            var entity = new Entity(fe);
            if (!entity.Has<NetOwner>()) _ownershipChanges.Add(entity);
        }
        foreach (var entity in _ownershipChanges)
        {
            if (entity.HasTag<LocallyOwned>()) entity.RemoveTag<LocallyOwned>();
            else entity.AddTag<LocallyOwned>();
        }
    }

    internal override void Shutdown()
    {
        if (!_started || _stopped) return;
        _stopped = true;
        foreach (var id in _ids)
        {
            var client = _clients[id.Value];
            client.Gone = true;
            if (!client.IsLocal) _net.Disconnect(client.Peer, "The server shut down.");
            client.Seal?.Dispose();
        }
        _clients.Clear();
        _byPeer.Clear();
        _ids = [];
        _local = null;
        _net.Flush();
        _net.Stop();
        _net.Dispose();
        _tokens?.Dispose();
        Log.LogInformation("Stopped");
    }

    /// <summary>Sends <see cref="NetEndpoint.SendBuffer"/> to one client: over the transport, or into the local inbox.</summary>
    private void SendTo(Client client, Delivery delivery)
    {
        if (!client.IsLocal)
        {
            SendPacket(_net, client.Peer, client.Seal, SendBuffer.Span, delivery, _config.MaxReliableMessageBytes);
            return;
        }
        if (delivery > Delivery.ReliableUnordered)
            throw new ArgumentOutOfRangeException(nameof(delivery), delivery, "Not a Delivery value."); // as for remote clients
        CheckLocalSize();
        if (BinaryPrimitives.ReadUInt16LittleEndian(SendBuffer.Span) >= Wire.FirstUserId) Queue(_toLocal); // engine messages don't apply
    }

    private void CheckLocalSize()
    {
        if (SendBuffer.Length > _config.MaxReliableMessageBytes)
            throw new InvalidOperationException(
                $"Message is {SendBuffer.Length} bytes, more than MaxReliableMessageBytes ({_config.MaxReliableMessageBytes}). Split it, or raise MaxReliableMessageBytes on both the server and the client.");
    }

    /// <summary>Appends <see cref="NetEndpoint.SendBuffer"/> to a local queue, length-prefixed.</summary>
    private void Queue(ByteBuffer queue)
    {
        BinaryPrimitives.WriteInt32LittleEndian(queue.Reserve(4), SendBuffer.Length);
        SendBuffer.Span.CopyTo(queue.Reserve(SendBuffer.Length));
    }

    /// <summary>Phase.First: delivers last frame's messages between the server and its local player.</summary>
    private void DeliverLocal()
    {
        if (_local != null)
        {
            Deliver(_fromLocal, Registry, _local.Id);
            if (_localInbox != null) Deliver(_toLocal, _localInbox, ConnectionId.Server);
        }
        _fromLocal.Reset();
        _toLocal.Reset();
    }

    private static void Deliver(ByteBuffer queue, MessageRegistry registry, ConnectionId sender)
    {
        var data = queue.Span;
        var pos = 0;
        while (pos < data.Length)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(data[pos..]);
            var r = new NetReader(data.Slice(pos + 4, length));
            pos += 4 + length;
            registry.ByWireId(r.ReadUInt16())!.Receive(sender, ref r);
        }
    }

    /// <summary>Connects the local player; its slot in <see cref="_accepted"/> was reserved when it was requested.</summary>
    private void AddLocal(NetUser user)
    {
        if (user.UserId != 0 && _users.TryGetValue(user.UserId, out var old))
        {
            if (_config.DuplicateUserPolicy == DuplicateUserPolicy.RejectNew)
            {
                _accepted--;
                Log.LogWarning("Local player not connected: user {User} is already connected (DuplicateUserPolicy.RejectNew)", user.UserId);
                return;
            }
            Kick(old, DisconnectCause.Local, "Signed in from another connection.");
        }
        var client = new Client(new ConnectionId(++_nextId)) { IsLocal = true, User = user, Address = "local", HasGrant = user.UserId != 0 };
        if (client.HasGrant) _users[user.UserId] = client;
        _local = client;
        foreach (var t in InputTypes) t.SetLocal(client.Id);
        AddConnected(client);
        Log.LogInformation("Local player connected as client {Id} ({Count}/{Max})", client.Id, _ids.Length, _config.MaxClients);
    }

    private void AddConnected(Client client)
    {
        _clients.Add(client.Id.Value, client);
        var ids = new ConnectionId[_ids.Length + 1]; // copy-on-write keeps spans handed out earlier valid
        _ids.CopyTo(ids, 0);
        ids[^1] = client.Id;
        _ids = ids;
        Events.ConnectedBuffer.Add(new NetConnectedEvent(client.Id));
    }

    private NetConnectResponse OnConnectRequest(NetConnectRequest request)
    {
        // Everything here runs before any per-connection state exists: a rejected request leaves nothing behind.
        // First the per-address rate limit (when the transport doesn't apply one), before parsing or any token crypto.
        if (_connectLimiter != null && !_connectLimiter.Allow(request.RemoteAddress, Now))
        {
            LogRejection(request.RemoteAddress, "too many connection attempts");
            return NetConnectResponse.Reject("Too many connection attempts; try again shortly.", leaveNoTrace: true);
        }
        // A transport that hands out a peer id that is still in use: never let it alias a live client.
        if (_byPeer.ContainsKey(request.Peer.Id))
        {
            LogRejection(request.RemoteAddress, $"the transport reused peer id {request.Peer.Id}, which is still connected");
            return NetConnectResponse.Reject("Duplicate connection.", leaveNoTrace: true);
        }
        var reason = Handshake.TryRead(request.Data, out var hs, out var token);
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
            LogRejection(request.RemoteAddress, detail ?? reason);
            // With tokens: no per-connection state at all for a rejection (the transport rejects without a peer).
            return NetConnectResponse.Reject(reason, leaveNoTrace: _tokens != null);
        }

        var user = default(NetUser);
        NetSessionKeys? keys = null;
        if (grant != null)
        {
            _tokens!.Consume(grant, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            WarnOnReplayEvictions();
            user = new NetUser(grant.UserId, grant.UserData);
            if (_users.TryGetValue(grant.UserId, out var old))
                Kick(old, DisconnectCause.Local, "Signed in from another connection.");
            // A fresh salt per session (D-024): a restarted server that lost its replay cache never reuses keys.
            keys = new NetSessionKeys(grant.ClientToServerKey, grant.ServerToClientKey).WithServerSalt(SessionKeys.NewSalt());
        }

        var client = new Client(new ConnectionId(++_nextId))
        {
            User = user,
            HasGrant = grant != null,
            Peer = request.Peer,
            Address = request.RemoteAddress,
            // A transport that doesn't secure sessions itself: the engine seals every message instead.
            Seal = keys != null && !_net.SecuresSessions ? new MessageSeal(keys, isServer: true) : null,
            Salt = keys != null && !_net.SecuresSessions ? keys.SaltArray : null,
        };
        _accepted++;
        if (grant != null) _users[grant.UserId] = client;
        _byPeer[request.Peer.Id] = client;
        // A securing transport registers the session before accepting, so its accept packet is already sealed.
        return NetConnectResponse.Accept(_net.SecuresSessions ? keys : null);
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
    private void LogRejection(string endPoint, string reason)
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

    private void OnConnected(TransportPeer peer)
    {
        if (!_byPeer.TryGetValue(peer.Id, out var client) || client.Gone || _clients.ContainsKey(client.Id.Value)) return;
        AddConnected(client);
        _remote++;

        if (client.Salt != null)
        {
            // The engine seals this session: the client needs the salt, in the clear, before it can open anything.
            Span<byte> salt = stackalloc byte[1 + SessionKeys.SaltSize];
            salt[0] = Wire.SaltMarker;
            client.Salt.CopyTo(salt[1..]);
            _net.Send(client.Peer, salt, Delivery.ReliableOrdered, 0);
        }
        var w = BeginEngineMessage(Wire.Welcome);
        w.Write(client.Id.Value);
        SendTo(client, Delivery.ReliableOrdered);

        Log.LogInformation("Client {Id} connected from {Endpoint} ({Count}/{Max})", client.Id, client.Address, _ids.Length, _config.MaxClients);
    }

    private void OnDisconnected(TransportPeer peer, DisconnectCause cause, string reason)
    {
        if (!_byPeer.TryGetValue(peer.Id, out var client) || client.Gone) return; // kicked locally: already reported
        if (reason.Length == 0) reason = DefaultReason(cause, server: true);
        Remove(client);
        Events.DisconnectedBuffer.Add(new NetDisconnectedEvent(client.Id, cause, reason));
        Log.LogInformation("Client {Id} disconnected: {Cause} ({Reason})", client.Id, cause, reason);
    }

    private void OnReceive(TransportPeer peer, ReadOnlySpan<byte> data)
    {
        if (!_byPeer.TryGetValue(peer.Id, out var client) || client.Gone || !_clients.ContainsKey(client.Id.Value)) return;
        if (client.Seal != null)
        {
            if (!client.Seal.TryOpen(data, OpenBuffer)) return; // forged, tampered with or replayed
            data = OpenBuffer.Span;
        }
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
    /// Shortens client-supplied text echoed in a rejection, so the reason fits the single packet a transport may allow
    /// for it (LiteNetLib silently drops a longer one, and the client sees no reason at all).
    /// </summary>
    private static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : string.Concat(text.AsSpan(0, maxChars), "...");

    private void Kick(Client client, DisconnectCause cause, string reason)
    {
        Remove(client);
        if (!client.IsLocal) _net.Disconnect(client.Peer, reason);
        DeferDisconnectEvent(new NetDisconnectedEvent(client.Id, cause, reason));
        Log.LogInformation("Disconnected client {Id}: {Reason}", client.Id, reason);
    }

    private void Remove(Client client)
    {
        if (client.Gone) return; // already removed: never count a client out twice
        client.Gone = true;
        _accepted--;
        if (client.IsLocal)
        {
            _local = null;
            // Undelivered messages belong to this connection: a later local player (a new connection) must not get them.
            _fromLocal.Reset();
            _toLocal.Reset();
            foreach (var t in InputTypes) t.SetLocal(ConnectionId.None);
        }
        else
        {
            _byPeer.Remove(client.Peer.Id);
        }
        client.Seal?.Dispose();
        if (client.HasGrant && _users.TryGetValue(client.User.UserId, out var current) && current == client)
            _users.Remove(client.User.UserId);
        if (!_clients.Remove(client.Id.Value)) return;
        if (!client.IsLocal) _remote--;
        foreach (var t in InputTypes) t.Remove(client.Id);
        var ids = new ConnectionId[_ids.Length - 1];
        var j = 0;
        foreach (var id in _ids)
            if (id != client.Id) ids[j++] = id;
        _ids = ids;
    }

    /// <summary>Routes the transport's events to the server's private handlers.</summary>
    private sealed class Listener(NetServer server) : INetTransportListener
    {
        public NetConnectResponse OnConnectRequest(NetConnectRequest request) => server.OnConnectRequest(request);

        public void OnConnected(TransportPeer peer) => server.OnConnected(peer);

        public void OnDisconnected(TransportPeer peer, DisconnectCause cause, string reason) => server.OnDisconnected(peer, cause, reason);

        public void OnReceive(TransportPeer peer, ReadOnlySpan<byte> data, Delivery delivery, byte channel) => server.OnReceive(peer, data);
    }

    /// <summary>Per-connection state.</summary>
    private sealed class Client(ConnectionId id)
    {
        public readonly ConnectionId Id = id;
        public TransportPeer Peer;
        public string Address = "";
        public MessageSeal? Seal;
        public byte[]? Salt; // with Seal: the server salt to send before the welcome
        public bool IsLocal;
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
