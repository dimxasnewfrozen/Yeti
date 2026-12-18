using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Yeti.Assets;

namespace Yeti.Scatter;

/// <summary>
/// One scattered copy of a prototype (a tree, a rock, a tuft of grass) in a <see cref="ScatterData"/>: where it is, how
/// it is turned and scaled, and which prototype it shows. Positions are in the owning entity's local space (meters).
/// </summary>
/// <remarks>Stored in <c>.scatter</c> files in 24 bytes: the position as three floats, the rotation as four 16-bit
/// normalized integers, the scale as a half float and the prototype as a 16-bit index.</remarks>
public struct ScatterInstance : IEquatable<ScatterInstance>
{
    /// <summary>Where the instance's origin sits.</summary>
    public Vector3 Position;

    /// <summary>Its rotation (normalized). A zero quaternion counts as identity.</summary>
    public Quaternion Rotation;

    /// <summary>Its uniform scale. 0 or less counts as 1.</summary>
    public float Scale;

    /// <summary>The prototype it shows: an index into the renderer's prototype list, 0..65535.</summary>
    public int Prototype;

    /// <summary>Creates an instance.</summary>
    public ScatterInstance(Vector3 position, Quaternion rotation, float scale, int prototype)
    {
        Position = position;
        Rotation = rotation;
        Scale = scale;
        Prototype = prototype;
    }

    /// <summary>
    /// The instance's local matrix (scale, then rotation, then translation), in System.Numerics row-vector order. Built
    /// field by field: about 10 ns, no allocation.
    /// </summary>
    public readonly Matrix4x4 ToMatrix()
    {
        var q = Rotation;
        var lengthSquared = q.LengthSquared();
        if (!(lengthSquared > 1e-12f)) q = Quaternion.Identity;
        else if (MathF.Abs(lengthSquared - 1f) > 1e-4f) q = Quaternion.Multiply(q, 1f / MathF.Sqrt(lengthSquared));
        var s = Scale > 0 ? Scale : 1f;
        float xx = q.X * q.X, yy = q.Y * q.Y, zz = q.Z * q.Z;
        float xy = q.X * q.Y, wz = q.Z * q.W, xz = q.Z * q.X, wy = q.Y * q.W, yz = q.Y * q.Z, wx = q.X * q.W;
        var m = default(Matrix4x4);
        m.M11 = (1f - 2f * (yy + zz)) * s;
        m.M12 = 2f * (xy + wz) * s;
        m.M13 = 2f * (xz - wy) * s;
        m.M21 = 2f * (xy - wz) * s;
        m.M22 = (1f - 2f * (zz + xx)) * s;
        m.M23 = 2f * (yz + wx) * s;
        m.M31 = 2f * (xz + wy) * s;
        m.M32 = 2f * (yz - wx) * s;
        m.M33 = (1f - 2f * (yy + xx)) * s;
        m.M41 = Position.X;
        m.M42 = Position.Y;
        m.M43 = Position.Z;
        m.M44 = 1f;
        return m;
    }

    /// <inheritdoc />
    public readonly bool Equals(ScatterInstance other) =>
        Position == other.Position && Rotation == other.Rotation && Scale == other.Scale && Prototype == other.Prototype;

    /// <inheritdoc />
    public override readonly bool Equals(object? obj) => obj is ScatterInstance other && Equals(other);

    /// <inheritdoc />
    public override readonly int GetHashCode() => HashCode.Combine(Position, Rotation, Scale, Prototype);

    /// <summary>Whether two instances are exactly the same.</summary>
    public static bool operator ==(ScatterInstance left, ScatterInstance right) => left.Equals(right);

    /// <summary>Whether two instances differ.</summary>
    public static bool operator !=(ScatterInstance left, ScatterInstance right) => !left.Equals(right);
}

/// <summary>
/// One square area of a <see cref="ScatterData"/>, <see cref="ScatterData.ChunkSize"/> meters a side on the XZ plane,
/// and the instances whose position falls in it. Renderers cull and draw a chunk as a unit; collision streaming loads
/// and unloads chunks.
/// </summary>
public sealed class ScatterChunk
{
    private ScatterInstance[] _items = new ScatterInstance[16];
    private Matrix4x4[] _matrices = [];
    private int _matrixVersion = -1;

    internal ScatterChunk(int x, int z)
    {
        X = x;
        Z = z;
    }

    /// <summary>The chunk's column: it covers x in <c>[X, X + 1) * ChunkSize</c>.</summary>
    public int X { get; }

    /// <summary>The chunk's row: it covers z in <c>[Z, Z + 1) * ChunkSize</c>.</summary>
    public int Z { get; }

    /// <summary>How many instances it holds.</summary>
    public int Count { get; private set; }

    /// <summary>Its instances, in insertion order (removal moves the last one into the gap).</summary>
    public ReadOnlySpan<ScatterInstance> Instances => _items.AsSpan(0, Count);

    /// <summary>The smallest corner of the box around every instance position (not their extent). Zero when empty.</summary>
    public Vector3 Min { get; private set; }

    /// <summary>The largest corner of the box around every instance position.</summary>
    public Vector3 Max { get; private set; }

    /// <summary>The largest instance scale, for bounding the instances' extent.</summary>
    public float MaxScale { get; private set; }

    /// <summary>Bumped on every change, so caches built from the chunk know to rebuild.</summary>
    public int Version { get; private set; }

    /// <summary>
    /// The instances' local matrices (<see cref="ScatterInstance.ToMatrix"/>), aligned with <see cref="Instances"/>.
    /// Rebuilt on first use after a change; main thread only.
    /// </summary>
    public ReadOnlySpan<Matrix4x4> Matrices
    {
        get
        {
            if (_matrixVersion != Version)
            {
                if (_matrices.Length < Count) _matrices = new Matrix4x4[Math.Max(Count, _matrices.Length * 2)];
                for (var i = 0; i < Count; i++) _matrices[i] = _items[i].ToMatrix();
                _matrixVersion = Version;
            }
            return _matrices.AsSpan(0, Count);
        }
    }

    internal void Add(in ScatterInstance instance)
    {
        if (Count == _items.Length) Array.Resize(ref _items, _items.Length * 2);
        _items[Count++] = instance;
        Changed();
    }

    internal void RemoveAt(int index)
    {
        Count--;
        _items[index] = _items[Count];
        Changed();
    }

    internal void Clear()
    {
        Count = 0;
        Changed();
    }

    private void Changed()
    {
        Version++;
        if (Count == 0)
        {
            Min = Max = Vector3.Zero;
            MaxScale = 0;
            return;
        }
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var scale = 0f;
        for (var i = 0; i < Count; i++)
        {
            ref readonly var item = ref _items[i];
            min = Vector3.Min(min, item.Position);
            max = Vector3.Max(max, item.Position);
            scale = MathF.Max(scale, item.Scale > 0 ? item.Scale : 1f);
        }
        Min = min;
        Max = max;
        MaxScale = scale;
    }
}

/// <summary>
/// Many copies of a few prototypes, stored compactly and chunked by area: a forest, a rock field, scattered props.
/// Not one entity per instance. A <c>.scatter</c> file loads as this (<see cref="ScatterAsset"/>); a client draws it
/// through a <c>ScatterRenderer</c> (instanced, with LOD and impostors), physics can give the instances near a focus
/// colliders, and navigation can bake around them.
/// </summary>
/// <remarks>
/// <para>Headless: servers load the same file for collision and navigation.</para>
/// <para>Main thread only once loaded. Every change bumps <see cref="Version"/> and the touched chunk's
/// <see cref="ScatterChunk.Version"/>.</para>
/// </remarks>
public sealed class ScatterData
{
    /// <summary>The file extension, <c>.scatter</c>.</summary>
    public const string Extension = ".scatter";

    /// <summary>The current file format version.</summary>
    public const int FormatVersion = 1;

    /// <summary>The largest prototype index an instance may use.</summary>
    public const int MaxPrototype = ushort.MaxValue;

    private const uint Magic = 0x54435359; // "YSCT", little-endian
    private const int InstanceBytes = 24;

    private readonly Dictionary<(int, int), ScatterChunk> _byCoord = [];
    private readonly List<ScatterChunk> _chunks = [];

    /// <summary>Creates an empty set with chunks of <paramref name="chunkSize"/> meters (default 32).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="chunkSize"/> isn't finite and positive.</exception>
    public ScatterData(float chunkSize = 32f)
    {
        if (!float.IsFinite(chunkSize) || chunkSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSize), "The chunk size must be finite and positive.");
        ChunkSize = chunkSize;
    }

    /// <summary>The side of each square chunk, in meters.</summary>
    public float ChunkSize { get; }

    /// <summary>The number of instances.</summary>
    public int Count { get; private set; }

    /// <summary>Bumped on every change.</summary>
    public int Version { get; private set; }

    /// <summary>The chunks holding instances (empty chunks may stay listed until <see cref="Compact"/>).</summary>
    public IReadOnlyList<ScatterChunk> Chunks => _chunks;

    /// <summary>The chunk column or row a coordinate falls in.</summary>
    public int ChunkOf(float coordinate) => (int)MathF.Floor(coordinate / ChunkSize);

    /// <summary>The chunk at (<paramref name="x"/>, <paramref name="z"/>), or null if it holds nothing.</summary>
    public ScatterChunk? GetChunk(int x, int z) => _byCoord.TryGetValue((x, z), out var chunk) ? chunk : null;

    /// <summary>Adds an instance.</summary>
    /// <exception cref="ArgumentException">Its position isn't finite, or its prototype is outside 0..<see cref="MaxPrototype"/>.</exception>
    public void Add(in ScatterInstance instance)
    {
        if (!float.IsFinite(instance.Position.X) || !float.IsFinite(instance.Position.Y) || !float.IsFinite(instance.Position.Z))
            throw new ArgumentException("A scatter instance needs a finite position.", nameof(instance));
        if ((uint)instance.Prototype > MaxPrototype)
            throw new ArgumentException($"The prototype index must be 0..{MaxPrototype}.", nameof(instance));
        var x = ChunkOf(instance.Position.X);
        var z = ChunkOf(instance.Position.Z);
        if (!_byCoord.TryGetValue((x, z), out var chunk))
        {
            chunk = new ScatterChunk(x, z);
            _byCoord[(x, z)] = chunk;
            _chunks.Add(chunk);
        }
        chunk.Add(instance);
        Count++;
        Version++;
    }

    /// <summary>Adds every instance of <paramref name="instances"/>.</summary>
    public void AddRange(ReadOnlySpan<ScatterInstance> instances)
    {
        foreach (ref readonly var instance in instances) Add(instance);
    }

    /// <summary>
    /// Removes the instances whose position is within <paramref name="radius"/> of <paramref name="center"/> on the XZ
    /// plane (any height) and whose prototype passes <paramref name="prototypes"/> (null: every prototype). Adds them to
    /// <paramref name="removed"/> if given. Returns how many were removed.
    /// </summary>
    public int RemoveInRadius(Vector3 center, float radius, Func<int, bool>? prototypes = null, List<ScatterInstance>? removed = null)
    {
        if (!(radius > 0)) return 0;
        var n = 0;
        var r2 = radius * radius;
        ForChunksIn(center, radius, chunk =>
        {
            for (var i = chunk.Count - 1; i >= 0; i--)
            {
                var item = chunk.Instances[i];
                var dx = item.Position.X - center.X;
                var dz = item.Position.Z - center.Z;
                if (dx * dx + dz * dz > r2 || (prototypes != null && !prototypes(item.Prototype))) continue;
                removed?.Add(item);
                chunk.RemoveAt(i);
                n++;
            }
        });
        Count -= n;
        if (n > 0) Version++;
        return n;
    }

    /// <summary>Removes one instance exactly equal to <paramref name="instance"/>; false if there is none.</summary>
    public bool Remove(in ScatterInstance instance)
    {
        var chunk = GetChunk(ChunkOf(instance.Position.X), ChunkOf(instance.Position.Z));
        if (chunk == null) return false;
        var items = chunk.Instances;
        for (var i = items.Length - 1; i >= 0; i--)
        {
            if (!items[i].Equals(instance)) continue;
            chunk.RemoveAt(i);
            Count--;
            Version++;
            return true;
        }
        return false;
    }

    /// <summary>Removes every instance (keeps the chunk size).</summary>
    public void Clear()
    {
        _byCoord.Clear();
        _chunks.Clear();
        Count = 0;
        Version++;
    }

    /// <summary>Drops chunks that hold no instances.</summary>
    public void Compact()
    {
        for (var i = _chunks.Count - 1; i >= 0; i--)
        {
            if (_chunks[i].Count > 0) continue;
            _byCoord.Remove((_chunks[i].X, _chunks[i].Z));
            _chunks.RemoveAt(i);
        }
    }

    /// <summary>
    /// How many instances lie within <paramref name="radius"/> of <paramref name="center"/> on the XZ plane, optionally
    /// only those <paramref name="prototypes"/> accepts. Allocates nothing.
    /// </summary>
    public int CountInRadius(Vector3 center, float radius, Func<int, bool>? prototypes = null)
    {
        var n = 0;
        foreach (var item in new Nearby(this, center, radius))
            if (prototypes == null || prototypes(item.Prototype)) n++;
        return n;
    }

    /// <summary>
    /// Whether any instance lies within <paramref name="radius"/> of <paramref name="point"/> on the XZ plane. For
    /// spacing checks. Allocates nothing.
    /// </summary>
    public bool AnyWithin(Vector3 point, float radius)
    {
        foreach (var _ in new Nearby(this, point, radius)) return true;
        return false;
    }

    /// <summary>The instances within <paramref name="radius"/> of <paramref name="center"/> on the XZ plane, without allocating: <c>foreach (var i in data.Near(p, 5))</c>.</summary>
    public Nearby Near(Vector3 center, float radius) => new(this, center, radius);

    private void ForChunksIn(Vector3 center, float radius, Action<ScatterChunk> action)
    {
        int x0 = ChunkOf(center.X - radius), x1 = ChunkOf(center.X + radius);
        int z0 = ChunkOf(center.Z - radius), z1 = ChunkOf(center.Z + radius);
        for (var x = x0; x <= x1; x++)
            for (var z = z0; z <= z1; z++)
                if (_byCoord.TryGetValue((x, z), out var chunk) && chunk.Count > 0) action(chunk);
    }

    /// <summary>Enumerates the instances near a point (<see cref="Near"/>).</summary>
    public struct Nearby
    {
        private readonly ScatterData _data;
        private readonly Vector3 _center;
        private readonly float _r2;
        private readonly int _x0, _x1, _z0, _z1;
        private int _x, _z, _i;
        private ScatterChunk? _chunk;

        internal Nearby(ScatterData data, Vector3 center, float radius)
        {
            _data = data;
            _center = center;
            radius = radius > 0 && float.IsFinite(radius) ? radius : 0;
            _r2 = radius * radius;
            _x0 = data.ChunkOf(center.X - radius);
            _x1 = data.ChunkOf(center.X + radius);
            _z0 = data.ChunkOf(center.Z - radius);
            _z1 = data.ChunkOf(center.Z + radius);
            _x = _x0;
            _z = _z0 - 1;
            _i = -1;
            _chunk = null;
            Current = default;
            if (!(radius > 0)) _x = _x1 + 1; // nothing
        }

        /// <summary>The current instance.</summary>
        public ScatterInstance Current { get; private set; }

        /// <summary>Returns itself, for <c>foreach</c>.</summary>
        public readonly Nearby GetEnumerator() => this;

        /// <summary>Moves to the next instance in range.</summary>
        public bool MoveNext()
        {
            while (true)
            {
                if (_chunk != null)
                {
                    var items = _chunk.Instances;
                    while (++_i < items.Length)
                    {
                        ref readonly var item = ref items[_i];
                        var dx = item.Position.X - _center.X;
                        var dz = item.Position.Z - _center.Z;
                        if (dx * dx + dz * dz > _r2) continue;
                        Current = item;
                        return true;
                    }
                    _chunk = null;
                }
                if (_x > _x1) return false;
                if (++_z > _z1)
                {
                    _z = _z0;
                    if (++_x > _x1) return false;
                }
                _chunk = _data.GetChunk(_x, _z);
                _i = -1;
            }
        }
    }

    // ---------------------------------------------------------------- file format

    /// <summary>
    /// The file's bytes: <c>"YSCT"</c>, the format version (u16), flags (u16, 0), the chunk size (f32), the chunk count
    /// (u32), then per non-empty chunk its column and row (i32), its instance count (u32) and the instances (24 bytes
    /// each). Little-endian.
    /// </summary>
    public byte[] ToBytes()
    {
        var chunks = 0;
        long size = 16;
        foreach (var chunk in _chunks)
        {
            if (chunk.Count == 0) continue;
            chunks++;
            size += 12 + (long)chunk.Count * InstanceBytes;
        }
        var bytes = new byte[size];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..], 0);
        BinaryPrimitives.WriteSingleLittleEndian(span[8..], ChunkSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..], (uint)chunks);
        var at = 16;
        foreach (var chunk in _chunks)
        {
            if (chunk.Count == 0) continue;
            BinaryPrimitives.WriteInt32LittleEndian(span[at..], chunk.X);
            BinaryPrimitives.WriteInt32LittleEndian(span[(at + 4)..], chunk.Z);
            BinaryPrimitives.WriteUInt32LittleEndian(span[(at + 8)..], (uint)chunk.Count);
            at += 12;
            foreach (ref readonly var item in chunk.Instances)
            {
                WriteInstance(span.Slice(at, InstanceBytes), item);
                at += InstanceBytes;
            }
        }
        return bytes;
    }

    /// <summary>Writes the file format (<see cref="ToBytes"/>) to <paramref name="stream"/>.</summary>
    public void Write(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        stream.Write(ToBytes());
    }

    /// <summary>Saves the set to a <c>.scatter</c> file, replacing it (written to a temporary file first, then moved).</summary>
    public void Save(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + ".tmp";
        File.WriteAllBytes(temp, ToBytes());
        File.Move(temp, full, overwrite: true);
    }

    /// <summary>Reads a <c>.scatter</c> file's bytes. Every count is checked against the data before anything is allocated.</summary>
    /// <exception cref="InvalidDataException">The bytes aren't a valid scatter file of a supported version.</exception>
    public static ScatterData Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic)
            throw new InvalidDataException("Not a .scatter file.");
        var version = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]);
        if (version != FormatVersion) throw new InvalidDataException($"Unsupported .scatter version {version} (this build reads {FormatVersion}).");
        var chunkSize = BinaryPrimitives.ReadSingleLittleEndian(bytes[8..]);
        if (!float.IsFinite(chunkSize) || chunkSize <= 0) throw new InvalidDataException("The .scatter chunk size is invalid.");
        var chunks = BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
        if (chunks > (bytes.Length - 16) / 12) throw new InvalidDataException("The .scatter chunk count is larger than the file.");
        var data = new ScatterData(chunkSize);
        var at = 16;
        var seen = new HashSet<(int, int)>();
        for (var c = 0; c < chunks; c++)
        {
            if (bytes.Length - at < 12) throw new InvalidDataException("The .scatter file ends inside a chunk header.");
            var x = BinaryPrimitives.ReadInt32LittleEndian(bytes[at..]);
            var z = BinaryPrimitives.ReadInt32LittleEndian(bytes[(at + 4)..]);
            var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(at + 8)..]);
            at += 12;
            if (!seen.Add((x, z))) throw new InvalidDataException($"The .scatter chunk ({x}, {z}) appears twice.");
            if (count > (bytes.Length - at) / InstanceBytes) throw new InvalidDataException("A .scatter chunk's instance count is larger than the file.");
            for (var i = 0; i < count; i++)
            {
                var item = ReadInstance(bytes.Slice(at, InstanceBytes));
                at += InstanceBytes;
                if (!float.IsFinite(item.Position.X) || !float.IsFinite(item.Position.Y) || !float.IsFinite(item.Position.Z))
                    throw new InvalidDataException("A .scatter instance has a non-finite position.");
                // Lands in its own chunk even if the file's chunk size disagrees. Whatever Add refuses is bad data here.
                try { data.Add(item); }
                catch (ArgumentException e) { throw new InvalidDataException($"A .scatter instance is invalid: {e.Message}", e); }
            }
        }
        if (at != bytes.Length) throw new InvalidDataException("The .scatter file has trailing bytes.");
        return data;
    }

    private static void WriteInstance(Span<byte> span, in ScatterInstance item)
    {
        BinaryPrimitives.WriteSingleLittleEndian(span, item.Position.X);
        BinaryPrimitives.WriteSingleLittleEndian(span[4..], item.Position.Y);
        BinaryPrimitives.WriteSingleLittleEndian(span[8..], item.Position.Z);
        var q = item.Rotation;
        var length = q.Length();
        q = length > 1e-6f ? Quaternion.Multiply(q, 1f / length) : Quaternion.Identity;
        if (q.W < 0) q = -q; // the same rotation; keeps the sign stable
        BinaryPrimitives.WriteInt16LittleEndian(span[12..], Snorm(q.X));
        BinaryPrimitives.WriteInt16LittleEndian(span[14..], Snorm(q.Y));
        BinaryPrimitives.WriteInt16LittleEndian(span[16..], Snorm(q.Z));
        BinaryPrimitives.WriteInt16LittleEndian(span[18..], Snorm(q.W));
        BinaryPrimitives.WriteHalfLittleEndian(span[20..], (Half)(item.Scale > 0 ? item.Scale : 1f));
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..], (ushort)item.Prototype);
    }

    private static ScatterInstance ReadInstance(ReadOnlySpan<byte> span)
    {
        var position = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(span), BinaryPrimitives.ReadSingleLittleEndian(span[4..]),
            BinaryPrimitives.ReadSingleLittleEndian(span[8..]));
        var q = new Quaternion(Unorm(BinaryPrimitives.ReadInt16LittleEndian(span[12..])), Unorm(BinaryPrimitives.ReadInt16LittleEndian(span[14..])),
            Unorm(BinaryPrimitives.ReadInt16LittleEndian(span[16..])), Unorm(BinaryPrimitives.ReadInt16LittleEndian(span[18..])));
        var length = q.Length();
        q = length > 1e-6f ? Quaternion.Multiply(q, 1f / length) : Quaternion.Identity;
        var scale = (float)BinaryPrimitives.ReadHalfLittleEndian(span[20..]);
        if (!float.IsFinite(scale) || scale <= 0) scale = 1f;
        return new ScatterInstance(position, q, scale, BinaryPrimitives.ReadUInt16LittleEndian(span[22..]));
    }

    private static short Snorm(float v) => (short)Math.Clamp(MathF.Round(v * short.MaxValue), -short.MaxValue, short.MaxValue);

    private static float Unorm(short v) => v / (float)short.MaxValue;
}

/// <summary>
/// A handle to a <c>.scatter</c> file (<see cref="ScatterData"/>), loaded through the <see cref="AssetServer"/>, which
/// registers the loader. Components hold it, and scenes save it as its path. <c>default</c> is invalid.
/// </summary>
public readonly record struct ScatterAsset : IAssetHandle<ScatterAsset>
{
    internal ScatterAsset(int id) => Id = id;

    /// <summary>The asset's <see cref="AssetServer"/> id: 1-based, 0 means invalid.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from a load (the data may not be loaded yet).</summary>
    public bool IsValid => Id > 0;

    /// <inheritdoc />
    public int AssetId => Id;

    /// <inheritdoc />
    public static Type AssetType => typeof(ScatterData);

    /// <inheritdoc />
    public static ScatterAsset FromAssetId(int id) => new(id > 0 ? id : 0);

    /// <summary>Starts loading the file at <paramref name="path"/> in the background. Adds a reference.</summary>
    public static ScatterAsset Load(AssetServer assets, string path)
    {
        ArgumentNullException.ThrowIfNull(assets);
        EnsureLoader(assets);
        return new ScatterAsset(assets.Load<ScatterData>(path));
    }

    /// <summary>Loads the file at <paramref name="path"/> now. Adds a reference.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file isn't a valid scatter file.</exception>
    public static ScatterAsset LoadNow(AssetServer assets, string path)
    {
        ArgumentNullException.ThrowIfNull(assets);
        EnsureLoader(assets);
        return new ScatterAsset(assets.LoadNow<ScatterData>(path));
    }

    /// <summary>Registers the <c>.scatter</c> loader on a server that lacks it (one made without <see cref="AssetsPlugin"/>).</summary>
    private static void EnsureLoader(AssetServer assets)
    {
        if (!assets.TryGetLoader<ScatterData>(out _)) assets.Register(new ScatterDataLoader());
    }

    /// <summary>The loaded data, or false while it loads (or failed).</summary>
    public bool TryGet(AssetServer assets, out ScatterData data)
    {
        ArgumentNullException.ThrowIfNull(assets);
        return assets.TryGet(Id, out data!) && data != null;
    }
}

/// <summary>Loads <c>.scatter</c> files on a worker thread.</summary>
internal sealed class ScatterDataLoader : IAssetLoader<ScatterData>
{
    public IReadOnlyList<string> Extensions { get; } = [ScatterData.Extension];

    public ScatterData? LoadOnWorker(AssetLoadContext context) => ScatterData.Read(context.ReadAllBytes());
}
