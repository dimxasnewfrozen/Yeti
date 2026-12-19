using System.Runtime.CompilerServices;

namespace Yeti.Net;

/// <summary>
/// The client's outgoing input command of type <typeparamref name="TCommand"/>. A resource added on the client by
/// <see cref="NetEndpoint.RegisterInput{TCommand}"/>.
/// </summary>
/// <remarks>
/// Write this tick's command into <see cref="Current"/> from a <see cref="Phase.FixedUpdate"/> system (e.g. at
/// <see cref="SystemOrder.BeforePhysics"/>, reading <c>InputAction</c>s). At the end of every fixed step
/// (<see cref="SystemOrder.Final"/>) the engine stamps <see cref="Current"/> with the client's tick and sends it,
/// together with the previous <see cref="NetClientConfig.InputRedundancy"/> − 1 commands, unreliably, so a lost
/// packet is covered by the next one. <see cref="Current"/> keeps its value between ticks. Nothing is sent while
/// the client isn't connected.
/// </remarks>
public sealed class NetInput<TCommand> where TCommand : unmanaged
{
    private TCommand _current;

    internal NetInput() { }

    /// <summary>The command for the current fixed tick. Assign it, or modify fields in place.</summary>
    public ref TCommand Current => ref _current;

    /// <summary>The client tick the latest command was sent with (the client's <see cref="Time.FixedTick"/>).</summary>
    public long LastSentTick { get; internal set; }
}

/// <summary>
/// The input commands of type <typeparamref name="TCommand"/> the server applies this fixed tick, per client. A
/// resource added on the server by <see cref="NetEndpoint.RegisterInput{TCommand}"/>.
/// </summary>
/// <remarks>
/// <para>
/// Commands received in <see cref="Phase.First"/> are queued per client in tick order (stale and duplicate commands
/// are dropped). At the start of every server fixed step (<see cref="SystemOrder.Engine"/>) each client advances by
/// one command: <b>the oldest command not yet applied</b>. If a client has nothing new (a late or lost packet), its
/// last command is repeated; if more than <see cref="MaxBuffered"/> commands are waiting after that (a burst after a
/// hitch), the older ones are skipped so input latency stays low. The command for the tick being simulated is then
/// readable from any fixed system through <see cref="TryGet(ConnectionId, out TCommand)"/> or
/// <see cref="TryGet(Entity, out TCommand)"/>.
/// </para>
/// <para>
/// Client and server ticks aren't aligned: a command's tick only orders commands, it doesn't name a server tick. A
/// command typically takes effect on the first server tick after it arrives, so its latency is about half the
/// round trip plus up to one tick.
/// </para>
/// </remarks>
public sealed class ServerInputs<TCommand> where TCommand : unmanaged
{
    private readonly Dictionary<int, InputQueue<TCommand>> _queues = new();
    internal long Repeats;
    internal long Skips;

    internal ServerInputs() { }

    /// <summary>Host mode: the local player's connection; its command is <see cref="LocalInput"/>'s current one.</summary>
    internal ConnectionId Local;

    /// <summary>Host mode: the app's own outgoing command, read live for <see cref="Local"/>.</summary>
    internal NetInput<TCommand>? LocalInput;

    /// <summary>Commands kept waiting at most after advancing; older ones are skipped. Default 2; 0 or more.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Set to a negative value.</exception>
    public int MaxBuffered
    {
        get => _maxBuffered;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxBuffered = value;
        }
    }

    private int _maxBuffered = 2;

    /// <summary>
    /// The command <paramref name="connection"/> applies on the current fixed tick. False if it hasn't sent any yet
    /// (or isn't connected); <paramref name="command"/> is then default. For a host's local player
    /// (<see cref="NetServer.LocalConnection"/>) it is the app's own <see cref="NetInput{TCommand}.Current"/>, live.
    /// </summary>
    public bool TryGet(ConnectionId connection, out TCommand command)
    {
        if (LocalInput != null && connection == Local && connection.IsClient)
        {
            command = LocalInput.Current;
            return true;
        }
        if (_queues.TryGetValue(connection.Value, out var q) && q.HasCurrent)
        {
            command = q.Current;
            return true;
        }
        command = default;
        return false;
    }

    /// <summary>The command of the client that owns <paramref name="entity"/> through its <see cref="NetOwner"/>.</summary>
    public bool TryGet(Entity entity, out TCommand command)
    {
        if (entity.IsAlive && entity.TryGet<NetOwner>(out var owner))
            return TryGet(owner.Owner, out command);
        command = default;
        return false;
    }

    /// <summary>
    /// Whether the current command of <paramref name="connection"/> is a repeat of the previous tick's, because no new
    /// command had arrived in time.
    /// </summary>
    public bool IsRepeated(ConnectionId connection) =>
        _queues.TryGetValue(connection.Value, out var q) && q.Repeated;

    /// <summary>The client tick of <paramref name="connection"/>'s current command; 0 before its first.</summary>
    internal uint AppliedTick(ConnectionId connection) =>
        _queues.TryGetValue(connection.Value, out var q) && q.HasCurrent ? q.CurrentTick : 0;

    internal InputQueue<TCommand> GetQueue(ConnectionId connection)
    {
        if (!_queues.TryGetValue(connection.Value, out var q))
            _queues.Add(connection.Value, q = new InputQueue<TCommand>());
        return q;
    }

    internal void Remove(ConnectionId connection) => _queues.Remove(connection.Value);

    internal void Advance()
    {
        foreach (var q in _queues.Values)
            q.Advance(MaxBuffered, ref Repeats, ref Skips);
    }
}

/// <summary>One client's queued commands of one type, in tick order.</summary>
internal sealed class InputQueue<T> where T : unmanaged
{
    private const int Capacity = 64;
    private readonly T[] _commands = new T[Capacity];
    private readonly uint[] _ticks = new uint[Capacity];
    private int _head;
    private int _count;
    private uint _lastQueuedTick;

    public T Current;
    public uint CurrentTick;
    public bool HasCurrent;
    public bool Repeated;

    public void Enqueue(uint tick, in T command)
    {
        if (tick <= _lastQueuedTick) return; // stale or duplicate
        _lastQueuedTick = tick;
        if (_count == Capacity)
        {
            _head = (_head + 1) % Capacity;
            _count--;
        }
        _commands[(_head + _count) % Capacity] = command;
        _ticks[(_head + _count) % Capacity] = tick;
        _count++;
    }

    public void Advance(int maxBuffered, ref long repeats, ref long skips)
    {
        if (_count == 0)
        {
            Repeated = HasCurrent;
            if (HasCurrent) repeats++;
            return;
        }
        Pop();
        while (_count > maxBuffered)
        {
            Pop();
            skips++;
        }
        HasCurrent = true;
        Repeated = false;
    }

    private void Pop()
    {
        Current = _commands[_head];
        CurrentTick = _ticks[_head];
        _head = (_head + 1) % Capacity;
        _count--;
    }
}

/// <summary>An input command type registered on an endpoint.</summary>
internal abstract class InputType
{
    public byte Index;
    public abstract string Signature { get; }

    /// <summary>Client: captures <c>Current</c> for <paramref name="tick"/> and writes the redundant packet.</summary>
    public abstract void WritePacket(uint tick, ByteBuffer buffer, int redundancy);

    /// <summary>Server: queues the commands of a packet for <paramref name="connection"/>.</summary>
    public abstract void Receive(ConnectionId connection, ref NetReader reader);

    public abstract void Advance();
    public abstract void Remove(ConnectionId connection);

    /// <summary>Host mode: which connection is the local player (<see cref="ConnectionId.None"/> for none).</summary>
    public abstract void SetLocal(ConnectionId connection);

    /// <summary>Server: the client tick of <paramref name="connection"/>'s command applied this tick (0 = none yet).</summary>
    public abstract uint AppliedTick(ConnectionId connection);

    /// <summary>Client: whether the command sent for <paramref name="tick"/> is still recorded.</summary>
    public abstract bool HasTick(uint tick);

    /// <summary>Client replay: remembers <c>Current</c> before a replay.</summary>
    public abstract void BeginReplay();

    /// <summary>Client replay: makes the command recorded for <paramref name="tick"/> current; false if it isn't kept.</summary>
    public abstract bool ReplayTick(uint tick);

    /// <summary>Client replay: puts back the <c>Current</c> remembered by <see cref="BeginReplay"/>.</summary>
    public abstract void EndReplay();
    public abstract long Repeats { get; }
    public abstract long Skips { get; }
}

/// <summary>The ring of recent commands of type <typeparamref name="T"/>, sent with redundancy and replayed for prediction.</summary>
/// <param name="history">Commands recorded (client: <see cref="NetClientConfig.PredictionHistory"/>), at least the redundancy.</param>
internal sealed class InputType<T>(int history) : InputType where T : unmanaged
{
    private readonly uint _historyLength = (uint)history;
    private readonly T[] _history = new T[history];
    private readonly uint[] _historyTicks = new uint[history];
    private T _saved;

    public NetInput<T>? Client;
    public ServerInputs<T>? Server;

    public override string Signature => $"input:{typeof(T).FullName}:{Unsafe.SizeOf<T>()}";

    public override void WritePacket(uint tick, ByteBuffer buffer, int redundancy)
    {
        _history[tick % _historyLength] = Client!.Current;
        _historyTicks[tick % _historyLength] = tick;
        Client.LastSentTick = tick;

        var n = 0;
        while (n < redundancy && n < tick && _historyTicks[(tick - (uint)n) % _historyLength] == tick - (uint)n) n++;
        var w = new NetWriter(buffer);
        w.Write(Wire.Input);
        w.Write(Index);
        w.Write(tick);
        w.Write((byte)n);
        for (var i = n - 1; i >= 0; i--) // oldest first
            w.WriteUnmanaged(in _history[(tick - (uint)i) % _historyLength]);
    }

    public override void Receive(ConnectionId connection, ref NetReader reader)
    {
        var newest = reader.ReadUInt32();
        var n = reader.ReadByte();
        var queue = Server!.GetQueue(connection);
        for (var i = n - 1; i >= 0; i--)
        {
            var command = reader.ReadUnmanaged<T>();
            queue.Enqueue(newest - (uint)i, in command);
        }
    }

    public bool TryGetCommand(Entity entity, out T command)
    {
        if (Server != null) return Server.TryGet(entity, out command);
        if (Client != null && entity.IsAlive && entity.HasTag<LocallyOwned>())
        {
            command = Client.Current;
            return true;
        }
        command = default;
        return false;
    }

    public override void Advance() => Server!.Advance();

    public override void Remove(ConnectionId connection) => Server!.Remove(connection);

    public override void SetLocal(ConnectionId connection)
    {
        if (Server != null) Server.Local = connection;
    }

    public override uint AppliedTick(ConnectionId connection) => Server?.AppliedTick(connection) ?? 0;

    public override bool HasTick(uint tick) => _historyTicks[tick % _historyLength] == tick;

    public override void BeginReplay() => _saved = Client!.Current;

    public override bool ReplayTick(uint tick)
    {
        if (_historyTicks[tick % _historyLength] != tick) return false;
        Client!.Current = _history[tick % _historyLength];
        return true;
    }

    public override void EndReplay() => Client!.Current = _saved;

    public override long Repeats => Server?.Repeats ?? 0;

    public override long Skips => Server?.Skips ?? 0;
}
