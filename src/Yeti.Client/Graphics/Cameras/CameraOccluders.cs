using System.Numerics;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Graphics;

/// <summary>
/// Marks a <see cref="MeshRenderer"/> or <see cref="ModelRenderer"/> entity (with or without a <see cref="LodGroup"/>) as
/// something that may hide the player: it dithers out while it is between a camera and its target (trees and walls in
/// third person), or is cut away while the target is inside an <see cref="OccluderVolume"/> of its
/// <see cref="Group"/> (roofs and upper floors in top-down). Which objects fade is the game's choice: only entities
/// with this component ever do.
/// </summary>
/// <remarks>
/// <para>The fade is a screen-door dither in the built-in lit shader (no transparency sorting, no depth problems, and it
/// works with instancing and LOD crossfades). Custom surface shaders can honour it by declaring
/// <c>uniform float occluderFade;</c> and discarding that fraction of pixels; otherwise they draw unfaded. Shadows still
/// fall from faded objects (see <see cref="CastShadowsWhenHidden"/>), so a cut-away roof keeps the room in shade.</para>
/// <para>The fade is per object, so every camera sees it (a minimap too).</para>
/// </remarks>
public struct CameraOccluder : IComponent
{
    /// <summary>Whether it fades while it is between a rig camera and its focus. Default true. Turn it off for roofs that should only go through <see cref="Group"/>.</summary>
    public bool FadeWhenBlocking;

    /// <summary>
    /// The fraction of its pixels kept while it blocks the view, 0..1: 0.3 leaves a see-through ghost, 0 cuts it away
    /// completely. Default 0.3.
    /// </summary>
    public float BlockingOpacity;

    /// <summary>Seconds to fade out or back in. Default 0.25; 0 switches at once.</summary>
    public float FadeTime;

    /// <summary>
    /// The cutaway group, 1..64 (0, the default, is none): while a rig's target is inside an <see cref="OccluderVolume"/>
    /// of this group, or the game hides the group (<see cref="CameraOccluders.SetGroupHidden"/>, e.g. from a physics
    /// trigger), the object is cut away completely.
    /// </summary>
    public int Group;

    /// <summary>Whether it still casts shadows while faded or cut away. Default true.</summary>
    public bool CastShadowsWhenHidden;

    /// <summary>
    /// A box in the entity's local space used to test whether it blocks the view: <see cref="BoundsCenter"/> and this full
    /// size. Zero (the default) uses the renderer's bounding sphere, which is fine for round things (tree crowns) but
    /// too fat for long walls: give those their box.
    /// </summary>
    public Vector3 BoundsSize;

    /// <summary>The center of <see cref="BoundsSize"/>'s box, in local space.</summary>
    public Vector3 BoundsCenter;

    /// <summary>How faded it is now: 0 fully drawn, 1 gone. Written by the occluder system every frame.</summary>
    [Transient] public float Fade;

    /// <summary>An occluder that fades to 30% while blocking, over 0.25 s, still casting shadows.</summary>
    public CameraOccluder()
    {
        FadeWhenBlocking = true;
        BlockingOpacity = 0.3f;
        FadeTime = 0.25f;
        CastShadowsWhenHidden = true;
    }
}

/// <summary>
/// A box (at the entity's transform: <see cref="Center"/> and full <see cref="Size"/>, local space) that cuts away the
/// <see cref="CameraOccluder"/>s of its <see cref="Group"/> while a camera rig's target is inside it: put one inside a
/// house and give the roof and upper floor the same group. For other shapes or rules, use a physics trigger and
/// <see cref="CameraOccluders.SetGroupHidden"/> instead.
/// </summary>
public struct OccluderVolume : IComponent
{
    /// <summary>The group it hides, 1..64.</summary>
    public int Group;

    /// <summary>The box's full size in local units. Default 1 m.</summary>
    public Vector3 Size;

    /// <summary>The box's center in local space.</summary>
    public Vector3 Center;

    /// <summary>A 1 m box for <paramref name="group"/>.</summary>
    public OccluderVolume(int group)
    {
        Group = group;
        Size = Vector3.One;
    }

    /// <summary>A 1 m box for group 0 (none): set <see cref="Group"/>.</summary>
    public OccluderVolume() : this(0) { }
}

/// <summary>
/// The camera-occluder fades: what is between each camera and its focus, which groups are cut away, and each
/// occluder's current fade, which the renderers read. A resource added by <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// <para>Every enabled <see cref="CameraRig"/> with <see cref="CameraRig.FadeOccluders"/> registers its camera and focus
/// each frame. A game camera without a rig calls <see cref="Focus"/> itself, each frame before
/// <see cref="Phase.PostUpdate"/>'s occluder pass (<see cref="SystemOrder.Engine"/> + 70).</para>
/// <para>An occluder blocks when the segment from the camera to the focus, thickened by <see cref="Radius"/> and
/// stopping <see cref="TargetMargin"/> short of the focus, touches its bounds (box or sphere).</para>
/// </remarks>
public sealed class CameraOccluders
{
    /// <summary>The most focus segments per frame (rigs and <see cref="Focus"/> calls together).</summary>
    public const int MaxFoci = 8;

    /// <summary>The highest group number.</summary>
    public const int MaxGroup = 64;

    internal struct Segment
    {
        public Vector3 Camera, Target;
        public Entity Owner;
    }

    private readonly Segment[] _foci = new Segment[MaxFoci];
    private int _focusCount;
    private ulong _hiddenGroups, _volumeGroups;
    private byte[] _fadeById = new byte[256];
    private bool[] _shadowById = new bool[256];
    private int[] _active = new int[64];
    private int _activeCount;

    internal CameraOccluders() { }

    /// <summary>Whether occluders fade at all. Default true; off, every occluder draws normally.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How thick the view segment is, in meters: objects this close to the line count as blocking. Default 0.3.</summary>
    public float Radius { get; set; } = 0.3f;

    /// <summary>How far short of the focus the segment stops, in meters, so the ground or wall the target stands against doesn't count. Default 0.5.</summary>
    public float TargetMargin { get; set; } = 0.5f;

    /// <summary>
    /// Registers a view segment for this frame, from <paramref name="camera"/> to <paramref name="target"/> (world space):
    /// occluders on it fade. <paramref name="owner"/>, if given, is the followed entity: its own occluder never fades.
    /// Extra calls beyond <see cref="MaxFoci"/> a frame are ignored.
    /// </summary>
    public void Focus(Vector3 camera, Vector3 target, Entity owner = default)
    {
        if (_focusCount >= MaxFoci) return;
        _foci[_focusCount++] = new Segment { Camera = camera, Target = target, Owner = owner };
    }

    /// <summary>Hides (or shows again) the occluders of <paramref name="group"/> (1..64), e.g. from a trigger's enter and exit events.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The group is outside 1..64.</exception>
    public void SetGroupHidden(int group, bool hidden)
    {
        if (group < 1 || group > MaxGroup) throw new ArgumentOutOfRangeException(nameof(group), group, "Occluder groups are 1..64.");
        var bit = 1UL << (group - 1);
        _hiddenGroups = hidden ? _hiddenGroups | bit : _hiddenGroups & ~bit;
    }

    /// <summary>Whether <paramref name="group"/> is cut away now (hidden by the game or by an <see cref="OccluderVolume"/> holding a target).</summary>
    public bool IsGroupHidden(int group) =>
        group >= 1 && group <= MaxGroup && ((_hiddenGroups | _volumeGroups) & (1UL << (group - 1))) != 0;

    /// <summary>How many occluders are faded at all this frame.</summary>
    public int FadedCount => _activeCount;

    internal ReadOnlySpan<Segment> Foci => _foci.AsSpan(0, _focusCount);

    internal ulong VolumeGroups
    {
        get => _volumeGroups;
        set => _volumeGroups = value;
    }

    internal void ClearFoci() => _focusCount = 0;

    /// <summary>
    /// The fade renderers apply to entity <paramref name="id"/> (0 none, 255 gone) and whether it still casts shadows.
    /// One array read; nothing at all while no occluder is faded.
    /// </summary>
    internal byte FadeOf(int id, out bool castShadows)
    {
        castShadows = true;
        if (_activeCount == 0 || (uint)id >= (uint)_fadeById.Length) return 0;
        var fade = _fadeById[id];
        if (fade != 0) castShadows = _shadowById[id];
        return fade;
    }

    /// <summary>Clears last frame's fades; then <see cref="SetFade"/> fills this frame's.</summary>
    internal void BeginFades()
    {
        for (var i = 0; i < _activeCount; i++) _fadeById[_active[i]] = 0;
        _activeCount = 0;
    }

    internal void SetFade(int id, float fade, bool castShadows)
    {
        var code = (byte)Math.Clamp((int)MathF.Round(fade * 255f), 0, 255);
        if (code == 0 || id < 0) return;
        if (id >= _fadeById.Length)
        {
            var size = Math.Max(id + 1, _fadeById.Length * 2);
            Array.Resize(ref _fadeById, size);
            Array.Resize(ref _shadowById, size);
        }
        if (_fadeById[id] == 0)
        {
            if (_activeCount == _active.Length) Array.Resize(ref _active, _active.Length * 2);
            _active[_activeCount++] = id;
        }
        _fadeById[id] = code;
        _shadowById[id] = castShadows || fade < 0.999f;
    }
}

/// <summary>Pure occluder math: segment against sphere and box. No allocation.</summary>
public static class OccluderMath
{
    /// <summary>The squared distance from <paramref name="point"/> to the segment <paramref name="a"/>–<paramref name="b"/>.</summary>
    public static float SegmentPointDistanceSquared(Vector3 a, Vector3 b, Vector3 point)
    {
        var ab = b - a;
        var lengthSquared = ab.LengthSquared();
        var t = lengthSquared > 1e-12f ? Math.Clamp(Vector3.Dot(point - a, ab) / lengthSquared, 0f, 1f) : 0f;
        return Vector3.DistanceSquared(a + ab * t, point);
    }

    /// <summary>Whether the segment <paramref name="a"/>–<paramref name="b"/> passes within <paramref name="radius"/> of <paramref name="center"/>.</summary>
    public static bool SegmentHitsSphere(Vector3 a, Vector3 b, Vector3 center, float radius) =>
        SegmentPointDistanceSquared(a, b, center) <= radius * radius;

    /// <summary>
    /// Whether the segment <paramref name="a"/>–<paramref name="b"/> touches the axis-aligned box at <paramref name="center"/>
    /// with half-size <paramref name="half"/> (a slab test; give the box any thickness margin in <paramref name="half"/>).
    /// </summary>
    public static bool SegmentHitsBox(Vector3 a, Vector3 b, Vector3 center, Vector3 half)
    {
        var d = b - a;
        var o = a - center;
        float t0 = 0f, t1 = 1f;
        return Slab(o.X, d.X, half.X, ref t0, ref t1) && Slab(o.Y, d.Y, half.Y, ref t0, ref t1) && Slab(o.Z, d.Z, half.Z, ref t0, ref t1);
    }

    private static bool Slab(float origin, float direction, float half, ref float t0, ref float t1)
    {
        if (MathF.Abs(direction) < 1e-9f) return origin >= -half && origin <= half;
        var inv = 1f / direction;
        var near = (-half - origin) * inv;
        var far = (half - origin) * inv;
        if (near > far) (near, far) = (far, near);
        t0 = MathF.Max(t0, near);
        t1 = MathF.Min(t1, far);
        return t0 <= t1;
    }

    /// <summary>Whether <paramref name="point"/> is inside the box at <paramref name="center"/> with half-size <paramref name="half"/>.</summary>
    public static bool Contains(Vector3 center, Vector3 half, Vector3 point)
    {
        var d = Vector3.Abs(point - center);
        return d.X <= half.X && d.Y <= half.Y && d.Z <= half.Z;
    }

    /// <summary>The next fade value moving from <paramref name="current"/> towards <paramref name="target"/> over <paramref name="fadeTime"/> seconds for a full fade.</summary>
    public static float Step(float current, float target, float fadeTime, float dt)
    {
        if (!(fadeTime > 0f)) return target;
        var step = dt / fadeTime;
        return current < target ? MathF.Min(target, current + step) : MathF.Max(target, current - step);
    }
}

/// <summary>
/// Updates every <see cref="CameraOccluder"/>'s fade from this frame's view segments and volumes, and hands the fades to
/// the renderers. PostUpdate, after the rigs and shake (<see cref="SystemOrder.Engine"/> + 70).
/// </summary>
internal sealed class CameraOccluderSystem(CameraOccluders occluders, Meshes? meshes, Models? models) : GameSystem
{
    private Query<CameraOccluder, RenderMatrix> _occluders = null!;
    private Query<OccluderVolume, RenderMatrix> _volumes = null!;

    protected override void OnAttach()
    {
        _occluders = World.Query<CameraOccluder, RenderMatrix>();
        _volumes = World.Query<OccluderVolume, RenderMatrix>();
    }

    protected override void OnUpdate()
    {
        occluders.BeginFades();
        var foci = occluders.Foci;
        if (_occluders.Count == 0)
        {
            occluders.ClearFoci();
            return;
        }
        occluders.VolumeGroups = VolumeGroups(foci);
        var dt = Delta;
        var enabled = occluders.Enabled;
        foreach (var chunk in _occluders.Chunks)
        {
            var list = chunk.Span1;
            var matrices = chunk.Span2;
            var entities = chunk.Entities;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var o = ref list[i];
                var entity = entities[i];
                var target = 0f;
                if (enabled)
                {
                    if (o.Group > 0 && occluders.IsGroupHidden(o.Group)) target = 1f;
                    else if (o.FadeWhenBlocking && Blocks(entity, o, matrices[i].Value, foci)) target = 1f - Math.Clamp(o.BlockingOpacity, 0f, 1f);
                }
                // Paused (dt 0): hold the fades as they are.
                o.Fade = dt > 0f ? OccluderMath.Step(o.Fade, target, o.FadeTime, dt) : o.FadeTime > 0f ? o.Fade : target;
                if (o.Fade > 0f) occluders.SetFade(entity.Id, o.Fade, o.CastShadowsWhenHidden);
            }
        }
        occluders.ClearFoci();
    }

    private ulong VolumeGroups(ReadOnlySpan<CameraOccluders.Segment> foci)
    {
        if (_volumes.Count == 0 || foci.IsEmpty) return 0;
        ulong groups = 0;
        foreach (var chunk in _volumes.Chunks)
        {
            var volumes = chunk.Span1;
            var matrices = chunk.Span2;
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var v = ref volumes[i];
                if (v.Group < 1 || v.Group > CameraOccluders.MaxGroup) continue;
                if (!Matrix4x4.Invert(matrices[i].Value, out var inverse)) continue;
                foreach (ref readonly var f in foci)
                {
                    // The owner's position (its feet) when known, else the focus point.
                    var point = f.Owner.IsAlive && f.Owner.TryGet<RenderMatrix>(out var owner) ? owner.Value.Translation : f.Target;
                    if (!OccluderMath.Contains(v.Center, Vector3.Abs(v.Size) * 0.5f, Vector3.Transform(point, inverse))) continue;
                    groups |= 1UL << (v.Group - 1);
                    break;
                }
            }
        }
        return groups;
    }

    private bool Blocks(Entity entity, in CameraOccluder o, in Matrix4x4 m, ReadOnlySpan<CameraOccluders.Segment> foci)
    {
        if (foci.IsEmpty) return false;
        var radius = occluders.Radius;
        var margin = MathF.Max(occluders.TargetMargin, 0f);
        var hasBox = o.BoundsSize != Vector3.Zero;
        Matrix4x4 inverse = default;
        var center = Vector3.Zero;
        var sphere = 0f;
        if (hasBox)
        {
            if (!Matrix4x4.Invert(m, out inverse)) return false;
        }
        else if (!RendererBounds(entity, m, out center, out sphere)) return false;

        foreach (ref readonly var f in foci)
        {
            if (f.Owner == entity) continue;
            var a = f.Camera;
            var b = f.Target;
            var length = Vector3.Distance(a, b);
            if (length <= margin) continue;
            b = a + (b - a) * ((length - margin) / length);
            if (hasBox)
            {
                // Into local space; the thickness becomes a margin on the box (exact for uniform scale).
                var scale = RenderQueue3D.MaxScale(m);
                var localRadius = scale > 1e-6f ? radius / scale : radius;
                if (OccluderMath.SegmentHitsBox(Vector3.Transform(a, inverse), Vector3.Transform(b, inverse), o.BoundsCenter,
                        Vector3.Abs(o.BoundsSize) * 0.5f + new Vector3(localRadius)))
                    return true;
            }
            else if (OccluderMath.SegmentHitsSphere(a, b, center, sphere + radius))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The world bounding sphere of the entity's mesh, model or LOD level 0.</summary>
    private bool RendererBounds(Entity entity, in Matrix4x4 m, out Vector3 center, out float radius)
    {
        center = default;
        radius = 0f;
        BoundingSphere bounds;
        if (meshes == null || models == null) return false;
        if (entity.TryGet<LodGroup>(out var lod) && lod.Level0.Model.IsValid && models.TryGet(lod.Level0.Model.Id, out var lodModel)) bounds = lodModel.Bounds;
        else if (entity.TryGet<LodGroup>(out lod) && lod.Level0.Mesh.IsValid && meshes.TryGet(lod.Level0.Mesh.Id, out _, out var lodMesh)) bounds = lodMesh;
        else if (entity.TryGet<MeshRenderer>(out var mesh) && meshes.TryGet(mesh.Mesh.Id, out _, out var meshBounds)) bounds = meshBounds;
        else if (entity.TryGet<ModelRenderer>(out var model) && models.TryGet(model.Model.Id, out var asset)) bounds = asset.Bounds;
        else return false;
        center = Vector3.Transform(bounds.Center, m);
        radius = bounds.Radius * RenderQueue3D.MaxScale(m);
        return true;
    }
}
