namespace Yeti.Backend;

/// <summary>A GPU buffer: vertex, index or uniform data (default = invalid).</summary>
/// <param name="Value">The packed slot index and generation (<see cref="GpuHandle"/>).</param>
internal readonly record struct GpuBuffer(uint Value)
{
    /// <summary>Whether this is a handle at all (it may still be stale; the device checks that).</summary>
    public bool IsNull => Value == 0;
}

/// <summary>A 2D texture, sampled or rendered to (default = invalid, or the swapchain where a target is expected).</summary>
/// <param name="Value">The packed slot index and generation (<see cref="GpuHandle"/>).</param>
internal readonly record struct GpuTexture(uint Value)
{
    /// <summary>Whether this is a handle at all (it may still be stale; the device checks that).</summary>
    public bool IsNull => Value == 0;
}

/// <summary>A sampler: filtering and wrapping, cached by <see cref="SamplerDesc"/> (default = the texture's own state).</summary>
/// <param name="Value">The packed slot index and generation (<see cref="GpuHandle"/>).</param>
internal readonly record struct GpuSampler(uint Value)
{
    /// <summary>Whether this is a handle at all.</summary>
    public bool IsNull => Value == 0;
}

/// <summary>A linked program: vertex and fragment stage plus its <see cref="ShaderReflection"/> (default = invalid).</summary>
/// <param name="Value">The packed slot index and generation (<see cref="GpuHandle"/>).</param>
internal readonly record struct GpuShader(uint Value)
{
    /// <summary>Whether this is a handle at all.</summary>
    public bool IsNull => Value == 0;
}

/// <summary>An immutable pipeline, cached by <see cref="PipelineDesc"/> value (default = invalid).</summary>
/// <param name="Value">The packed slot index and generation (<see cref="GpuHandle"/>).</param>
internal readonly record struct GpuPipeline(uint Value)
{
    /// <summary>Whether this is a handle at all.</summary>
    public bool IsNull => Value == 0;
}

/// <summary>
/// A compute pipeline, cached by <see cref="ComputePipelineDesc"/> value (default = invalid). Destroying its
/// shader destroys it.
/// </summary>
/// <param name="Value">The packed slot index and generation (<see cref="GpuHandle"/>).</param>
internal readonly record struct GpuComputePipeline(uint Value)
{
    /// <summary>Whether this is a handle at all.</summary>
    public bool IsNull => Value == 0;
}

/// <summary>A compute pipeline description, cached by value by <see cref="IGpuDevice.GetComputePipeline"/>.</summary>
/// <param name="Shader">A compute shader (<see cref="IGpuDevice.CreateComputeShader"/>).</param>
internal readonly record struct ComputePipelineDesc(GpuShader Shader);

/// <summary>A byte range of a buffer, as bound for a draw.</summary>
/// <param name="Buffer">The buffer.</param>
/// <param name="Offset">First byte.</param>
/// <param name="Size">Length in bytes.</param>
internal readonly record struct BufferSlice(GpuBuffer Buffer, int Offset, int Size);

/// <summary>
/// The handle encoding shared by every device: a 20-bit slot index and a 12-bit generation, so that a destroyed
/// object's handle stops working at once and a reused slot gets a different handle. The generation runs 1..4095 and
/// skips 0, so a live handle is never 0 (the default, invalid handle).
/// </summary>
internal static class GpuHandle
{
    /// <summary>Bits for the slot index.</summary>
    public const int IndexBits = 20;

    /// <summary>The largest slot index: about a million live objects of one kind.</summary>
    public const int MaxIndex = (1 << IndexBits) - 1;

    /// <summary>The largest generation before it wraps back to 1.</summary>
    public const int MaxGeneration = (1 << (32 - IndexBits)) - 1;

    /// <summary>Packs a slot index and generation.</summary>
    public static uint Pack(int index, int generation) => ((uint)generation << IndexBits) | (uint)index;

    /// <summary>The slot index of <paramref name="handle"/>.</summary>
    public static int Index(uint handle) => (int)(handle & MaxIndex);

    /// <summary>The generation of <paramref name="handle"/>.</summary>
    public static int Generation(uint handle) => (int)(handle >> IndexBits);

    /// <summary>The generation after <paramref name="generation"/>, skipping 0.</summary>
    public static int Next(int generation) => generation >= MaxGeneration ? 1 : generation + 1;
}

/// <summary>
/// A backend-owned slot table for one kind of GPU object, with generations and deferred destruction
/// (docs/design/backend-abstraction.md 2.2):
/// <list type="bullet">
///   <item><see cref="Destroy"/> invalidates the handle at once (its generation moves on), but keeps the object and
///   the slot until <see cref="Collect"/> says the frames that could use it have completed.</item>
///   <item><see cref="Collect"/> frees those objects through the callback and only then returns their slots for reuse.</item>
/// </list>
/// Main thread only, like every device call.
/// </summary>
/// <typeparam name="T">The backend's record for the object (GL ids, descriptors, ...).</typeparam>
internal sealed class HandlePool<T> : IDeferredDestroyPool
{
    /// <summary>A slot's life; a dying one is stale for callers but its object is freed only after its frame.</summary>
    private enum SlotState : byte { Free, Live, Dying }

    private T[] _items = new T[16];
    private int[] _generations = new int[16];
    private SlotState[] _states = new SlotState[16];
    private readonly Stack<int> _free = new();
    private readonly List<(long Frame, int Index)> _dying = [];
    private readonly Action<T>? _release;
    private int _count;

    /// <summary>Creates a pool; <paramref name="release"/> frees the native object once a destroyed handle is collected.</summary>
    public HandlePool(Action<T>? release = null) => _release = release;

    /// <summary>Objects alive (created and not destroyed).</summary>
    public int LiveCount { get; private set; }

    /// <summary>Objects destroyed but not yet freed.</summary>
    public int PendingCount => _dying.Count;

    /// <summary>Adds <paramref name="item"/> and returns its handle value.</summary>
    /// <exception cref="InvalidOperationException">Every one of the <see cref="GpuHandle.MaxIndex"/> slots is taken.</exception>
    public uint Add(T item)
    {
        int index;
        if (_free.Count > 0) index = _free.Pop();
        else
        {
            if (_count > GpuHandle.MaxIndex) throw new InvalidOperationException("Too many GPU objects of one kind.");
            index = _count++;
            if (index == _items.Length)
            {
                Array.Resize(ref _items, index * 2);
                Array.Resize(ref _generations, index * 2);
                Array.Resize(ref _states, index * 2);
            }
            _generations[index] = 1;
        }
        _items[index] = item;
        _states[index] = SlotState.Live;
        LiveCount++;
        return GpuHandle.Pack(index, _generations[index]);
    }

    /// <summary>Whether <paramref name="handle"/> names a live object (not default, not destroyed, not from a reused slot).</summary>
    public bool IsValid(uint handle)
    {
        var index = GpuHandle.Index(handle);
        return handle != 0 && index < _count && _states[index] == SlotState.Live && _generations[index] == GpuHandle.Generation(handle);
    }

    /// <summary>The object behind a live handle.</summary>
    /// <exception cref="InvalidOperationException">The handle is default, destroyed or stale.</exception>
    public ref T Get(uint handle)
    {
        if (!IsValid(handle)) throw Stale(handle);
        return ref _items[GpuHandle.Index(handle)];
    }

    /// <summary>The object behind <paramref name="handle"/>, or false when the handle isn't live.</summary>
    public bool TryGet(uint handle, out T item)
    {
        if (IsValid(handle))
        {
            item = _items[GpuHandle.Index(handle)];
            return true;
        }
        item = default!;
        return false;
    }

    /// <summary>
    /// Invalidates <paramref name="handle"/> now and schedules its object to be freed by the first
    /// <see cref="Collect"/> whose completed frame is at least <paramref name="frame"/>. False (and nothing happens) when
    /// the handle isn't live, so destroying twice is harmless.
    /// </summary>
    public bool Destroy(uint handle, long frame)
    {
        if (!IsValid(handle)) return false;
        if (DeferredDestroys.Active)
        {
            DeferredDestroys.Add(this, handle, frame); // a frame is being recorded: its commands still name the handle
            return true;
        }
        return DestroyNow(handle, frame);
    }

    /// <inheritdoc />
    public bool DestroyNow(uint handle, long frame)
    {
        if (!IsValid(handle)) return false;
        var index = GpuHandle.Index(handle);
        _states[index] = SlotState.Dying;
        _generations[index] = GpuHandle.Next(_generations[index]);
        _dying.Add((frame, index));
        LiveCount--;
        return true;
    }

    /// <summary>
    /// Frees every object destroyed in frame <paramref name="completedFrame"/> or earlier (the GPU has finished those
    /// frames) and makes their slots reusable.
    /// </summary>
    public void Collect(long completedFrame)
    {
        var kept = 0;
        for (var i = 0; i < _dying.Count; i++)
        {
            var (frame, index) = _dying[i];
            if (frame > completedFrame)
            {
                _dying[kept++] = _dying[i];
                continue;
            }
            _release?.Invoke(_items[index]);
            _items[index] = default!;
            _states[index] = SlotState.Free;
            _free.Push(index);
        }
        _dying.RemoveRange(kept, _dying.Count - kept);
    }

    /// <summary>Frees everything, live or dying (device shutdown).</summary>
    public void Clear()
    {
        for (var i = 0; i < _count; i++)
        {
            if (_states[i] != SlotState.Free) _release?.Invoke(_items[i]);
            _items[i] = default!;
            _states[i] = SlotState.Free;
        }
        _dying.Clear();
        _free.Clear();
        for (var i = _count - 1; i >= 0; i--)
        {
            _generations[i] = GpuHandle.Next(_generations[i]);
            _free.Push(i);
        }
        LiveCount = 0;
    }


    private static InvalidOperationException Stale(uint handle) => handle == 0
        ? new InvalidOperationException($"A default (null) {typeof(T).Name} handle was used.")
        : new InvalidOperationException($"A destroyed or stale GPU handle was used (slot {GpuHandle.Index(handle)}, generation {GpuHandle.Generation(handle)}).");
}

/// <summary>
/// What every device binds for a texture handle: the texture while it is live; the device's white texture
/// for a destroyed or stale one. A 2D batch or ImGui may hold a handle until it flushes after the texture was replaced
/// (mipmaps added, a target resized, an asset unloaded); raylib drew a deleted GL id harmlessly, so this draws white
/// rather than failing. Devices report such a binding (Debug: once per handle), and <see cref="RecordingDevice.Validate"/>
/// still lists it as an <see cref="GpuRule.InvalidHandle"/> error.
/// </summary>
internal static class TextureBindingPolicy
{
    /// <summary>The texture to bind for <paramref name="texture"/>: itself when <paramref name="live"/> or null, else <paramref name="white"/>.</summary>
    public static GpuTexture Resolve(GpuTexture texture, bool live, GpuTexture white) => live || texture.IsNull ? texture : white;
}

/// <summary>A <see cref="HandlePool{T}"/> as <see cref="DeferredDestroys"/> sees it.</summary>
internal interface IDeferredDestroyPool
{
    /// <summary>Invalidates <paramref name="handle"/> and schedules its object to be freed after <paramref name="frame"/> (<see cref="HandlePool{T}.Destroy"/> without deferral).</summary>
    bool DestroyNow(uint handle, long frame);
}

/// <summary>
/// Holds back handle destruction while a frame is being recorded (<see cref="FrameRecorder"/>): the renderer may
/// destroy a texture or buffer after recording draws that use it (a resized target, a finished bake), and the recorded
/// commands only reach the device when the frame's render graph runs. While <see cref="Active"/>, every
/// <see cref="HandlePool{T}.Destroy"/> keeps the handle valid and is queued; <see cref="Flush"/> (after the graph ran)
/// destroys them for the frame they were destroyed in, so the GPU frees them exactly as before. Main thread only, like
/// every device call (thread-static, so tests on other threads don't see it).
/// </summary>
internal static class DeferredDestroys
{
    [ThreadStatic] private static bool _active;
    [ThreadStatic] private static List<(IDeferredDestroyPool Pool, uint Handle, long Frame)>? _pending;

    /// <summary>Whether destruction is being held back on this thread.</summary>
    public static bool Active => _active;

    /// <summary>Destructions held back now.</summary>
    public static int Pending => _pending?.Count ?? 0;

    /// <summary>Starts holding destruction back (a frame starts recording).</summary>
    public static void Begin() => _active = true;

    /// <summary>Queues one destruction.</summary>
    public static void Add(IDeferredDestroyPool pool, uint handle, long frame) => (_pending ??= []).Add((pool, handle, frame));

    /// <summary>Stops holding back and destroys everything queued, in order.</summary>
    public static void Flush()
    {
        _active = false;
        if (_pending is not { Count: > 0 } pending) return;
        foreach (var (pool, handle, frame) in pending) pool.DestroyNow(handle, frame);
        pending.Clear();
    }
}
