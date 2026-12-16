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

    private readonly long _clockStart = Stopwatch.GetTimestamp();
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
