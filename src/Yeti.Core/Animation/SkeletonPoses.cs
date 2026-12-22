using System.Numerics;

namespace Yeti.Animation;

/// <summary>
/// A skeleton's bones: names and parents, and optionally the bind pose. Headless; the client's
/// <c>Animators</c> provides one per animated model, and servers can build their own (e.g. for ragdolls).
/// </summary>
public sealed class SkeletonDefinition
{
    private readonly string[] _names;
    private readonly int[] _parents;
    private readonly Matrix4x4[] _bind;

    /// <summary>
    /// Creates a skeleton. <paramref name="parents"/> holds each bone's parent index (-1 for a root); parents usually come
    /// before their children. <paramref name="bind"/> is each bone's bind pose relative to the entity (optional).
    /// </summary>
    /// <exception cref="ArgumentException">The arrays' lengths differ, or a parent index is out of range or the bone itself.</exception>
    public SkeletonDefinition(string[] names, int[] parents, Matrix4x4[]? bind = null)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(parents);
        if (names.Length != parents.Length || bind != null && bind.Length != names.Length)
            throw new ArgumentException("Names, parents and bind poses must have one entry per bone.");
        for (var i = 0; i < parents.Length; i++)
            if (parents[i] >= parents.Length || parents[i] < -1 || parents[i] == i) throw new ArgumentException($"Bone {i}'s parent {parents[i]} isn't another bone.", nameof(parents));
        _names = names;
        _parents = parents;
        _bind = bind ?? [];
    }

    /// <summary>The number of bones.</summary>
    public int BoneCount => _names.Length;

    /// <summary>The bone names.</summary>
    public ReadOnlySpan<string> Names => _names;

    /// <summary>Each bone's parent index, -1 for roots.</summary>
    public ReadOnlySpan<int> Parents => _parents;

    /// <summary>Each bone's bind pose relative to the entity; empty when unknown.</summary>
    public ReadOnlySpan<Matrix4x4> Bind => _bind;

    /// <summary>A bone's index by name (exact match first, then ignoring case), or -1.</summary>
    public int Find(string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        for (var i = 0; i < _names.Length; i++)
            if (string.Equals(_names[i], name, StringComparison.Ordinal)) return i;
        for (var i = 0; i < _names.Length; i++)
            if (string.Equals(_names[i], name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}

/// <summary>
/// Reads skeletons and their current poses. The client's <c>Animators</c> implements it; tests and servers can supply their own.
/// </summary>
public interface ISkeletonPoseSource
{
    /// <summary>The entity's skeleton, or null if it has none (yet).</summary>
    SkeletonDefinition? GetSkeleton(Entity entity);

    /// <summary>
    /// Writes each bone's current world matrix (the pose times the entity's current world transform) into
    /// <paramref name="world"/>, which holds one entry per bone. False if the entity has no posed skeleton.
    /// </summary>
    bool TryGetBoneWorldMatrices(Entity entity, Span<Matrix4x4> world);
}

/// <summary>One bone driven by a body: the bone's world matrix is <see cref="Offset"/> times the body's world matrix.</summary>
public struct BoneDrive
{
    /// <summary>The bone's index in the skeleton.</summary>
    public int Bone;

    /// <summary>The entity whose transform drives the bone (a ragdoll body).</summary>
    public Entity Body;

    /// <summary>The bone relative to the body (its world matrix times the inverse of the body's, at the start).</summary>
    public Matrix4x4 Offset;
}

/// <summary>
/// The headless meeting point between the code that poses skeletons (the client's <c>Animators</c>) and code that reads
/// or drives them: ragdolls (Yeti.Physics3D's <c>Ragdolls</c>) or game code. A resource; whoever needs it first inserts it.
/// </summary>
/// <remarks>
/// <para><b>Reading:</b> <see cref="Source"/> answers skeleton and pose questions; the client plugin sets it to its
/// <c>Animators</c>. Null on servers, where callers pass skeletons and poses themselves.</para>
/// <para><b>Driving:</b> <see cref="Drive"/> hands bones to bodies. Each frame the client poses each driven bone where its
/// body is drawn (its <c>RenderMatrix</c>, so interpolation stays smooth), keeps undriven bones' animated local
/// transforms under them, and blends from the animation by a weight that rises over <c>blendIn</c> seconds.
/// <see cref="Release"/> fades back to the animation over <c>blendOut</c> seconds from the last driven pose, held in
/// world space, so the bodies can go at once. A released drive is removed when the fade ends, or at once when nothing
/// consumes drives (no <see cref="Source"/>: a server).</para>
/// </remarks>
public sealed class SkeletonPoses
{
    /// <summary>The bones something else (a ragdoll) poses on one entity, and how they blend with the animation.</summary>
    internal sealed class DriveState
    {
        public BoneDrive[] Bones = [];
        public int Count;
        public float BlendIn, BlendOut;
        public bool Releasing;
        public int Version;
    }

    private readonly Dictionary<Entity, DriveState> _drives = new();
    private readonly List<Entity> _driven = [];
    private int _version;

    /// <summary>What answers skeleton and pose questions: the client's <c>Animators</c>, or the game's own. Null on servers.</summary>
    public ISkeletonPoseSource? Source { get; set; }

    /// <summary>The number of entities with a drive (including ones fading back to animation).</summary>
    public int DrivenCount => _drives.Count;

    /// <summary>
    /// Drives <paramref name="character"/>'s bones by bodies, blending in from the animation over
    /// <paramref name="blendIn"/> seconds (0: at once). Replaces an existing drive. The bones are copied.
    /// </summary>
    public void Drive(Entity character, ReadOnlySpan<BoneDrive> bones, float blendIn = 0f)
    {
        if (!_drives.TryGetValue(character, out var state))
        {
            _drives[character] = state = new DriveState();
            _driven.Add(character);
        }
        if (state.Bones.Length < bones.Length) state.Bones = new BoneDrive[bones.Length];
        bones.CopyTo(state.Bones);
        state.Count = bones.Length;
        state.BlendIn = float.IsFinite(blendIn) ? Math.Max(blendIn, 0f) : 0f;
        state.BlendOut = 0f;
        state.Releasing = false;
        state.Version = ++_version;
    }

    /// <summary>
    /// Fades <paramref name="character"/> back to its animation over <paramref name="blendOut"/> seconds, from the last
    /// driven pose. Without a <see cref="Source"/> (nothing draws it) the drive is removed at once. False if it wasn't driven.
    /// </summary>
    public bool Release(Entity character, float blendOut = 0f)
    {
        if (!_drives.TryGetValue(character, out var state)) return false;
        if (Source == null || !(blendOut > 0f) || !float.IsFinite(blendOut))
        {
            if (Source == null) return Remove(character);
            blendOut = 0f;
        }
        state.Releasing = true;
        state.BlendOut = blendOut;
        state.Version = ++_version;
        return true;
    }

    /// <summary>Removes <paramref name="character"/>'s drive at once (no fade). False if it had none.</summary>
    public bool Remove(Entity character)
    {
        if (!_drives.Remove(character)) return false;
        _driven.Remove(character);
        return true;
    }

    /// <summary>Whether <paramref name="character"/> has a drive (including a release still fading).</summary>
    public bool IsDriven(Entity character) => _drives.ContainsKey(character);

    /// <summary>The driven entities, for the code that applies the drives. Don't change drives while iterating it.</summary>
    internal List<Entity> Driven => _driven;

    internal bool TryGet(Entity character, out DriveState state) => _drives.TryGetValue(character, out state!);
}
