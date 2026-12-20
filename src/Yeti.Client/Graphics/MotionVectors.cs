using System.Numerics;
using System.Runtime.InteropServices;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// The motion vectors behind <see cref="TemporalAntiAliasing"/> and <see cref="ScreenSpaceReflections"/> (M22 S4,
/// D-076; SDL3): remembers each drawn entity's transform (and bones) from the last frame, so its surfaces can write
/// where they were. A resource <see cref="Yeti.Client.ClientPlugin"/> adds. It costs nothing while no camera uses either effect.
/// </summary>
/// <remarks>
/// <para>An entity's motion is its last frame's <see cref="Transforms.RenderMatrix"/> against this one's; an entity
/// drawn for the first time, or not drawn last frame, has none (it moves with the camera only). A jump is not motion:
/// call <see cref="Teleported"/> after moving an entity discontinuously (a respawn,
/// <see cref="Transforms.TransformExtensions.Teleport(Entity, Transforms.Transform3D)"/>), and any move longer than
/// <see cref="TeleportDistance"/> in one frame counts as a jump anyway. Reparenting snaps the render interpolation for
/// one frame; that frame's motion is the snap, which the history's clipping absorbs.</para>
/// </remarks>
public sealed class MotionVectors
{
    private struct Entry
    {
        public Matrix4x4 Matrix;
        public int BoneOffset;
        public long Frame;
    }

    /// <summary>Frames between sweeps of entities that are no longer drawn.</summary>
    private const int SweepInterval = 256;

    /// <summary>Texels per row of the motion data texture (the bone texture's layout: an index is <c>(i &amp; 255, i &gt;&gt; 8)</c>).</summary>
    internal const int DataWidth = 256;

    /// <summary>Texels per camera in the data texture: last frame's view-projection (4), the reflections' mode and rect, 2 spare.</summary>
    internal const int ViewTexels = 8;

    /// <summary>Texels per moving draw: last frame's model matrix.</summary>
    internal const int ModelTexels = 4;

    private readonly Dictionary<int, Entry> _entries = [];
    private readonly List<int> _stale = [];
    private HashSet<int> _teleported = [], _teleportedNow = [];
    private readonly HashSet<int> _resets = [];
    private long _frame;

    // This frame's motion data (the cameras first, then the moving draws' last matrices), uploaded once per frame.
    private Vector4[] _data = new Vector4[DataWidth * 4];
    private int _used, _rows;
    private GpuTexture _texture;

    /// <summary>
    /// The longest move (m) between two frames that still counts as motion; a longer one is a jump, drawn without motion
    /// for that frame. Defaults to 4 (240 m/s at 60 frames per second).
    /// </summary>
    public float TeleportDistance { get; set; } = 4f;

    /// <summary>Tells the renderer that <paramref name="entity"/> jumped this frame: its next frame draws without motion of its own.</summary>
    public void Teleported(Entity entity)
    {
        if (entity.IsAlive) _teleported.Add(entity.Id);
    }

    /// <summary>
    /// Starts <paramref name="camera"/>'s temporal history again next frame (its anti-aliasing history and its
    /// reflections), for a cut the camera's own motion doesn't show (<see cref="TemporalAntiAliasing.CutDistance"/>).
    /// </summary>
    public void ResetHistory(Entity camera) => _resets.Add(camera.IsAlive ? camera.Id : -1); // -1: the post stack's key for a camera without an entity

    /// <summary>Whether some camera uses motion vectors this frame (set by the render system before gathering).</summary>
    internal bool Active { get; private set; }

    /// <summary>
    /// Whether motion vectors can be drawn on this device at all: TAA or SSR loaded (compute and storage, their shaders
    /// compiled). Set by the post processor when it loads. Unlike <see cref="Active"/> it is known before the frame's
    /// cameras are looked at, so GPU skinning can keep last frame's bones ready.
    /// </summary>
    internal bool Supported { get; set; }

    /// <summary>The frame counter of <see cref="BeginFrame"/>.</summary>
    internal long Frame => _frame;

    /// <summary>Entities remembered (tests).</summary>
    internal int Count => _entries.Count;

    /// <summary>The motion data texture (default before the first upload); lit draws read it on unit <see cref="TextureUnits.MotionData"/>.</summary>
    internal GpuTexture Texture => _texture;

    /// <summary>This frame's motion data, in texels (tests).</summary>
    internal ReadOnlySpan<Vector4> Data => _data.AsSpan(0, _used);

    /// <summary>Starts a frame: whether any camera needs motion this frame, and the teleports reported since the last one.</summary>
    internal void BeginFrame(bool active)
    {
        _frame++;
        Active = active;
        _used = 0;
        (_teleportedNow, _teleported) = (_teleported, _teleportedNow);
        _teleported.Clear();
        if (_frame % SweepInterval != 0) return;
        _stale.Clear();
        foreach (var (id, entry) in _entries)
            if (entry.Frame < _frame - 1) _stale.Add(id);
        foreach (var id in _stale) _entries.Remove(id);
    }

    /// <summary>
    /// Adds a camera's view to this frame's data (before the 3D gather): last frame's view-projection as drawn without
    /// jitter (System.Numerics order), and its reflections' mode (x: 1 when bound, y: intensity) and rect. Returns the
    /// camera's first texel (<c>yetiMotion.x</c>).
    /// </summary>
    internal int AddView(in Matrix4x4 previousViewProjection, Vector2 reflections, Vector4 reflectionRect)
    {
        var at = Reserve(ViewTexels);
        WriteRows(at, previousViewProjection);
        _data[at + 4] = new Vector4(reflections, 0f, 0f);
        _data[at + 5] = reflectionRect;
        return at;
    }

    /// <summary>
    /// Records <paramref name="entity"/>'s transform this frame (System.Numerics order, <see cref="Transforms.RenderMatrix"/>
    /// and any root transform) and first bone (-1 for none). Returns last frame's matrix's first texel in this frame's
    /// data (<c>yetiMotion.y</c>), or -1 when it has no motion of its own: it wasn't drawn last frame, it teleported, it
    /// moved further than <see cref="TeleportDistance"/>, or it didn't move. <paramref name="previousBoneOffset"/> is
    /// its first bone last frame (-1 without history).
    /// </summary>
    internal int Track(int entity, in Matrix4x4 current, int boneOffset, out int previousBoneOffset)
    {
        var slot = -1;
        previousBoneOffset = -1;
        if (_entries.TryGetValue(entity, out var e) && e.Frame == _frame - 1 && !_teleportedNow.Contains(entity)
            && IsMotion(e.Matrix, current, TeleportDistance))
        {
            previousBoneOffset = e.BoneOffset;
            if (e.Matrix != current)
            {
                slot = Reserve(ModelTexels);
                WriteRows(slot, e.Matrix);
            }
        }
        _entries[entity] = new Entry { Matrix = current, BoneOffset = boneOffset, Frame = _frame };
        return slot;
    }

    /// <summary>The matrix last stored at <paramref name="slot"/> (tests), System.Numerics order.</summary>
    internal Matrix4x4 MatrixAt(int slot)
    {
        Vector4 r0 = _data[slot], r1 = _data[slot + 1], r2 = _data[slot + 2], r3 = _data[slot + 3];
        return new Matrix4x4(r0.X, r0.Y, r0.Z, r0.W, r1.X, r1.Y, r1.Z, r1.W, r2.X, r2.Y, r2.Z, r2.W, r3.X, r3.Y, r3.Z, r3.W);
    }

    /// <summary>Whether a move from <paramref name="from"/> to <paramref name="to"/> is motion, not a jump: its translation is at most <paramref name="limit"/> (m).</summary>
    internal static bool IsMotion(in Matrix4x4 from, in Matrix4x4 to, float limit)
    {
        var d = to.Translation - from.Translation;
        var l = float.IsFinite(limit) && limit >= 0f ? limit : 4f;
        return d.LengthSquared() <= l * l;
    }

    /// <summary>Whether <see cref="ResetHistory"/> asked to reset <paramref name="camera"/> (and forgets the request).</summary>
    internal bool TakeReset(int camera) => _resets.Remove(camera);

    /// <summary>
    /// Uploads this frame's data into the RGBA32F motion texture (growing it when needed), through the frame's command
    /// list, outside any pass, after the gather and before the first camera draws. Nothing when there is none.
    /// </summary>
    internal void Upload(ICommandList cmd, IGpuDevice device)
    {
        if (_used == 0) return;
        var rows = (_used + DataWidth - 1) / DataWidth;
        if (_texture.IsNull || rows > _rows)
        {
            if (!_texture.IsNull) device.Destroy(_texture);
            _rows = Math.Max(rows, 4);
            _texture = device.CreateTexture(new TextureDesc(DataWidth, _rows, TextureFormat.Rgba32F, TextureUsage.Sampled, Name: "motion data"));
        }
        if (_data.Length < rows * DataWidth) Array.Resize(ref _data, rows * DataWidth);
        cmd.UpdateTexture(_texture, new TextureRegion(0, 0, DataWidth, rows), MemoryMarshal.AsBytes(_data.AsSpan(0, rows * DataWidth)));
    }

    /// <summary>Frees the motion texture.</summary>
    internal void Unload(IGpuDevice? device)
    {
        if (!_texture.IsNull) device?.Destroy(_texture);
        _texture = default;
        _rows = 0;
    }

    private int Reserve(int texels)
    {
        var at = _used;
        _used += texels;
        if (_used > _data.Length) Array.Resize(ref _data, Math.Max(_used, _data.Length * 2));
        return at;
    }

    /// <summary>The matrix as GLSL's columns of its transpose: texel c is System.Numerics row c (so the shader's matrix times a column vector is <c>v * m</c>).</summary>
    private void WriteRows(int at, in Matrix4x4 m)
    {
        _data[at] = new Vector4(m.M11, m.M12, m.M13, m.M14);
        _data[at + 1] = new Vector4(m.M21, m.M22, m.M23, m.M24);
        _data[at + 2] = new Vector4(m.M31, m.M32, m.M33, m.M34);
        _data[at + 3] = new Vector4(m.M41, m.M42, m.M43, m.M44);
    }
}
