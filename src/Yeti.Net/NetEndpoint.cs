using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Yeti.Net;

/// <summary>
/// What <see cref="NetServer"/> and <see cref="NetClient"/> share: message registration and the received-message
/// queues. Both plugins also insert their endpoint under this type, so shared game code (a <c>*.Shared</c> plugin)
/// can register messages without knowing which side it runs on: <c>app.Resources.Get&lt;NetEndpoint&gt;()</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Registering messages.</b> A message is a struct registered with <see cref="RegisterMessage{T}()"/> (unmanaged
/// structs, sent as a raw memory copy) or <see cref="RegisterMessage{T}(NetMessageWriter{T}, NetMessageReader{T})"/>
/// (any struct, with a custom serializer, e.g. for strings or variable-length data). Each type's wire id is its
/// position in registration order, so <b>server and client must register the same types in the same order</b>.
/// Put registration in one shared method or plugin used by both sides. The handshake carries a hash of the
/// registered types (names, and sizes of unmanaged ones); a client whose list differs is rejected. Register while
/// building the app: the list is locked when the network starts, on the first frame.
/// </para>
/// <para>
/// <b>When messages are visible.</b> Messages are received once per frame in <see cref="Phase.First"/> (at
/// <see cref="SystemOrder.Engine"/>). <see cref="Received{T}"/> then returns that frame's messages until the next
/// frame's <see cref="Phase.First"/>, so read them in <see cref="Phase.PreUpdate"/> or <see cref="Phase.Update"/>.
/// <see cref="Phase.FixedUpdate"/> systems may see a frame's messages zero or several times (a frame runs zero or
/// several fixed steps); copy what the simulation needs into components or resources in PreUpdate instead.
/// </para>
/// <para>
/// <b>When messages are sent.</b> <c>Send</c> may be called from any phase. Messages are queued and flushed once
/// per frame at the end of <see cref="Phase.PostUpdate"/> (<see cref="SystemOrder.Final"/>), so sends from
/// gameplay, <see cref="SystemOrder.Late"/> and the render phases of the previous frame all go out together.
/// </para>
/// </remarks>
public abstract class NetEndpoint
{
    private protected readonly MessageRegistry Registry = new();
    private protected readonly ByteBuffer SendBuffer = new();
    private readonly ByteBuffer _sealBuffer = new();
    private protected readonly ByteBuffer OpenBuffer = new();
    private protected readonly ILogger Log;
    private protected readonly App App;
    private protected readonly double FixedHz;

    internal readonly List<ReplicatedType> ReplicatedTypes = new();
    internal readonly List<InputType> InputTypes = new();

    private readonly long _clockStart = Stopwatch.GetTimestamp();
    private double _statsAt = -1;
    private long _bytesIn, _bytesOut, _packetsIn, _packetsOut;
    private protected long SnapshotCount, SnapshotByteTotal, InputRepeatTotal, InputSkipTotal, ExtrapolatedTotal, CorrectionTotal;
    private long _lastSnapshotCount, _lastSnapshotBytes, _lastRepeats, _lastSkips, _lastExtrapolated, _lastCorrections;
    private readonly List<NetDisconnectedEvent> _pendingDisconnects = new();

    private protected NetEndpoint(App app, ILogger log)
    {
        App = app;
        Log = log;
        FixedHz = 1.0 / app.Time.FixedDelta;
    }

    /// <summary>Connection events of the current frame. Also available as a resource.</summary>
    public NetEvents Events { get; } = new();

    /// <summary>True on the server, false on a client.</summary>
    public abstract bool IsServer { get; }

    /// <summary>
    /// Registers an unmanaged struct as a message type, sent as a raw copy of its bytes. Fields must be plain values
    /// (numbers, bools, enums, <c>System.Numerics</c> vectors, other unmanaged structs). Register the same types in
    /// the same order on both sides.
    /// </summary>
    /// <exception cref="InvalidOperationException">Already registered, or the network has started.</exception>
    public void RegisterMessage<T>() where T : unmanaged => Registry.Add(new BlittableMessageType<T>());

    /// <summary>
    /// Registers a struct as a message type with a custom serializer, for messages with strings or variable-length
    /// data. <paramref name="write"/> and <paramref name="read"/> must mirror each other. Register the same types in
    /// the same order on both sides.
    /// </summary>
    /// <exception cref="InvalidOperationException">Already registered, or the network has started.</exception>
    public void RegisterMessage<T>(NetMessageWriter<T> write, NetMessageReader<T> read) where T : struct
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(read);
        Registry.Add(new CustomMessageType<T>(write, read));
    }

    /// <summary>
    /// Opts component type <typeparamref name="T"/> into replication: entities tagged <see cref="Replicated"/> on the
    /// server send it to clients, delta-compressed. Fields follow the scene rules (public fields not marked
    /// <c>[Transient]</c>; primitives, enums, strings, vectors, quaternions, <c>Color</c>, <c>Entity</c>, asset handles,
    /// nullables and plain structs of these; not the arrays, lists and converted values scenes also store). <c>Entity</c> fields travel as <see cref="NetId"/>s (the null entity if
    /// the target isn't replicated); asset handles travel as their path, sent once per client. Replicated
    /// <c>Transform2D</c>/<c>Transform3D</c> are interpolated on clients (see <see cref="NetClient"/>). Call it on
    /// both sides, in the same order as each other and with the same precision; the list is part of the handshake.
    /// Up to 62 types.
    /// </summary>
    /// <param name="precision">How precisely float fields travel (<see cref="NetPrecision"/>); null or
    /// <see cref="NetPrecision.Exact"/> sends them unchanged. Whatever the precision, a changed component is sent as
    /// a per-field delta against the client's last acknowledged state.</param>
    /// <exception cref="InvalidOperationException">Already registered, too many types, or the network has started.</exception>
    /// <exception cref="NotSupportedException">A field has a type replication can't encode; the message names it.</exception>
    /// <exception cref="ArgumentException"><see cref="NetPrecision.Fields"/> names a field <typeparamref name="T"/> doesn't replicate.</exception>
    public void Replicate<T>(NetPrecision? precision = null) where T : struct, IComponent
    {
        EnsureCanReplicate<T>();
        var meta = Yeti.Scenes.SceneSchema.GetStruct(typeof(T)); // throws NotSupportedException naming an unsupported field
        // Scenes also store arrays, lists and converter-written values; the field codec doesn't encode them.
        if (Yeti.Scenes.SceneSchema.FindField(meta, static v => v.Kind is Yeti.Scenes.ValueKind.Array or Yeti.Scenes.ValueKind.List or Yeti.Scenes.ValueKind.Custom) is { } field)
            throw new NotSupportedException(
                $"Replicated field {field} is an array, a list or a converter-written value, which the field codec can't encode; replicate {typeof(T).Name} with Replicate<T>(writer, reader).");
        ReplicatedTypes.Add(new ReplicatedType<T>(precision ?? NetPrecision.Exact) { Slot = SnapshotState.FirstTypeSlot + ReplicatedTypes.Count });
    }

    /// <summary>
    /// Opts component type <typeparamref name="T"/> into replication with a game-supplied serializer, for components
    /// the field-based codec can't express (collections, unions, bit-packed or versioned data). Otherwise like
    /// <see cref="Replicate{T}(NetPrecision)"/>: same order on both sides, part of the handshake.
    /// </summary>
    /// <remarks>
    /// <paramref name="write"/> must be <b>canonical</b>: equal values always produce equal bytes, because the server
    /// detects changes (and the client checks predictions) by comparing bytes. A changed component is sent whole, not
    /// as a per-field delta. <paramref name="read"/> must consume exactly what <paramref name="write"/> wrote, and
    /// replaces the whole component. Custom-coded <c>Transform2D</c>/<c>Transform3D</c> are still interpolated. Entity
    /// references and asset handles aren't translated: send your own ids.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Already registered, too many types, or the network has started.</exception>
    public void Replicate<T>(NetComponentWriter<T> write, NetComponentReader<T> read) where T : struct, IComponent
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(read);
        EnsureCanReplicate<T>();
        ReplicatedTypes.Add(new ReplicatedType<T>(write, read) { Slot = SnapshotState.FirstTypeSlot + ReplicatedTypes.Count });
    }

    private void EnsureCanReplicate<T>()
    {
        EnsureNotLocked(typeof(T));
        if (typeof(T) == typeof(NetId) || typeof(T) == typeof(NetOwner))
            throw new InvalidOperationException($"{typeof(T).Name} is replicated automatically; don't register it.");
        foreach (var t in ReplicatedTypes)
            if (t.Type == typeof(T)) throw new InvalidOperationException($"{typeof(T).Name} is already replicated.");
        if (ReplicatedTypes.Count >= SnapshotState.MaxSlots - SnapshotState.FirstTypeSlot)
            throw new InvalidOperationException($"At most {SnapshotState.MaxSlots - SnapshotState.FirstTypeSlot} component types can be replicated.");
    }

    /// <summary>
    /// Registers an input command type. On the client this adds the <see cref="NetInput{TCommand}"/> resource (write
    /// each fixed tick's command into it); on the server, <see cref="ServerInputs{TCommand}"/> (read each client's
    /// command for the tick being simulated); a server in host mode (<see cref="NetServerConfig.LocalPlayer"/>) gets
    /// both, and its local player's command is <see cref="NetInput{TCommand}.Current"/>. Call it on both sides, in the
    /// same order; it is part of the handshake.
    /// </summary>
    /// <exception cref="InvalidOperationException">Already registered, too many types, or the network has started.</exception>
    public void RegisterInput<TCommand>() where TCommand : unmanaged
    {
        EnsureNotLocked(typeof(TCommand));
        foreach (var t in InputTypes)
            if (t is InputType<TCommand>) throw new InvalidOperationException($"{typeof(TCommand).Name} is already registered as an input.");
        if (InputTypes.Count >= byte.MaxValue) throw new InvalidOperationException("Too many input types.");
        var type = new InputType<TCommand>(InputHistoryTicks) { Index = (byte)InputTypes.Count };
        if (IsServer) type.Server = App.Resources.Insert(new ServerInputs<TCommand>());
        if (!IsServer || HasLocalPlayer) type.Client = App.Resources.Insert(new NetInput<TCommand>());
        if (type.Server != null) type.Server.LocalInput = type.Client;
        InputTypes.Add(type);
    }

    /// <summary>
    /// The input command of type <typeparamref name="TCommand"/> that drives <paramref name="entity"/> on the fixed
    /// tick being simulated, so gameplay shared by server and client reads input the same way on both sides. On the
    /// server it is <see cref="ServerInputs{TCommand}.TryGet(Entity, out TCommand)"/> (the command of the entity's
    /// <see cref="NetOwner"/>). On a client it is this client's own command, <see cref="NetInput{TCommand}.Current"/>,
    /// for entities it owns (<see cref="LocallyOwned"/>), including the recorded past commands while prediction
    /// replays ticks; false for any other entity.
    /// </summary>
    /// <exception cref="InvalidOperationException"><typeparamref name="TCommand"/> isn't a registered input.</exception>
    public bool TryGetCommand<TCommand>(Entity entity, out TCommand command) where TCommand : unmanaged
    {
        foreach (var t in InputTypes)
            if (t is InputType<TCommand> typed)
                return typed.TryGetCommand(entity, out command);
        throw new InvalidOperationException($"{typeof(TCommand).Name} isn't a registered input; call RegisterInput<{typeof(TCommand).Name}>() first.");
    }

    /// <summary>
    /// Adds a <see cref="Phase.FixedUpdate"/> gameplay system that client-side prediction re-runs (see
    /// <see cref="Predicted"/>). On the server it is an ordinary fixed system. On a client its query is restricted
    /// to entities tagged <see cref="Predicted"/>, and the system runs
    /// every fixed tick and again for each tick replayed after a correction. Call it from shared code on both sides.
    /// </summary>
    /// <remarks>
    /// Systems added this way should touch only the predicted entities' own components (other entities aren't rewound,
    /// so changing them would apply twice on a replay), read input through <see cref="TryGetCommand{TCommand}"/>,
    /// and use <see cref="GameSystem"/>'s <c>Delta</c>. Replays run the systems in their fixed-update order; skip side
    /// effects such as sounds and particles while <see cref="IsReplaying"/>.
    /// </remarks>
    /// <param name="system">A <see cref="QuerySystem{T1}"/> (any arity), so the client can restrict it to predicted
    /// entities; it can be added only once.</param>
    /// <param name="order">Its place in <see cref="Phase.FixedUpdate"/> (<see cref="SystemOrder"/>).</param>
    /// <exception cref="ArgumentException"><paramref name="system"/> isn't a <c>QuerySystem</c>: a plain
    /// <see cref="GameSystem"/> can't be restricted to <see cref="Predicted"/> entities, and replaying it would re-run it
    /// for everything. Add it with <c>App.AddSystem</c> instead, and check <see cref="IsReplaying"/> if needed.</exception>
    public void AddPredictedSystem(GameSystem system, int order = SystemOrder.Default)
    {
        ArgumentNullException.ThrowIfNull(system);
        // Checked before adding, on both sides, so shared code fails the same way on the server and the client.
        if (!IsQuerySystem(system.GetType()))
            throw new ArgumentException(
                $"{system.GetType().Name} can't be a predicted system: only a QuerySystem<...> can be restricted to Predicted entities. Derive it from QuerySystem, or add it with App.AddSystem.",
                nameof(system));
        App.AddSystem(Phase.FixedUpdate, system, order);
        OnPredictedSystemAdded(system);
    }

    private static bool IsQuerySystem(Type? type)
    {
        for (; type != null; type = type.BaseType)
        {
            if (!type.IsGenericType) continue;
            var definition = type.GetGenericTypeDefinition();
            if (definition == typeof(QuerySystem<>) || definition == typeof(QuerySystem<,>)
                || definition == typeof(QuerySystem<,,>) || definition == typeof(QuerySystem<,,,>))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True while a client re-simulates past ticks after a prediction correction: the systems added with
    /// <see cref="AddPredictedSystem"/> then run several times in one frame, once per replayed tick, for ticks whose
    /// effects were already shown. Predicted systems should skip side effects (sounds, particles, camera shake, events
    /// to other systems) while it is true, and do only the simulation. Always false on a server.
    /// </summary>
    public bool IsReplaying { get; internal set; }

    /// <summary>
    /// While <see cref="IsReplaying"/>: the client tick (<see cref="Time.FixedTick"/> when it was first simulated) being
    /// re-simulated; <see cref="Time.FixedTick"/> itself doesn't change during a replay. 0 otherwise.
    /// </summary>
    public long ReplayTick { get; internal set; }

    /// <summary>A server in host mode (<see cref="NetServerConfig.LocalPlayer"/>): its local player writes <see cref="NetInput{TCommand}"/> too.</summary>
    private protected virtual bool HasLocalPlayer => false;

    /// <summary>Input commands recorded per type: enough for redundancy on a server, the prediction history on a client.</summary>
    private protected virtual int InputHistoryTicks => 16;

    /// <summary>The client restricts and records predicted systems; the server runs them as they are.</summary>
    private protected virtual void OnPredictedSystemAdded(GameSystem system) { }

    /// <summary>Traffic statistics, updated once per second.</summary>
    public NetStats Stats { get; } = new();

    /// <summary>Whether <typeparamref name="T"/> is a registered message type.</summary>
    public bool IsMessageRegistered<T>() where T : struct => Registry.Find<T>() != null;

    /// <summary>
    /// The messages of type <typeparamref name="T"/> received this frame, in arrival order, with their senders.
    /// Valid until the next frame's <see cref="Phase.First"/>; don't keep the span.
    /// </summary>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> isn't registered.</exception>
    public ReadOnlySpan<NetMessage<T>> Received<T>() where T : struct => Registry.Get<T>().Span;

    /// <summary>Seconds on this endpoint's monotonic clock (wall time, unaffected by pausing or time scale).</summary>
    internal double Now => Clock?.Invoke() ?? Stopwatch.GetElapsedTime(_clockStart).TotalSeconds;

    /// <summary>
    /// Replaces the wall clock behind <see cref="Now"/> (seconds, monotonic), for deterministic simulation in tests;
    /// null uses the wall clock. Set it before the first frame. The transport's clock follows it.
    /// </summary>
    internal Func<double>? Clock;

    private void EnsureNotLocked(Type type)
    {
        if (Registry.Locked)
            throw new InvalidOperationException(
                $"Can't register {type.Name}: the network has started. Register while building the app (in a plugin's Build or before Run).");
    }

    /// <summary>The handshake hash over messages, replicated types and inputs, in registration order.</summary>
    internal uint ProtocolHash()
    {
        var hash = Registry.ComputeHash();
        foreach (var t in ReplicatedTypes) hash = Fnv(hash, t.Signature);
        foreach (var t in InputTypes) hash = Fnv(hash, t.Signature);
        return hash;
    }

    internal int ProtocolCount => Registry.Count + ReplicatedTypes.Count + InputTypes.Count;

    private static uint Fnv(uint hash, string s)
    {
        foreach (var c in s) hash = (hash ^ c) * 16777619u;
        return (hash ^ '|') * 16777619u;
    }

    /// <summary>Updates <see cref="Stats"/> once per second from the transport's cumulative counters.</summary>
    private protected void UpdateStats(long bytesIn, long bytesOut, long packetsIn, long packetsOut, int entities)
    {
        var now = Now;
        if (_statsAt < 0)
        {
            _statsAt = now;
            (_bytesIn, _bytesOut, _packetsIn, _packetsOut) = (bytesIn, bytesOut, packetsIn, packetsOut);
            return;
        }
        var dt = now - _statsAt;
        if (dt < 1) return;
        Stats.BytesInPerSecond = (bytesIn - _bytesIn) / dt;
        Stats.BytesOutPerSecond = (bytesOut - _bytesOut) / dt;
        Stats.PacketsInPerSecond = (packetsIn - _packetsIn) / dt;
        Stats.PacketsOutPerSecond = (packetsOut - _packetsOut) / dt;
        var snapshots = SnapshotCount - _lastSnapshotCount;
        Stats.SnapshotsPerSecond = snapshots / dt;
        Stats.AverageSnapshotBytes = snapshots > 0 ? (double)(SnapshotByteTotal - _lastSnapshotBytes) / snapshots : 0;
        Stats.InputRepeatsPerSecond = (InputRepeatTotal - _lastRepeats) / dt;
        Stats.InputSkipsPerSecond = (InputSkipTotal - _lastSkips) / dt;
        Stats.ExtrapolatedFramesPerSecond = (ExtrapolatedTotal - _lastExtrapolated) / dt;
        Stats.PredictionCorrectionsPerSecond = (CorrectionTotal - _lastCorrections) / dt;
        Stats.ReplicatedEntities = entities;
        (_bytesIn, _bytesOut, _packetsIn, _packetsOut) = (bytesIn, bytesOut, packetsIn, packetsOut);
        (_lastSnapshotCount, _lastSnapshotBytes, _lastRepeats, _lastSkips, _lastExtrapolated, _lastCorrections) =
            (SnapshotCount, SnapshotByteTotal, InputRepeatTotal, InputSkipTotal, ExtrapolatedTotal, CorrectionTotal);
        _statsAt = now;
    }

    /// <summary>Start of the frame: clears last frame's events and messages and reports deferred local disconnects.</summary>
    private protected void BeginFrame()
    {
        Events.Clear();
        Registry.ClearAll();
        foreach (var e in _pendingDisconnects)
            Events.DisconnectedBuffer.Add(e);
        _pendingDisconnects.Clear();
    }

    /// <summary>Reports a locally initiated disconnect at the start of the next frame.</summary>
    private protected void DeferDisconnectEvent(in NetDisconnectedEvent e) => _pendingDisconnects.Add(e);

    /// <summary>
    /// Sends one packet over <paramref name="net"/>, sealing it when the session is secured by the engine
    /// (<paramref name="seal"/>), after checking the size limits with a clear message.
    /// </summary>
    private protected void SendPacket(INetTransport net, TransportPeer peer, MessageSeal? seal, ReadOnlySpan<byte> data, Delivery delivery, int maxReliableBytes)
    {
        if (delivery > Delivery.ReliableUnordered)
            throw new ArgumentOutOfRangeException(nameof(delivery), delivery, "Not a Delivery value.");
        if (delivery is Delivery.Unreliable or Delivery.UnreliableSequenced)
        {
            var max = MaxUnreliable(net, peer, seal);
            if (data.Length > max)
                throw new InvalidOperationException(
                    $"Message is {data.Length} bytes, more than the {max} bytes an unreliable packet can carry. Use a reliable delivery for large messages.");
        }
        else if (data.Length > maxReliableBytes)
        {
            throw new InvalidOperationException(
                $"Message is {data.Length} bytes, more than MaxReliableMessageBytes ({maxReliableBytes}). Split it, or raise MaxReliableMessageBytes on both the server and the client.");
        }
        if (seal != null)
        {
            seal.Seal(data, delivery, _sealBuffer);
            data = _sealBuffer.Span;
        }
        net.Send(peer, data, delivery, 0);
    }

    /// <summary>The largest unreliable payload to <paramref name="peer"/>, after the engine's seal if any.</summary>
    private protected static int MaxUnreliable(INetTransport net, TransportPeer peer, MessageSeal? seal) =>
        net.GetMaxUnreliableSize(peer) - (seal != null ? MessageSeal.Overhead : 0);

    /// <summary>The transport factory of a config, or the default <see cref="UdpTransport"/>.</summary>
    private protected INetTransport CreateTransport(Func<NetTransportSettings, INetTransport>? factory, NetTransportSettings settings) =>
        (factory ?? (static s => new UdpTransport(s)))(settings with { Clock = () => Now })
        ?? throw new InvalidOperationException("The transport factory returned null.");

    /// <summary>Writes a registered message, header included, into <see cref="SendBuffer"/>.</summary>
    private protected void Serialize<T>(in T message) where T : struct
    {
        var type = Registry.Get<T>();
        SendBuffer.Reset();
        var writer = new NetWriter(SendBuffer);
        writer.Write(type.WireId);
        type.Write(ref writer, in message);
    }

    /// <summary>Starts an engine message with id <paramref name="wireId"/> in <see cref="SendBuffer"/>.</summary>
    private protected NetWriter BeginEngineMessage(ushort wireId)
    {
        SendBuffer.Reset();
        var writer = new NetWriter(SendBuffer);
        writer.Write(wireId);
        return writer;
    }

    /// <summary>Reads a user message into its queue. Returns false if the id is unknown.</summary>
    private protected bool ReceiveUserMessage(ushort wireId, ConnectionId sender, ref NetReader reader)
    {
        var type = Registry.ByWireId(wireId);
        if (type == null) return false;
        type.Receive(sender, ref reader);
        return true;
    }

    private protected static string DefaultReason(DisconnectCause cause, bool server) => cause switch
    {
        DisconnectCause.Local => server ? "Disconnected by the server." : "Disconnected by the client.",
        DisconnectCause.Remote => server ? "The client disconnected." : "The server closed the connection.",
        DisconnectCause.Rejected => "The server rejected the connection.",
        DisconnectCause.Timeout => "Connection timed out.",
        DisconnectCause.ConnectionFailed => "Couldn't reach the server.",
        DisconnectCause.Error => "Network error.",
        _ => "",
    };

    /// <summary>Stops the network politely. Called on app shutdown.</summary>
    internal abstract void Shutdown();

    /// <summary>Called by the First system: receive and process this frame's network input.</summary>
    internal abstract void Poll();

    /// <summary>Called by the PostUpdate system: send engine messages and flush.</summary>
    internal abstract void Flush();
}

/// <summary>Polls the network once per frame in <see cref="Phase.First"/>.</summary>
internal sealed class NetReceiveSystem(NetEndpoint endpoint) : GameSystem
{
    protected override void OnUpdate() => endpoint.Poll();
}

/// <summary>Flushes the network once per frame at the end of <see cref="Phase.PostUpdate"/>.</summary>
internal sealed class NetSendSystem(NetEndpoint endpoint) : GameSystem
{
    protected override void OnUpdate() => endpoint.Flush();
}
