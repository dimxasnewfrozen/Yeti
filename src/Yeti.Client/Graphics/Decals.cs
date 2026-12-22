using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// A decal placed on an entity: a texture projected down the entity's local -Y onto whatever lit, opaque surfaces lie
/// inside its box (a unit cube scaled by the entity's transform: X and Z are the image's width and height, Y the depth
/// it reaches). Drawn after opaque geometry, lit like the surface it lands on. Plain data, saved in scenes.
/// </summary>
/// <remarks>
/// <para>For many short-lived decals (footprints, bullet holes, scorch marks) use the pooled <see cref="Decals.Spawn"/>
/// instead, which creates no entities and allocates nothing.</para>
/// <para>Create it with <c>new Decal(texture)</c> or <c>new Decal()</c>; <c>default(Decal)</c> is invisible
/// (<see cref="Opacity"/> 0).</para>
/// </remarks>
public struct Decal : IComponent
{
    /// <summary>The image (its alpha is the decal's shape). Invalid draws a solid <see cref="Tint"/> box projection.</summary>
    public Texture Texture;

    /// <summary>An optional tangent-space normal map (OpenGL convention, +Y up), bending the lighting of the surface under it.</summary>
    public Texture NormalMap;

    /// <summary>Multiplies the image. <see cref="Color.White"/> by default.</summary>
    public Color Tint;

    /// <summary>0 (invisible) .. 1. Defaults to 1.</summary>
    [Range(0, 1)]
    public float Opacity;

    /// <summary>
    /// The surface angle, in degrees from facing the decal head-on, where the decal starts fading; it is gone at
    /// <see cref="AngleFadeEnd"/>. Stops a decal from smearing down walls. Defaults to 60 and 80.
    /// </summary>
    [Unit(FieldUnit.Degrees)]
    public float AngleFadeStart;

    /// <summary>Where the angle fade ends (see <see cref="AngleFadeStart"/>).</summary>
    [Unit(FieldUnit.Degrees)]
    public float AngleFadeEnd;

    /// <summary>Creates an opaque white decal showing <paramref name="texture"/>.</summary>
    public Decal(Texture texture)
    {
        Texture = texture;
        Tint = Color.White;
        Opacity = 1f;
        AngleFadeStart = 60f;
        AngleFadeEnd = 80f;
    }

    /// <summary>Creates an opaque white decal with no texture yet.</summary>
    public Decal() : this(default(Texture))
    {
    }
}

/// <summary>What <see cref="Decals.Spawn"/> places: a box projected onto the surface at <see cref="Position"/>.</summary>
/// <remarks>Create it with <c>new DecalSpawn(position, normal, texture)</c> or an object initializer for the defaults.</remarks>
public struct DecalSpawn
{
    /// <summary>The centre of the decal, usually a point on the surface (a raycast hit).</summary>
    public Vector3 Position;

    /// <summary>The surface normal there: the decal is projected along its opposite, onto that surface.</summary>
    public Vector3 Normal;

    /// <summary>Turns the image around <see cref="Normal"/>, in radians.</summary>
    public float Rotation;

    /// <summary>The image's width and height in meters. Defaults to (1, 1).</summary>
    public Vector2 Size;

    /// <summary>How far the projection reaches in front of and behind <see cref="Position"/>, in total, in meters. Defaults to 0.5.</summary>
    public float Depth;

    /// <summary>The image.</summary>
    public Texture Texture;

    /// <summary>An optional tangent-space normal map.</summary>
    public Texture NormalMap;

    /// <summary>Multiplies the image. White by default.</summary>
    public Color Tint;

    /// <summary>0..1. Defaults to 1.</summary>
    public float Opacity;

    /// <summary>Seconds until it disappears (scaled time); 0 keeps it until it is removed or recycled. Defaults to 0.</summary>
    public float Lifetime;

    /// <summary>The last seconds of <see cref="Lifetime"/> over which it fades out. Defaults to 1.</summary>
    public float FadeOut;

    /// <summary>The layer (0..31) tested against each camera's <see cref="Camera3D.LayerMask"/>. Defaults to 0.</summary>
    public int Layer;

    /// <summary>The angle fade, as <see cref="Decal.AngleFadeStart"/> and <see cref="Decal.AngleFadeEnd"/>. Defaults to 60 and 80.</summary>
    public float AngleFadeStart, AngleFadeEnd;

    /// <summary>Creates a 1 m decal of <paramref name="texture"/> at <paramref name="position"/> on a surface facing <paramref name="normal"/>.</summary>
    public DecalSpawn(Vector3 position, Vector3 normal, Texture texture)
    {
        Position = position;
        Normal = normal;
        Texture = texture;
        Size = Vector2.One;
        Depth = 0.5f;
        Tint = Color.White;
        Opacity = 1f;
        FadeOut = 1f;
        AngleFadeStart = 60f;
        AngleFadeEnd = 80f;
    }

    /// <summary>Creates a 1 m white decal facing up at the origin.</summary>
    public DecalSpawn() : this(Vector3.Zero, Vector3.UnitY, default)
    {
    }
}

/// <summary>A pooled decal from <see cref="Decals.Spawn"/>. Stale once it is removed, expires or is recycled; <c>default</c> is invalid.</summary>
public readonly record struct DecalHandle
{
    internal DecalHandle(int index, int generation)
    {
        Index = index;
        Generation = generation;
    }

    internal int Index { get; }

    internal int Generation { get; }

    /// <summary>Whether the handle came from <see cref="Decals.Spawn"/> (it may be stale).</summary>
    public bool IsValid => Generation > 0;
}

/// <summary>
/// Projected box decals: a fixed-size pool for transient ones (<see cref="Spawn"/>), the <see cref="Decal"/> component for
/// placed ones, and the settings both share. A resource added by <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// <para><b>How they draw.</b> After the opaque geometry that receives decals, the scene's depth is copied and each
/// decal's box is drawn: every pixel inside it is turned back into a world position from the depth, projected into the
/// decal's box to find its image coordinates, and lit with the scene's lights (a forward, depth-reconstruction decal;
/// there's no G-buffer). The surface normal comes from the depth's slope, bent by the decal's normal map. Then the
/// opaque geometry that doesn't receive decals draws over them, then transparent geometry.</para>
/// <para><b>Who receives them:</b> renderables on the layers in <see cref="ReceiverLayers"/> (all by default). Put
/// characters on their own <see cref="DrawOrder.Layer"/> and leave it out, and scorch marks stay off them.</para>
/// <para><b>Cost.</b> One draw call per visible decal, and a depth copy per camera that shows any. The scene depth must be
/// a texture, so by default (<see cref="WindowCamerasUsePostBuffer"/>), while any decal exists, a window camera without
/// post-processing renders through the post-processing buffer: one extra full-screen copy, with every effect off (the
/// image looks the same). Turn that off to keep such cameras drawing straight to the window; they then show no decals.
/// Cameras with a <see cref="PostProcess"/> or a <see cref="RenderTarget"/> have a depth texture anyway.</para>
/// <para><b>The pool</b> holds <see cref="Capacity"/> decals. Spawning into a full pool recycles the oldest, so a
/// machine gun never runs out. Spawning, aging and drawing allocate nothing.</para>
/// </remarks>
public sealed class Decals
{
    /// <summary>A spawned decal.</summary>
    internal struct Entry
    {
        public Matrix4x4 World;
        public Texture Texture, NormalMap;
        public Color Tint;
        public float Opacity, Lifetime, FadeOut, Age;
        public Vector2 AngleFade; // cosines: start, end
        public uint LayerBit;
        public int Generation;
        public long Sequence;
        public bool Alive;
    }

    private Entry[] _entries;
    private int[] _free;
    private int _freeCount;
    private long _sequence;

    /// <summary>Creates an empty pool of <paramref name="capacity"/> decals.</summary>
    public Decals(int capacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _entries = new Entry[capacity];
        _free = new int[capacity];
        ResetFree();
    }

    /// <summary>Whether decals draw at all. On by default.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Whether, while any decal exists, a window 3D camera without its own <see cref="PostProcess"/> renders through the
    /// post-processing buffer (all effects off) so decals have a scene depth to read. On by default; off, such cameras
    /// draw straight to the window and show no decals (cameras with post-processing or a render target still do).
    /// </summary>
    public bool WindowCamerasUsePostBuffer { get; set; } = true;

    /// <summary>The <see cref="DrawOrder.Layer"/> bits whose renderables receive decals. All layers by default.</summary>
    public uint ReceiverLayers { get; set; } = uint.MaxValue;

    /// <summary>How many pooled decals can exist at once (256 by default). Changing it clears the pool and allocates.</summary>
    public int Capacity
    {
        get => _entries.Length;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            if (value == _entries.Length) return;
            _entries = new Entry[value];
            _free = new int[value];
            ResetFree();
        }
    }

    /// <summary>The number of live pooled decals.</summary>
    public int Count => _entries.Length - _freeCount;

    /// <summary>The live entries' storage (check <see cref="Entry.Alive"/>).</summary>
    internal ReadOnlySpan<Entry> Entries => _entries;

    private void ResetFree()
    {
        // Popped from the end: index 0 first.
        for (var i = 0; i < _free.Length; i++) _free[i] = _free.Length - 1 - i;
        _freeCount = _free.Length;
    }

    /// <summary>Places a decal and returns its handle. A full pool recycles its oldest decal. Allocates nothing.</summary>
    public DecalHandle Spawn(in DecalSpawn decal)
    {
        int index;
        if (_freeCount > 0)
        {
            index = _free[--_freeCount];
        }
        else
        {
            index = 0;
            for (var i = 1; i < _entries.Length; i++)
                if (_entries[i].Sequence < _entries[index].Sequence) index = i;
        }
        ref var e = ref _entries[index];
        var generation = e.Generation + 1;
        e = new Entry
        {
            World = DecalMath.World(decal.Position, decal.Normal, decal.Rotation, decal.Size, decal.Depth),
            Texture = decal.Texture,
            NormalMap = decal.NormalMap,
            Tint = decal.Tint,
            Opacity = Math.Clamp(decal.Opacity, 0f, 1f),
            Lifetime = MathF.Max(0f, decal.Lifetime),
            FadeOut = MathF.Max(0f, decal.FadeOut),
            AngleFade = DecalMath.AngleFadeCosines(decal.AngleFadeStart, decal.AngleFadeEnd),
            LayerBit = 1u << Math.Clamp(decal.Layer, 0, 31),
            Generation = generation,
            Sequence = ++_sequence,
            Alive = true,
        };
        return new DecalHandle(index, generation);
    }

    /// <summary>Whether <paramref name="handle"/> still refers to a live decal.</summary>
    public bool IsAlive(DecalHandle handle) =>
        (uint)handle.Index < (uint)_entries.Length && _entries[handle.Index].Alive && _entries[handle.Index].Generation == handle.Generation;

    /// <summary>Removes a decal; false if the handle is stale.</summary>
    public bool Remove(DecalHandle handle)
    {
        if (!IsAlive(handle)) return false;
        Free(handle.Index);
        return true;
    }

    /// <summary>Removes every pooled decal.</summary>
    public void Clear()
    {
        for (var i = 0; i < _entries.Length; i++)
            if (_entries[i].Alive) _entries[i].Alive = false;
        ResetFree();
    }

    private void Free(int index)
    {
        _entries[index].Alive = false;
        _entries[index].Texture = default;
        _entries[index].NormalMap = default;
        _free[_freeCount++] = index;
    }

    /// <summary>Ages the decals by <paramref name="delta"/> seconds and frees the expired ones. Called once per frame.</summary>
    internal void Update(float delta)
    {
        if (!(delta > 0)) return;
        for (var i = 0; i < _entries.Length; i++)
        {
            ref var e = ref _entries[i];
            if (!e.Alive || e.Lifetime <= 0) continue;
            e.Age += delta;
            if (e.Age >= e.Lifetime) Free(i);
        }
    }

    /// <summary>A live entry's opacity this frame, with its fade-out applied.</summary>
    internal static float CurrentOpacity(in Entry e) =>
        e.Lifetime > 0 && e.FadeOut > 0 ? e.Opacity * Math.Clamp((e.Lifetime - e.Age) / e.FadeOut, 0f, 1f) : e.Opacity;
}

/// <summary>The pure maths of projected box decals, mirrored by <c>decal.frag</c>.</summary>
internal static class DecalMath
{
    /// <summary>
    /// The decal box's world matrix (row-vector order): a unit cube centred on <paramref name="position"/>, its local Y
    /// along <paramref name="normal"/> scaled to <paramref name="depth"/>, X and Z scaled to <paramref name="size"/> and
    /// turned by <paramref name="rotation"/> around the normal.
    /// </summary>
    public static Matrix4x4 World(Vector3 position, Vector3 normal, float rotation, Vector2 size, float depth)
    {
        var up = normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : Vector3.UnitY;
        var reference = MathF.Abs(up.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
        var x = Vector3.Normalize(Vector3.Cross(reference, up));
        var z = Vector3.Cross(x, up);
        if (rotation != 0)
        {
            var q = Quaternion.CreateFromAxisAngle(up, rotation);
            x = Vector3.Transform(x, q);
            z = Vector3.Transform(z, q);
        }
        x *= MathF.Max(size.X, 1e-4f);
        z *= MathF.Max(size.Y, 1e-4f);
        var y = up * MathF.Max(depth, 1e-4f);
        var m = default(Matrix4x4);
        m.M11 = x.X; m.M12 = x.Y; m.M13 = x.Z;
        m.M21 = y.X; m.M22 = y.Y; m.M23 = y.Z;
        m.M31 = z.X; m.M32 = z.Y; m.M33 = z.Z;
        m.M41 = position.X; m.M42 = position.Y; m.M43 = position.Z; m.M44 = 1f;
        return m;
    }

    /// <summary>
    /// Projects a world point into a decal box (its inverse world matrix): false outside the box; otherwise the image
    /// coordinates (u along local X, v along local Z, 0..1) and the depth along the projection (-0.5..0.5).
    /// </summary>
    public static bool Project(in Matrix4x4 inverseWorld, Vector3 point, out Vector2 uv, out float depth)
    {
        var local = Vector3.Transform(point, inverseWorld);
        uv = new Vector2(local.X + 0.5f, local.Z + 0.5f);
        depth = local.Y;
        return MathF.Abs(local.X) <= 0.5f && MathF.Abs(local.Y) <= 0.5f && MathF.Abs(local.Z) <= 0.5f;
    }

    /// <summary>The fade angles in degrees as cosines (start ≥ end), clamped to 0..90°.</summary>
    public static Vector2 AngleFadeCosines(float startDegrees, float endDegrees)
    {
        var start = Math.Clamp(float.IsFinite(startDegrees) ? startDegrees : 60f, 0f, 90f);
        var end = Math.Clamp(float.IsFinite(endDegrees) ? endDegrees : 80f, start, 90f);
        return new Vector2(MathF.Cos(start * MathF.PI / 180f), MathF.Cos(end * MathF.PI / 180f));
    }

    /// <summary>
    /// How much of a decal shows on a surface with <paramref name="surfaceNormal"/>, given the decal's up axis (its box's
    /// local +Y) and <see cref="AngleFadeCosines"/>: 1 facing it, fading to 0 past the end angle, 0 on back faces.
    /// </summary>
    public static float AngleFade(Vector3 surfaceNormal, Vector3 decalUp, Vector2 cosines)
    {
        var c = Vector3.Dot(Vector3.Normalize(surfaceNormal), Vector3.Normalize(decalUp));
        var t = Math.Clamp((c - cosines.Y) / MathF.Max(cosines.X - cosines.Y, 1e-4f), 0f, 1f);
        return t * t * (3f - 2f * t); // smoothstep, as the shader
    }

    /// <summary>A bounding sphere radius for a decal box: half the sum of its axes' lengths (at least half its diagonal, even when skewed).</summary>
    public static float Radius(in Matrix4x4 world) =>
        0.5f * (new Vector3(world.M11, world.M12, world.M13).Length() + new Vector3(world.M21, world.M22, world.M23).Length()
                + new Vector3(world.M31, world.M32, world.M33).Length());
}
