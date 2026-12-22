namespace Yeti.Backend;

/// <summary>
/// Where a v2 shader finds one record (M23 A6c; M23b B0a): its bytes in the frame ring, which the full tier binds as the
/// draw's uniform record (<see cref="ICommandListV2.SetDrawRecord"/>: set 2, a dynamic offset, read by the vertex and
/// fragment stages through the uniform path), and their GPU address, which stages without that binding (task, mesh,
/// compute) read through a buffer reference named by push-constant words 0–1 (<see cref="Push"/>).
/// </summary>
/// <param name="Slice">The record's bytes: its ring chunk, its offset (a multiple of <see cref="RecordArena.UniformAlignment"/>) and its size.</param>
/// <param name="Address">The record's GPU address (the chunk's buffer device address plus the offset; 0 where the device has none).</param>
internal readonly record struct RecordRef(BufferSlice Slice, ulong Address)
{
    /// <summary>No record.</summary>
    public static RecordRef None => default;

    /// <summary>Whether this names a record.</summary>
    public bool IsValid => !Slice.Buffer.IsNull;

    /// <summary>Writes the record's address into push-constant words 0 (low) and 1 (high) of <paramref name="words"/>.</summary>
    public void Push(Span<uint> words)
    {
        words[0] = (uint)Address;
        words[1] = (uint)(Address >> 32);
    }
}

/// <summary>
/// A per-frame arena of records carved from the frame ring (M23 A6c, D-077 A6 answer 2; M23b B0a): the per-draw records
/// of v2 draws. Each slice is a <see cref="ICommandList.Transient"/> allocation with the <see cref="BufferUsage.Uniform"/>
/// and <see cref="BufferUsage.Storage"/> usages, so the GPU reads the ring directly, as a uniform record at a dynamic offset
/// (vertex and fragment stages) or through its address (<see cref="RecordRef"/>). Records start on a multiple of
/// <see cref="UniformAlignment"/>, the largest <c>minUniformBufferOffsetAlignment</c> Vulkan allows, so the records'
/// layout doesn't depend on the GPU. A slice holds <see cref="RecordsPerSlice"/> records; the next one is taken when it is
/// full, and a new frame starts over. The command list must give its slices' memory back (<see cref="ITransientMemory"/>).
/// Main thread only; a steady frame allocates nothing.
/// </summary>
/// <remarks>
/// The ring is mapped memory the GPU reads directly, often write-combined: build a record in CPU memory and copy it in
/// once (<see cref="Write"/>), rather than writing the ring member by member (scattered partial writes there cost several
/// times a sequential copy). Only the record's own bytes are copied; the padding up to <see cref="Stride"/> stays unwritten.
/// </remarks>
internal sealed class RecordArena
{
    /// <summary>The alignment of every record: 256, Vulkan's largest allowed <c>minUniformBufferOffsetAlignment</c>.</summary>
    public const int UniformAlignment = 256;

    private BufferSlice _slice;
    private ulong _address;
    private int _skip, _used, _capacity;
    private long _frame = -1;
    private ICommandList? _list;

    /// <summary>Makes an arena of <paramref name="size"/>-byte records (a multiple of 16: std430 structs).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> isn't a positive multiple of 16, or <paramref name="recordsPerSlice"/> isn't positive.</exception>
    public RecordArena(int size, int recordsPerSlice = 256)
    {
        if (size <= 0 || size % 16 != 0) throw new ArgumentOutOfRangeException(nameof(size), size, "Records are std430 structs: a positive multiple of 16 bytes.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordsPerSlice);
        Size = size;
        Stride = Align(size, UniformAlignment);
        RecordsPerSlice = recordsPerSlice;
    }

    /// <summary>The bytes of one record.</summary>
    public int Size { get; }

    /// <summary>The distance between records: <see cref="Size"/> rounded up to <see cref="UniformAlignment"/>.</summary>
    public int Stride { get; }

    /// <summary>The records one ring slice holds.</summary>
    public int RecordsPerSlice { get; }

    /// <summary>Ring slices taken this frame (tests, stats).</summary>
    public int Slices { get; private set; }

    /// <summary>Records written this frame (tests, stats).</summary>
    public int Count { get; private set; }

    /// <summary>
    /// The bytes skipped at the start of a slice at byte <paramref name="offset"/> of its chunk so its first record starts
    /// on a multiple of <see cref="UniformAlignment"/>. Pure.
    /// </summary>
    public static int Skip(int offset) => Align(offset, UniformAlignment) - offset;

    private static int Align(int value, int alignment) => (value + alignment - 1) / alignment * alignment;

    /// <summary>
    /// Writes <paramref name="record"/> (<see cref="Size"/> bytes, built in CPU memory) as a new record for this frame on
    /// <paramref name="cmd"/>, in one sequential copy, and returns its reference. <paramref name="frame"/> is the device's
    /// frame number (<see cref="IGpuDevice.Frame"/>): the ring starts over each frame, and so does the arena.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="record"/> isn't one record long.</exception>
    public RecordRef Write(ICommandList cmd, IGpuDevice2 device, long frame, ReadOnlySpan<byte> record)
    {
        if (record.Length != Size) throw new ArgumentException($"A record is {Size} bytes; got {record.Length}.", nameof(record));
        var r = Next(cmd, device, frame, out var data);
        record.CopyTo(data);
        return r;
    }

    /// <summary>
    /// A new record for this frame on <paramref name="cmd"/>: its reference and its zeroed bytes to fill (the ring memory
    /// the GPU reads once the frame is submitted; prefer <see cref="Write"/> on a hot path). <paramref name="frame"/> is the
    /// device's frame number (<see cref="IGpuDevice.Frame"/>): the ring starts over each frame, and so does the arena.
    /// </summary>
    /// <exception cref="InvalidOperationException"><paramref name="cmd"/> can't give its transient memory back.</exception>
    public RecordRef Allocate(ICommandList cmd, IGpuDevice2 device, long frame, out Span<byte> data)
    {
        var r = Next(cmd, device, frame, out data);
        data.Clear();
        return r;
    }

    private RecordRef Next(ICommandList cmd, IGpuDevice2 device, long frame, out Span<byte> data)
    {
        if (frame != _frame || !ReferenceEquals(cmd, _list))
        {
            _frame = frame;
            _list = cmd;
            _used = _capacity = 0;
            Slices = Count = 0;
        }
        if (cmd is not ITransientMemory memory) throw new InvalidOperationException("A record arena needs a command list that gives its transient memory back (ITransientMemory).");
        if (_used == _capacity) Take(cmd, device);
        var offset = _skip + _used * Stride;
        data = memory.TransientData(_slice).Slice(offset, Size);
        Count++;
        _used++;
        return new RecordRef(new BufferSlice(_slice.Buffer, _slice.Offset + offset, Size), _address == 0 ? 0 : _address + (ulong)offset);
    }

    private void Take(ICommandList cmd, IGpuDevice2 device)
    {
        // One alignment's extra bytes, so the first record can start on a multiple of it whatever the slice's offset.
        _slice = cmd.Transient(Stride * RecordsPerSlice + UniformAlignment, BufferUsage.Uniform | BufferUsage.Storage, out _);
        var address = device.DeviceAddressOf(_slice.Buffer);
        _address = address == 0 ? 0 : address + (ulong)_slice.Offset;
        _skip = Skip(_slice.Offset);
        _used = 0;
        _capacity = RecordsPerSlice;
        Slices++;
    }
}
