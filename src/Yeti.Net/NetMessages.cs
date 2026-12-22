using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Yeti.Net;

/// <summary>A received message and who sent it. Returned by <see cref="NetEndpoint.Received{T}"/>.</summary>
/// <typeparam name="T">The message type.</typeparam>
public readonly struct NetMessage<T> where T : struct
{
    /// <summary>The sending client on the server; <see cref="ConnectionId.Server"/> on a client.</summary>
    public readonly ConnectionId Sender;

    /// <summary>The message as received.</summary>
    public readonly T Message;

    internal NetMessage(ConnectionId sender, in T message)
    {
        Sender = sender;
        Message = message;
    }
}

/// <summary>Writes a message of type <typeparamref name="T"/> for a custom-serialized message type.</summary>
public delegate void NetMessageWriter<T>(ref NetWriter writer, in T message) where T : struct;

/// <summary>Reads a message of type <typeparamref name="T"/> for a custom-serialized message type.</summary>
public delegate void NetMessageReader<T>(ref NetReader reader, out T message) where T : struct;

/// <summary>
/// Writes a replicated component of type <typeparamref name="T"/> for
/// <see cref="NetEndpoint.Replicate{T}(NetComponentWriter{T}, NetComponentReader{T})"/>. Equal values must produce equal bytes.
/// </summary>
public delegate void NetComponentWriter<T>(ref NetWriter writer, in T component) where T : struct, IComponent;

/// <summary>
/// Reads a replicated component of type <typeparamref name="T"/> written by its <see cref="NetComponentWriter{T}"/>,
/// consuming exactly the bytes it wrote.
/// </summary>
public delegate void NetComponentReader<T>(ref NetReader reader, out T component) where T : struct, IComponent;

/// <summary>A process-wide small integer per message type, for array lookups without hashing.</summary>
internal static class MessageTypeIndex
{
    private static int _next;
    public static int Next() => Interlocked.Increment(ref _next) - 1;
}

/// <summary>A process-wide index per message type, for lookups without a dictionary.</summary>
internal static class MessageTypeIndex<T>
{
    public static readonly int Value = MessageTypeIndex.Next();
}

/// <summary>One registered message type: its wire id, serializer and this frame's receive queue.</summary>
internal abstract class MessageType
{
    public ushort WireId;

    /// <summary>A stable string folded into the registry hash: the type name and, for blittable types, the size.</summary>
    public abstract string Signature { get; }

    public abstract void Clear();

    /// <summary>Reads one message from <paramref name="reader"/> and appends it to the queue.</summary>
    public abstract void Receive(ConnectionId sender, ref NetReader reader);

    /// <summary>The same type with its own, empty queue (a host's local inbox).</summary>
    public abstract MessageType Clone();

    /// <summary>Adds this type to <paramref name="registry"/> (typed, so the registry can index it).</summary>
    public abstract void AddTo(MessageRegistry registry);
}

/// <summary>A registered message type and the messages of it received this frame.</summary>
internal abstract class MessageType<T> : MessageType where T : struct
{
    private NetMessage<T>[] _items = new NetMessage<T>[8];
    private int _count;

    public ReadOnlySpan<NetMessage<T>> Span => new(_items, 0, _count);

    public override void AddTo(MessageRegistry registry) => registry.Add(this);

    public abstract void Write(ref NetWriter writer, in T message);

    protected abstract void Read(ref NetReader reader, out T message);

    public override void Receive(ConnectionId sender, ref NetReader reader)
    {
        Read(ref reader, out var message);
        if (reader.Remaining != 0)
            throw new InvalidDataException($"{typeof(T).Name} message has {reader.Remaining} trailing bytes.");
        if (_count == _items.Length)
            Array.Resize(ref _items, _items.Length * 2);
        _items[_count++] = new NetMessage<T>(sender, message);
    }

    public override void Clear()
    {
        if (_count == 0) return;
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            Array.Clear(_items, 0, _count);
        _count = 0;
    }
}

/// <summary>A message sent as its bytes in memory.</summary>
internal sealed class BlittableMessageType<T> : MessageType<T> where T : unmanaged
{
    public override string Signature => $"{typeof(T).FullName}:{Unsafe.SizeOf<T>()}";

    public override void Write(ref NetWriter writer, in T message) => writer.WriteUnmanaged(in message);

    public override MessageType Clone() => new BlittableMessageType<T>();

    protected override void Read(ref NetReader reader, out T message) => message = reader.ReadUnmanaged<T>();
}

/// <summary>A message with its own writer and reader.</summary>
internal sealed class CustomMessageType<T>(NetMessageWriter<T> writer, NetMessageReader<T> reader) : MessageType<T>
    where T : struct
{
    public override string Signature => $"{typeof(T).FullName}:custom";

    public override void Write(ref NetWriter w, in T message) => writer(ref w, in message);

    public override MessageType Clone() => new CustomMessageType<T>(writer, reader);

    protected override void Read(ref NetReader r, out T message) => reader(ref r, out message);
}

/// <summary>The registered message types of one endpoint, in registration order.</summary>
internal sealed class MessageRegistry
{
    private readonly List<MessageType> _types = new();
    private MessageType?[] _byTypeIndex = new MessageType?[16];

    public bool Locked { get; set; }

    public int Count => _types.Count;

    public void Add<T>(MessageType<T> type) where T : struct
    {
        if (Locked)
            throw new InvalidOperationException(
                $"Can't register {typeof(T).Name}: the network has started. Register while building the app (in a plugin's Build or before Run).");
        if (Find<T>() != null)
            throw new InvalidOperationException($"Message type {typeof(T).Name} is already registered.");
        if (_types.Count >= ushort.MaxValue - Wire.FirstUserId)
            throw new InvalidOperationException("Too many message types.");
        type.WireId = (ushort)(Wire.FirstUserId + _types.Count);
        _types.Add(type);
        var index = MessageTypeIndex<T>.Value;
        if (index >= _byTypeIndex.Length)
            Array.Resize(ref _byTypeIndex, Math.Max(index + 1, _byTypeIndex.Length * 2));
        _byTypeIndex[index] = type;
    }

    public MessageType<T>? Find<T>() where T : struct
    {
        var index = MessageTypeIndex<T>.Value;
        return index < _byTypeIndex.Length ? (MessageType<T>?)_byTypeIndex[index] : null;
    }

    public MessageType<T> Get<T>() where T : struct =>
        Find<T>() ?? throw new InvalidOperationException(
            $"Message type {typeof(T).Name} isn't registered. Call RegisterMessage<{typeof(T).Name}>() on both server and client, in the same order.");

    public MessageType? ByWireId(ushort wireId)
    {
        var index = wireId - Wire.FirstUserId;
        return (uint)index < (uint)_types.Count ? _types[index] : null;
    }

    /// <summary>A registry of the same types (same wire ids) with separate, empty queues.</summary>
    public MessageRegistry CloneTypes()
    {
        var copy = new MessageRegistry();
        foreach (var t in _types) t.Clone().AddTo(copy);
        copy.Locked = true;
        return copy;
    }

    public void ClearAll()
    {
        foreach (var t in CollectionsMarshal.AsSpan(_types))
            t.Clear();
    }

    /// <summary>FNV-1a over every type's signature, in order. Both sides must compute the same value.</summary>
    public uint ComputeHash()
    {
        var hash = 2166136261u;
        foreach (var t in _types)
        {
            foreach (var c in t.Signature)
                hash = (hash ^ c) * 16777619u;
            hash = (hash ^ '|') * 16777619u;
        }
        return hash;
    }
}
