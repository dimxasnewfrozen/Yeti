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
    private protected readonly ILogger Log;
    private protected readonly App App;
    private protected readonly double FixedHz;

    internal readonly List<ReplicatedType> ReplicatedTypes = new();
    internal readonly List<InputType> InputTypes = new();

    private readonly long _clockStart = Stopwatch.GetTimestamp();
    private double _statsAt = -1;
    private long _bytesIn, _bytesOut, _packetsIn, _packetsOut;
    private protected long SnapshotCount, SnapshotByteTotal, InputRepeatTotal, InputSkipTotal, ExtrapolatedTotal;
    private long _lastSnapshotCount, _lastSnapshotBytes, _lastRepeats, _lastSkips, _lastExtrapolated;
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
    /// nullables and plain structs of these). <c>Entity</c> fields travel as <see cref="NetId"/>s (the null entity if
    /// the target isn't replicated); asset handles travel as their path, sent once per client. Replicated
    /// <c>Transform2D</c>/<c>Transform3D</c> are interpolated on clients (see <see cref="NetClient"/>). Call it on
    /// both sides, in the same order as each other; the list is part of the handshake. Up to 62 types.
    /// </summary>
    /// <exception cref="InvalidOperationException">Already registered, too many types, or the network has started.</exception>
    /// <exception cref="NotSupportedException">A field has a type replication can't encode; the message names it.</exception>
    public void Replicate<T>() where T : struct, IComponent
    {
        EnsureNotLocked(typeof(T));
        if (typeof(T) == typeof(NetId) || typeof(T) == typeof(NetOwner))
            throw new InvalidOperationException($"{typeof(T).Name} is replicated automatically; don't register it.");
        foreach (var t in ReplicatedTypes)
            if (t.Type == typeof(T)) throw new InvalidOperationException($"{typeof(T).Name} is already replicated.");
        if (ReplicatedTypes.Count >= SnapshotState.MaxSlots - SnapshotState.FirstTypeSlot)
            throw new InvalidOperationException($"At most {SnapshotState.MaxSlots - SnapshotState.FirstTypeSlot} component types can be replicated.");
        Yeti.Scenes.SceneSchema.GetStruct(typeof(T)); // throws NotSupportedException naming an unsupported field
        ReplicatedTypes.Add(new ReplicatedType<T> { Slot = SnapshotState.FirstTypeSlot + ReplicatedTypes.Count });
    }

    /// <summary>
    /// Registers an input command type. On the client this adds the <see cref="NetInput{TCommand}"/> resource (write
    /// each fixed tick's command into it); on the server, <see cref="ServerInputs{TCommand}"/> (read each client's
    /// command for the tick being simulated). Call it on both sides, in the same order; it is part of the handshake.
    /// </summary>
    /// <exception cref="InvalidOperationException">Already registered, too many types, or the network has started.</exception>
    public void RegisterInput<TCommand>() where TCommand : unmanaged
    {
        EnsureNotLocked(typeof(TCommand));
        foreach (var t in InputTypes)
            if (t is InputType<TCommand>) throw new InvalidOperationException($"{typeof(TCommand).Name} is already registered as an input.");
        if (InputTypes.Count >= byte.MaxValue) throw new InvalidOperationException("Too many input types.");
        var type = new InputType<TCommand> { Index = (byte)InputTypes.Count };
        if (IsServer) type.Server = App.Resources.Insert(new ServerInputs<TCommand>());
        else type.Client = App.Resources.Insert(new NetInput<TCommand>());
        InputTypes.Add(type);
    }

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
    internal double Now => Stopwatch.GetElapsedTime(_clockStart).TotalSeconds;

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
        Stats.ReplicatedEntities = entities;
        (_bytesIn, _bytesOut, _packetsIn, _packetsOut) = (bytesIn, bytesOut, packetsIn, packetsOut);
        (_lastSnapshotCount, _lastSnapshotBytes, _lastRepeats, _lastSkips, _lastExtrapolated) =
            (SnapshotCount, SnapshotByteTotal, InputRepeatTotal, InputSkipTotal, ExtrapolatedTotal);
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
