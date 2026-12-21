namespace Yeti.Backend;

/// <summary>
/// Where a v2 shader finds one record (M23 A6c, D-077 A6 answer 2): the heap index of the storage buffer it is in and
/// its index in the buffer's array of records (a std430 <c>Record records[]</c> aliasing the heap's buffer array). Both
/// go in push constants.
/// </summary>
/// <param name="Buffer">The heap index of the buffer holding the record.</param>
/// <param name="Index">The record's index in that buffer, counted in records from the buffer's start.</param>
internal readonly record struct RecordRef(HeapIndex Buffer, uint Index)
{
    /// <summary>No record.</summary>
    public static RecordRef None => new(HeapIndex.None, 0);

    /// <summary>Whether this names a record.</summary>
    public bool IsValid => Buffer.IsValid;
}

/// <summary>
/// A per-frame storage arena of fixed-size records carved from the frame ring (M23 A6c, D-077 A6 answer 2): the per-draw
/// and per-view records of v2 draws. Each slice is a <see cref="ICommandList.Transient"/> allocation with the
/// <see cref="BufferUsage.Storage"/> usage, so the GPU reads the ring directly; a shader addresses a record by the ring
/// chunk's heap index and the record's index in the chunk (<see cref="RecordRef"/>), which is why a slice starts on a
/// multiple of the stride (<see cref="Place"/>). A slice holds <see cref="RecordsPerSlice"/> records; the next one is
/// taken when it is full, and a new frame starts over. The command list must give its slices' memory back
/// (<see cref="ITransientMemory"/>). Main thread only; a steady frame allocates nothing.
/// </summary>
/// <remarks>
/// The ring is mapped memory the GPU reads directly, often write-combined: build a record in CPU memory and copy it in
/// once (<see cref="Write"/>), rather than writing the ring member by member (scattered partial writes there cost several
/// times a sequential copy).
/// </remarks>
internal sealed class RecordArena
{
    private BufferSlice _slice;
    private HeapIndex _heap = HeapIndex.None;
    private uint _first;
    private int _skip, _used, _capacity;
    private long _frame = -1;
    private ICommandList? _list;

    /// <summary>Makes an arena of <paramref name="stride"/>-byte records (a multiple of 16: std430 struct arrays).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="stride"/> isn't a positive multiple of 16, or <paramref name="recordsPerSlice"/> isn't positive.</exception>
    public RecordArena(int stride, int recordsPerSlice = 256)
    {
        if (stride <= 0 || stride % 16 != 0) throw new ArgumentOutOfRangeException(nameof(stride), stride, "Records are std430 structs: a positive multiple of 16 bytes.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordsPerSlice);
        Stride = stride;
        RecordsPerSlice = recordsPerSlice;
    }

    /// <summary>The bytes of one record.</summary>
    public int Stride { get; }

    /// <summary>The records one ring slice holds.</summary>
    public int RecordsPerSlice { get; }

    /// <summary>Ring slices taken this frame (tests, stats).</summary>
    public int Slices { get; private set; }

    /// <summary>Records written this frame (tests, stats).</summary>
    public int Count { get; private set; }

    /// <summary>
    /// Where a slice at byte <paramref name="offset"/> of its ring chunk puts its first record: the record index (the
    /// first multiple of <paramref name="stride"/> at or after the offset, counted in records) and the bytes skipped to get
    /// there (less than one record). Pure.
    /// </summary>
    public static (uint Index, int Skip) Place(int offset, int stride)
    {
        var index = (offset + stride - 1) / stride;
        return ((uint)index, index * stride - offset);
    }

    /// <summary>
    /// Writes <paramref name="record"/> (<see cref="Stride"/> bytes, built in CPU memory) as a new record for this frame on
    /// <paramref name="cmd"/>, in one sequential copy, and returns its reference. <paramref name="frame"/> is the device's
    /// frame number (<see cref="IGpuDevice.Frame"/>): the ring starts over each frame, and so does the arena.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="record"/> isn't one record long.</exception>
    public RecordRef Write(ICommandList cmd, IGpuDevice2 device, long frame, ReadOnlySpan<byte> record)
    {
        if (record.Length != Stride) throw new ArgumentException($"A record is {Stride} bytes; got {record.Length}.", nameof(record));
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
        data = memory.TransientData(_slice).Slice(_skip + _used * Stride, Stride);
        Count++;
        return new RecordRef(_heap, _first + (uint)_used++);
    }

    private void Take(ICommandList cmd, IGpuDevice2 device)
    {
        // One extra record's bytes, so the first record can start on a multiple of the stride.
        _slice = cmd.Transient(Stride * (RecordsPerSlice + 1), BufferUsage.Storage, out _);
        _heap = device.HeapIndexOf(_slice.Buffer);
        (_first, _skip) = Place(_slice.Offset, Stride);
        _used = 0;
        _capacity = RecordsPerSlice;
        Slices++;
    }
}
