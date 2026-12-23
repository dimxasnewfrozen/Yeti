namespace Yeti.Graphics;

/// <summary>What a <see cref="LodGroup"/>'s thresholds measure.</summary>
public enum LodMetric
{
    /// <summary>
    /// The object's size on screen: its bounding sphere's radius over the half-height of the view at its distance,
    /// about the fraction of the view's height it covers (1 fills it; 0.1 is a tenth). Stays right when the field of
    /// view changes (zooming in brings detail back). Thresholds are minimum sizes.
    /// </summary>
    ScreenSize,

    /// <summary>The distance from the camera to the object's bounds center, in meters. Thresholds are maximum distances.</summary>
    Distance,
}

/// <summary>Which level a <see cref="LodGroup"/> draws into shadow maps.</summary>
public enum LodShadows
{
    /// <summary>The level the camera sees (the default): shadows match the object exactly.</summary>
    SameLevel,

    /// <summary>One mesh level coarser than the camera sees (never the impostor): cheaper shadow passes.</summary>
    OneCoarser,

    /// <summary>The coarsest mesh level, always: the cheapest mesh shadows.</summary>
    Coarsest,
}

/// <summary>How an impostor (a <see cref="LodGroup"/>'s billboard level) casts shadows.</summary>
public enum ImpostorShadows
{
    /// <summary>A cheap billboard facing the light, cut out by the impostor's alpha (the default).</summary>
    Billboard,

    /// <summary>No shadow.</summary>
    None,
}

/// <summary>One level of a <see cref="LodGroup"/>: the geometry and the threshold down to which it is used.</summary>
public struct LodLevel
{
    /// <summary>The mesh to draw, with the <see cref="MeshRenderer"/>'s (or the scatter prototype's) material. Ignored if <see cref="Model"/> is set.</summary>
    public Mesh Mesh;

    /// <summary>The model to draw. A glTF model whose nodes are named <c>..._LOD0</c>, <c>..._LOD1</c>... draws only its meshes for this level's index.</summary>
    public Model Model;

    /// <summary>
    /// The level is used while the metric is at least this (<see cref="LodMetric.ScreenSize"/>) or at most this
    /// (<see cref="LodMetric.Distance"/>, meters). For the last mesh level without an impostor, below it the object
    /// isn't drawn; 0 never culls it.
    /// </summary>
    public float Threshold;

    /// <summary>A mesh level.</summary>
    public LodLevel(Mesh mesh, float threshold)
    {
        Mesh = mesh;
        Threshold = threshold;
    }

    /// <summary>A model level.</summary>
    public LodLevel(Model model, float threshold)
    {
        Model = model;
        Threshold = threshold;
    }

    /// <summary>Whether the level has geometry.</summary>
    public readonly bool IsValid => Model.IsValid || Mesh.IsValid;
}

/// <summary>
/// Level of detail: up to 4 meshes or models of decreasing detail, switched per camera by screen size or distance,
/// optionally ending in a billboard impostor. Put it on an entity with a <see cref="MeshRenderer"/> (its material, shadow
/// flags and, if <see cref="Level0"/> is empty, its mesh) or a <see cref="ModelRenderer"/> (its tint, shader and flags);
/// scatter prototypes carry one too.
/// </summary>
/// <remarks>
/// <para><b>Batching.</b> LOD objects are always drawn instanced, batched by the level each camera chose, in the
/// lit pass and every shadow pass.</para>
/// <para><b>Popping.</b> <see cref="Hysteresis"/> keeps a level until the metric has moved past its threshold by that
/// fraction, so an object at a boundary doesn't flicker. <see cref="FadeBand"/> instead crossfades two levels with a
/// screen-door dither over a band above each threshold; with a fade band the hysteresis isn't needed and is ignored.</para>
/// <para>Not for animated models (an <see cref="Animator"/> entity draws through the animation path, without LOD).</para>
/// <para>Create it with <c>new LodGroup()</c> for the defaults: <see cref="Hysteresis"/> 0.1, no fade, shadows at the
/// same level, billboard impostor shadows.</para>
/// </remarks>
public struct LodGroup : IComponent
{
    /// <summary>The maximum number of mesh levels: 4.</summary>
    public const int MaxLevels = 4;

    /// <summary>The most detailed level. Empty uses the renderer's own mesh or model, with this threshold.</summary>
    public LodLevel Level0;

    /// <summary>The second level. Empty ends the list.</summary>
    public LodLevel Level1;

    /// <summary>The third level. Empty ends the list.</summary>
    public LodLevel Level2;

    /// <summary>The fourth level. Empty ends the list.</summary>
    public LodLevel Level3;

    /// <summary>What the thresholds measure. <see cref="LodMetric.ScreenSize"/> by default.</summary>
    public LodMetric Metric;

    /// <summary>
    /// After the last mesh level, a billboard impostor baked from the most detailed level (see <see cref="Impostors"/>),
    /// used down to <see cref="ImpostorThreshold"/>. Off by default.
    /// </summary>
    public bool Impostor;

    /// <summary>The impostor is used while the metric is at least (screen size) or at most (distance) this; past it nothing is drawn. 0 never culls.</summary>
    public float ImpostorThreshold;

    /// <summary>How the impostor casts shadows. A billboard by default.</summary>
    public ImpostorShadows ImpostorShadows;

    /// <summary>The fraction past a threshold the metric must move before the level changes back, 0..0.5. Default 0.1. Ignored with a <see cref="FadeBand"/>.</summary>
    [Range(0, 0.5)]
    public float Hysteresis;

    /// <summary>
    /// The crossfade band, as a fraction of each threshold (0..1): over the band above a threshold the two levels are
    /// both drawn, dithered. 0 (the default) switches at once. Fading costs a second draw of the objects in the band;
    /// only the built-in shaders fade (custom surface shaders switch at once).
    /// </summary>
    [Range(0, 1)]
    public float FadeBand;

    /// <summary>Which level casts shadows. The same as the camera sees by default.</summary>
    public LodShadows Shadows;

    /// <summary>Creates an empty group with the defaults (hysteresis 0.1).</summary>
    public LodGroup() => Hysteresis = 0.1f;

    /// <summary>A group of mesh levels (most detailed first), each with its threshold.</summary>
    public static LodGroup FromMeshes(params ReadOnlySpan<(Mesh Mesh, float Threshold)> levels)
    {
        var group = new LodGroup();
        for (var i = 0; i < levels.Length && i < MaxLevels; i++) group.SetLevel(i, new LodLevel(levels[i].Mesh, levels[i].Threshold));
        return group;
    }

    /// <summary>
    /// A group of model levels (most detailed first). Pass the same glTF model for every level when its nodes are named
    /// <c>_LOD0</c>, <c>_LOD1</c>...: each level then draws its own nodes.
    /// </summary>
    public static LodGroup FromModels(params ReadOnlySpan<(Model Model, float Threshold)> levels)
    {
        var group = new LodGroup();
        for (var i = 0; i < levels.Length && i < MaxLevels; i++) group.SetLevel(i, new LodLevel(levels[i].Model, levels[i].Threshold));
        return group;
    }

    /// <summary>The number of mesh levels: the leading levels with geometry (an empty <see cref="Level0"/> counts when the renderer supplies it).</summary>
    public readonly int LevelCount
    {
        get
        {
            var n = 1;
            while (n < MaxLevels && GetLevel(n).IsValid) n++;
            return n;
        }
    }

    /// <summary>Level <paramref name="index"/> (0..3).</summary>
    public readonly LodLevel GetLevel(int index) => index switch
    {
        0 => Level0,
        1 => Level1,
        2 => Level2,
        3 => Level3,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    /// <summary>Sets level <paramref name="index"/> (0..3).</summary>
    public void SetLevel(int index, LodLevel level)
    {
        switch (index)
        {
            case 0: Level0 = level; break;
            case 1: Level1 = level; break;
            case 2: Level2 = level; break;
            case 3: Level3 = level; break;
            default: throw new ArgumentOutOfRangeException(nameof(index));
        }
    }
}

/// <summary>
/// Global level-of-detail settings, a resource added by <see cref="Client.ClientPlugin"/>: quality bias, switches for
/// profiling, and impostor use. Change them at any time.
/// </summary>
public sealed class Lods
{
    /// <summary>Whether LOD switching happens. Off draws every object at its most detailed level, never culled or impostored (for comparing costs). On by default.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Whether impostor levels are used. Off keeps the last mesh level out to the impostor's threshold. On by default.</summary>
    public bool ImpostorsEnabled { get; set; } = true;

    /// <summary>Multiplies every screen size (divides every distance): above 1 keeps detail further out, below 1 drops it sooner. A quality setting; default 1.</summary>
    public float Bias { get; set; } = 1f;

    /// <summary>Forces every group to this level (clamped to its levels; the impostor counts as the level after the last mesh). -1 (the default) doesn't.</summary>
    public int ForceLevel { get; set; } = -1;
}

/// <summary>Pure LOD math: the metric, level selection with hysteresis, and the crossfade. No GPU, no allocation.</summary>
internal static class LodMath
{
    /// <summary>The most slots a group has: 4 mesh levels and an impostor.</summary>
    public const int MaxSlots = LodGroup.MaxLevels + 1;

    /// <summary>
    /// The screen-size metric of a sphere of <paramref name="radius"/> at <paramref name="distance"/>:
    /// <c>radius × projScale / distance</c> for a perspective view (projScale = 1 / tan(fov/2), the projection's M22),
    /// <c>radius × projScale</c> for an orthographic one (projScale = 1 / half-height).
    /// </summary>
    public static float ScreenSize(float radius, float distance, float projScale, bool orthographic) =>
        orthographic ? radius * projScale : radius * projScale / MathF.Max(distance, 1e-4f);

    /// <summary>
    /// The metric in "bigger is more detail" form: the screen size, or for <see cref="LodMetric.Distance"/> the inverse
    /// distance. Times <paramref name="bias"/>.
    /// </summary>
    public static float Measure(LodMetric metric, float radius, float distance, float projScale, bool orthographic, float bias) =>
        (metric == LodMetric.Distance ? 1f / MathF.Max(distance, 1e-4f) : ScreenSize(radius, distance, projScale, orthographic)) * bias;

    /// <summary>A threshold in the same form as <see cref="Measure"/>: as is for screen size; 1/d for a distance (0, or anything not positive, is 0: never past it).</summary>
    public static float Threshold(LodMetric metric, float threshold) =>
        metric == LodMetric.Distance ? (threshold > 0 && float.IsFinite(threshold) ? 1f / threshold : 0f) : MathF.Max(threshold, 0f);

    /// <summary>
    /// The slot for metric <paramref name="s"/>: the first slot k with <c>s ≥ thresholds[k]</c>, or
    /// <c>thresholds.Length</c> (culled) if none.
    /// </summary>
    public static int Raw(float s, ReadOnlySpan<float> thresholds)
    {
        for (var k = 0; k < thresholds.Length; k++)
            if (s >= thresholds[k]) return k;
        return thresholds.Length;
    }

    /// <summary>
    /// The slot with hysteresis: from <paramref name="previous"/> (−1 for none), going coarser needs the metric below
    /// <c>thresholds[previous] × (1 − h)</c>, and going finer to slot k needs it at least <c>thresholds[k] × (1 + h)</c>.
    /// Returns 0..<c>thresholds.Length</c> (the last means culled).
    /// </summary>
    public static int Select(float s, ReadOnlySpan<float> thresholds, int previous, float hysteresis)
    {
        var raw = Raw(s, thresholds);
        var n = thresholds.Length;
        if (previous < 0 || previous > n || !(hysteresis > 0) || raw == previous) return raw;
        hysteresis = MathF.Min(hysteresis, 0.5f);
        if (raw > previous)
            return s >= thresholds[previous] * (1f - hysteresis) ? previous : raw; // not far enough below yet: keep it
        for (var k = raw; k < previous; k++) // finer: the finest level the metric clears with margin
            if (s >= thresholds[k] * (1f + hysteresis)) return k;
        return previous;
    }

    /// <summary>
    /// How far slot <paramref name="slot"/> has faded into the next one (0..1, 0 = all this slot): over the band from
    /// <c>thresholds[slot] × (1 + band)</c> down to the threshold. 0 when there is no band or the threshold is 0.
    /// </summary>
    public static float Fade(float s, ReadOnlySpan<float> thresholds, int slot, float band)
    {
        if (!(band > 0) || (uint)slot >= (uint)thresholds.Length) return 0f;
        var t = thresholds[slot];
        if (!(t > 0)) return 0f;
        var top = t * (1f + band);
        return s >= top ? 0f : Math.Clamp((top - s) / (top - t), 0f, 1f);
    }

    /// <summary>
    /// The crossfade code lit.frag decodes from the instance alpha: keep the fraction <paramref name="keep"/> (0..1) of the
    /// pixels, of the complementary pattern when <paramref name="mirror"/>. 127 (keep all) for a level that isn't fading.
    /// </summary>
    public static byte FadeCode(float keep, bool mirror)
    {
        var k = (byte)Math.Clamp((int)MathF.Round(keep * 127f), 0, 127);
        return mirror ? (byte)(128 + k) : k;
    }

    /// <summary>
    /// A crossfade code with a camera-occluder fade (0 none, 255 gone) folded in: it keeps the fraction
    /// (1 − fade) of the pixels the code kept, same pattern side. Unchanged when <paramref name="fade"/> is 0.
    /// </summary>
    public static byte WithOccluderFade(byte code, byte fade)
    {
        if (fade == 0) return code;
        var mirror = code >= 128;
        var keep = (mirror ? code - 128 : code) / 127f * (1f - fade / 255f);
        return FadeCode(keep, mirror);
    }

    /// <summary>
    /// The dither threshold (0..1) of the pixel whose centre is (<paramref name="x"/>, <paramref name="y"/>), as lit.frag
    /// and impostor.frag compute it: interleaved gradient noise, no repeating grid. In fixed point, exactly as the
    /// shaders do, so the result is the same bits on every backend.
    /// </summary>
    public static float Dither(float x, float y)
    {
        var cx = (uint)MathF.Floor(x) * 2u + 1u; // twice the pixel centre
        var cy = (uint)MathF.Floor(y) * 2u + 1u;
        var inner = (cx * 4398u + cy * 383u) & 131071u;           // fract(0.06711056 x + 0.00583715 y), 17-bit
        return (((inner * 13564u) >> 1) & 16777215u) / 16777216f; // fract(52.9829189 * inner), 24-bit
    }

    /// <summary>Whether a pixel with dither threshold <paramref name="t"/> (0..1) is kept by <paramref name="code"/>, as lit.frag decides.</summary>
    public static bool Keeps(byte code, float t)
    {
        var mirror = code >= 128;
        var keep = (mirror ? code - 128 : code) / 127f;
        return !((mirror ? 1f - t : t) > keep);
    }

    /// <summary>
    /// The shadow-pass slot for a camera slot <paramref name="slot"/>, by <paramref name="mode"/>: the same, one mesh level
    /// coarser, or the coarsest mesh level. The impostor slot (<paramref name="meshLevels"/>) and culled stay as they are.
    /// </summary>
    public static int ShadowSlot(int slot, int meshLevels, LodShadows mode)
    {
        if (slot >= meshLevels) return slot;
        return mode switch
        {
            LodShadows.OneCoarser => Math.Min(slot + 1, meshLevels - 1),
            LodShadows.Coarsest => meshLevels - 1,
            _ => slot,
        };
    }

    /// <summary>
    /// Fills <paramref name="thresholds"/> with a group's slot thresholds in "bigger is more detail" form: one per mesh
    /// level, then the impostor's if it has one and <paramref name="impostors"/>. Returns the slot count.
    /// </summary>
    public static int Thresholds(in LodGroup group, int meshLevels, bool impostors, Span<float> thresholds)
    {
        var n = 0;
        for (var i = 0; i < meshLevels; i++) thresholds[n++] = Threshold(group.Metric, group.GetLevel(i).Threshold);
        if (group.Impostor && impostors) thresholds[n++] = Threshold(group.Metric, group.ImpostorThreshold);
        else if (group.Impostor) thresholds[n - 1] = Threshold(group.Metric, group.ImpostorThreshold); // the last mesh level reaches as far
        return n;
    }
}

/// <summary>
/// The level each object had last frame, per camera, for hysteresis: one byte per object slot (0 = unknown, else level + 1).
/// Grows to the largest slot seen; allocates only then. Scatter instances, which aren't entities, keep theirs per field
/// and chunk (<see cref="Instances"/>).
/// </summary>
internal sealed class LodStates
{
    /// <summary>One scatter chunk's per-instance state for one camera.</summary>
    internal sealed class InstanceTable
    {
        /// <summary>Per instance: the last level + 1 (0 unknown).</summary>
        public byte[] Levels = [];
        /// <summary>Per instance: the camera-occluder fade, 0 (none) to 255 (gone).</summary>
        public byte[] Fades = [];
        public long Frame;
    }

    private readonly Dictionary<int, byte[]> _byCamera = [];
    private readonly Dictionary<(int Camera, int Field, object Chunk), InstanceTable> _instances = [];
    private (int Camera, int Field, object Chunk)[] _stale = new (int, int, object)[8];
    private byte[] _current = [];
    private int _camera;

    /// <summary>Switches to <paramref name="camera"/>'s table.</summary>
    public void Use(int camera)
    {
        _camera = camera;
        if (!_byCamera.TryGetValue(camera, out var table))
        {
            table = new byte[256];
            _byCamera[camera] = table;
        }
        _current = table;
    }

    /// <summary>The last level of <paramref name="slot"/>, or −1.</summary>
    public int Get(int slot) => (uint)slot < (uint)_current.Length ? _current[slot] - 1 : -1;

    /// <summary>Stores the level of <paramref name="slot"/> for the current camera.</summary>
    public void Set(int slot, int level, int camera)
    {
        if (slot < 0) return;
        if (slot >= _current.Length)
        {
            Array.Resize(ref _current, Math.Max(slot + 1, _current.Length * 2));
            _byCamera[camera] = _current;
        }
        _current[slot] = (byte)Math.Clamp(level + 1, 0, 255);
    }

    /// <summary>
    /// The current camera's per-instance table for one chunk (<paramref name="chunk"/>, by reference) of scatter field
    /// <paramref name="field"/>, sized for <paramref name="count"/> instances. Allocates only for a new chunk or when it
    /// grows; tables unused for a while are dropped by <see cref="Prune"/>.
    /// </summary>
    public InstanceTable Instances(int field, object chunk, int count, long frame)
    {
        var key = (_camera, field, chunk);
        if (!_instances.TryGetValue(key, out var table))
        {
            table = new InstanceTable();
            _instances[key] = table;
        }
        if (table.Levels.Length < count)
        {
            Array.Resize(ref table.Levels, count);
            Array.Resize(ref table.Fades, count);
        }
        table.Frame = frame;
        return table;
    }

    /// <summary>How many per-chunk instance tables exist (tests).</summary>
    public int InstanceTableCount => _instances.Count;

    /// <summary>Drops the instance tables not used since <paramref name="before"/> (chunks out of view, unloaded fields).</summary>
    public void Prune(long before)
    {
        var n = 0;
        foreach (var (key, table) in _instances)
        {
            if (table.Frame >= before) continue;
            if (n == _stale.Length) Array.Resize(ref _stale, n * 2);
            _stale[n++] = key;
        }
        for (var i = 0; i < n; i++)
        {
            _instances.Remove(_stale[i]);
            _stale[i] = default;
        }
    }
}

/// <summary>
/// One object's LOD decision for a camera: the primary slot (most of its pixels), and, while crossfading, the next slot
/// and the fraction of pixels it takes.
/// </summary>
internal struct LodChoice
{
    public int Slot;
    public int Next;
    public float Fade;

    /// <summary>The crossfade code for the primary slot's instances.</summary>
    public readonly byte PrimaryCode => Fade > 0 ? LodMath.FadeCode(1f - Fade, false) : (byte)127;

    /// <summary>
    /// The crossfade code for the next slot's instances: the exact complement of <see cref="PrimaryCode"/> in code steps,
    /// so with a continuous dither threshold no pixel is drawn twice or skipped where the two meet.
    /// </summary>
    public readonly byte NextCode => (byte)(128 + 127 - PrimaryCode);

    /// <summary>
    /// Chooses: with a fade band, by the metric alone (the crossfade removes popping); otherwise with hysteresis from
    /// <paramref name="previous"/>. <paramref name="force"/> ≥ 0 forces a slot.
    /// </summary>
    public static LodChoice Choose(float s, ReadOnlySpan<float> thresholds, int previous, float hysteresis, float band, int force)
    {
        var choice = new LodChoice { Next = -1 };
        if (force >= 0)
        {
            choice.Slot = Math.Min(force, thresholds.Length - 1);
            return choice;
        }
        if (band > 0)
        {
            choice.Slot = LodMath.Raw(s, thresholds);
            if (choice.Slot < thresholds.Length)
            {
                choice.Fade = LodMath.Fade(s, thresholds, choice.Slot, band);
                if (choice.Fade > 0) choice.Next = choice.Slot + 1; // == thresholds.Length: fading out to nothing
            }
            return choice;
        }
        choice.Slot = LodMath.Select(s, thresholds, previous, hysteresis);
        return choice;
    }
}
