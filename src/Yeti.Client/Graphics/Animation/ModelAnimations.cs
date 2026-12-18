using Yeti.Animation;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using Yeti.Assets;
using RlModelAnimation = Raylib_cs.ModelAnimation;

namespace Yeti.Graphics;

/// <summary>
/// A handle to the skeletal animation clips of one glTF/GLB file, loaded with <see cref="Models.LoadAnimations"/>.
/// Copy it freely; <c>default</c> is invalid. Play the clips with an <see cref="Animator"/>.
/// </summary>
/// <remarks>The handle wraps the clips' <see cref="AssetServer"/> id, so hot reloads swap in under the same handle and scenes save it as its path.</remarks>
public readonly struct ModelAnimations : IEquatable<ModelAnimations>, IAssetHandle<ModelAnimations>
{
    internal ModelAnimations(int id) => Id = id;

    /// <summary>The handle's id: the clips' <see cref="AssetServer"/> id, 1-based, 0 means invalid.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from <see cref="Models.LoadAnimations"/> (it may not be loaded).</summary>
    public bool IsValid => Id > 0;

    /// <summary>The <see cref="AssetServer"/> id; 0 for invalid handles.</summary>
    public int AssetId => Id;

    /// <summary>The asset type animation clips are registered under.</summary>
    public static Type AssetType => typeof(AnimationClipsAsset);

    /// <summary>A handle for an <see cref="AssetServer"/> id of <see cref="AssetType"/>.</summary>
    public static ModelAnimations FromAssetId(int id) => new(id > 0 ? id : 0);

    /// <inheritdoc />
    public bool Equals(ModelAnimations other) => Id == other.Id;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ModelAnimations other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Id;

    /// <summary>Whether two handles refer to the same clips.</summary>
    public static bool operator ==(ModelAnimations left, ModelAnimations right) => left.Equals(right);

    /// <summary>Whether two handles refer to different clips.</summary>
    public static bool operator !=(ModelAnimations left, ModelAnimations right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => IsValid ? $"ModelAnimations({Id})" : "ModelAnimations(invalid)";
}

/// <summary>The clips raylib loaded from one file (CPU-side keyframe poses only; nothing on the GPU).</summary>
internal sealed unsafe class AnimationClipsAsset
{
    /// <summary>raylib samples glTF clips at a fixed 60 keyframes per second (<c>GLTF_FRAMERATE</c>).</summary>
    public const float FramesPerSecond = 60f;

    public RlModelAnimation* Clips;
    public int Count;
    public string[] Names = [];

    /// <summary>Each clip's length in seconds, copied out of the native clips (so timing works without them).</summary>
    public float[] Durations = [];

    /// <summary>Each clip's bone count.</summary>
    public int[] BoneCounts = [];

    /// <summary>Each clip's events from the file's event table and glTF extras, in file order (times unresolved).</summary>
    public ClipEventDef[][] FileEvents = [];

    // Read on the worker, matched to clips on the main thread once raylib has named them.
    public List<ClipEventDef>[]? GltfEvents;
    public List<(string Clip, ClipEventDef Event)>? TableEvents;

    /// <summary>
    /// Keyframe poses held in managed memory instead of <see cref="Clips"/> ([clip][keyframe][bone], model space): clips
    /// built in code, and tests. Used when <see cref="Clips"/> is null.
    /// </summary>
    public BonePose[][][]? Managed;

    /// <summary>The graph runtime's resolved events per clip (seconds, sorted), for <see cref="EventsVersion"/> of the code events.</summary>
    public float[]?[] EventTimes = [];
    public string[]?[] EventNames = [];
    public int EventsVersion = -1;

    public ref RlModelAnimation this[int index] => ref Clips[index];

    /// <summary>
    /// Clip <paramref name="clip"/>'s pose at <paramref name="seconds"/> (clamped to the clip), interpolated between the
    /// two keyframes around it, into <paramref name="pose"/>. False (and <paramref name="pose"/> untouched) when the clip
    /// doesn't exist or its bone count isn't the pose's.
    /// </summary>
    public bool Sample(int clip, float seconds, Span<BonePose> pose) => SampleFrame(clip, seconds * FramesPerSecond, pose);

    /// <summary><see cref="Sample"/> at a fractional keyframe.</summary>
    public bool SampleFrame(int clip, float frame, Span<BonePose> pose)
    {
        if ((uint)clip >= (uint)Count || clip >= BoneCounts.Length || BoneCounts[clip] != pose.Length) return false;
        if (Clips != null)
        {
            ref readonly var native = ref Clips[clip];
            if (native.KeyFrameCount <= 0 || native.KeyframePoses == null) return false;
            SkinningMath.Keyframes(frame, native.KeyFrameCount, out var first, out var second, out var t);
            SkinningMath.Lerp(new ReadOnlySpan<BonePose>(native.KeyframePoses[first], pose.Length),
                new ReadOnlySpan<BonePose>(native.KeyframePoses[second], pose.Length), t, pose);
            return true;
        }
        if (Managed == null || clip >= Managed.Length || Managed[clip] is not { Length: > 0 } frames) return false;
        SkinningMath.Keyframes(frame, frames.Length, out var a, out var b, out var w);
        SkinningMath.Lerp(frames[a], frames[b], w, pose);
        return true;
    }

    /// <summary>
    /// One bone of clip <paramref name="clip"/> at <paramref name="seconds"/> (model space), for a skeleton of
    /// <paramref name="bones"/> bones; false when the clip doesn't fit it.
    /// </summary>
    public bool SampleBone(int clip, int bone, float seconds, int bones, out BonePose pose)
    {
        pose = default;
        if ((uint)clip >= (uint)Count || clip >= BoneCounts.Length || BoneCounts[clip] != bones || (uint)bone >= (uint)bones) return false;
        if (Clips != null)
        {
            ref readonly var native = ref Clips[clip];
            if (native.KeyFrameCount <= 0 || native.KeyframePoses == null) return false;
            SkinningMath.Keyframes(seconds * FramesPerSecond, native.KeyFrameCount, out var first, out var second, out var t);
            pose = SkinningMath.Lerp(((BonePose*)native.KeyframePoses[first])[bone], ((BonePose*)native.KeyframePoses[second])[bone], t);
            return true;
        }
        if (Managed == null || clip >= Managed.Length || Managed[clip] is not { Length: > 0 } frames) return false;
        SkinningMath.Keyframes(seconds * FramesPerSecond, frames.Length, out var a, out var b, out var w);
        pose = SkinningMath.Lerp(frames[a][bone], frames[b][bone], w);
        return true;
    }

    /// <summary>A clip's length in seconds: keyframes are 1/60 s apart, the last one ends the clip.</summary>
    public float Duration(int index) => Durations[index];

    /// <summary>Fills <see cref="Durations"/>, <see cref="BoneCounts"/> and <see cref="FileEvents"/> from the native clips and the staged events.</summary>
    public void Index()
    {
        Durations = new float[Count];
        BoneCounts = new int[Count];
        for (var i = 0; i < Count; i++)
        {
            Durations[i] = Math.Max(Clips[i].KeyFrameCount - 1, 0) / FramesPerSecond;
            BoneCounts[i] = Clips[i].BoneCount;
        }
        MatchEvents();
    }

    /// <summary>Distributes <see cref="GltfEvents"/> (by animation index) and <see cref="TableEvents"/> (by clip name) over the clips.</summary>
    public void MatchEvents()
    {
        var lists = new List<ClipEventDef>?[Count];
        if (GltfEvents != null)
            for (var i = 0; i < GltfEvents.Length && i < Count; i++) // raylib keeps the file's animation order
                if (GltfEvents[i] is { } list) (lists[i] ??= []).AddRange(list);
        if (TableEvents != null)
            foreach (var (clip, e) in TableEvents)
                if (Find(clip) is var index and >= 0) (lists[index] ??= []).Add(e);
        FileEvents = new ClipEventDef[Count][];
        for (var i = 0; i < Count; i++) FileEvents[i] = lists[i]?.ToArray() ?? [];
        GltfEvents = null;
        TableEvents = null;
    }

    public int Find(string? name)
    {
        if (string.IsNullOrEmpty(name)) return Count > 0 ? 0 : -1;
        for (var i = 0; i < Names.Length; i++)
            if (string.Equals(Names[i], name, StringComparison.Ordinal)) return i;
        for (var i = 0; i < Names.Length; i++)
            if (string.Equals(Names[i], name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}

/// <summary>
/// Loads animation clips from glTF/GLB files. The worker finds referenced buffers (dependencies for hot reload); raylib
/// parses the clips on the main thread, like models.
/// </summary>
/// <remarks>
/// Events come along: the sidecar <see cref="AnimationEventTable"/> (<c>&lt;name&gt;.anim.data.json</c>, a dependency
/// even before it exists, so creating or editing it hot-reloads the clips) and glTF <c>animations[i].extras.events</c>.
/// A broken event table is logged and skipped; the clips still load.
/// </remarks>
internal sealed class AnimationClipsLoader(Window window, ILogger log) : IAssetLoader<AnimationClipsAsset>
{
    public IReadOnlyList<string> Extensions { get; } = [".gltf", ".glb"];

    public AnimationClipsAsset LoadOnWorker(AssetLoadContext context)
    {
        if (!context.Exists(context.Path)) throw new FileNotFoundException($"Animation file not found: {context.Path}", context.Path);
        try
        {
            foreach (var dependency in ModelLoader.FindDependencies(context))
                context.Dependency(dependency);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException or IOException or ArgumentException)
        {
            // Only for hot reload; raylib reports a broken file when it loads it.
        }
        var asset = new AnimationClipsAsset();
        try
        {
            if (ModelLoader.GltfJson(context) is { } json) asset.GltfEvents = AnimationEventSources.FromGltf(json);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException or IOException or ArgumentException or InvalidOperationException or FormatException)
        {
            // Extras are optional; raylib reports a broken file when it loads it.
        }
        var table = AnimationEventTable.PathFor(context.Path);
        try
        {
            var full = context.Dependency(table);
            if (context.Exists(full)) asset.TableEvents = AnimationEventSources.FromTable(context.ReadAllBytes(full), full, log);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            log.LogWarning("Animation events in {Path} were skipped: {Message}", table, e.Message);
        }
        return asset;
    }

    public unsafe bool FinishOnMainThread(AnimationClipsAsset asset, AssetLoadContext context)
    {
        if (!window.IsOpen)
            throw new InvalidOperationException("Animations load with raylib: load them in app.OnStartup or in a system, not while building the app.");
        var count = 0;
        RlModelAnimation* clips;
        using (RaylibFiles.Route(context)) // the file and its buffers come from the asset server's file provider
            clips = Raylib.LoadModelAnimations(context.Path, ref count);
        if (clips == null || count <= 0)
        {
            if (clips != null) Raylib.UnloadModelAnimations(clips, count);
            throw new InvalidDataException($"No skeletal animations in '{context.Path}'.");
        }
        asset.Clips = clips;
        asset.Count = count;
        asset.Names = new string[count];
        for (var i = 0; i < count; i++) asset.Names[i] = clips[i].NameToString();
        asset.Index();
        return true;
    }

    public unsafe void Unload(AnimationClipsAsset asset)
    {
        if (asset.Clips != null) Raylib.UnloadModelAnimations(asset.Clips, asset.Count);
        asset.Clips = null;
        asset.Count = 0;
    }
}

public sealed partial class Models
{
    /// <summary>
    /// Loads the skeletal animation clips of a glTF/GLB file now, or returns the handle of the same file if they are
    /// already loaded. Adds a reference. Usually the same file as the <see cref="Model"/> they animate; the clips must
    /// use the model's skeleton. raylib samples clips at 60 keyframes per second and blends between them.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file has no animations or could not be read.</exception>
    /// <exception cref="NotSupportedException">The extension isn't .gltf or .glb.</exception>
    /// <exception cref="InvalidOperationException">The window isn't open yet.</exception>
    public ModelAnimations LoadAnimations(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!_window.IsOpen)
            throw new InvalidOperationException("Animations load with raylib: load them in app.OnStartup or in a system, not while building the app.");
        return new ModelAnimations(_assets.LoadNow<AnimationClipsAsset>(path));
    }

    /// <summary>Starts loading a file's animation clips and returns the handle at once. Adds a reference.</summary>
    public ModelAnimations LoadAnimationsAsync(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new ModelAnimations(_assets.Load<AnimationClipsAsset>(path));
    }

    /// <summary>The clips' load state.</summary>
    public LoadState GetState(ModelAnimations animations) => _assets.GetState(animations.Id);

    /// <summary>Drops a reference added by <see cref="LoadAnimations"/> or <see cref="LoadAnimationsAsync"/>; the clips are unloaded when none are left.</summary>
    public void Release(ModelAnimations animations)
    {
        if (animations.Id > 0) _assets.Release(animations.Id);
    }

    /// <summary>The number of clips; 0 while they are not loaded.</summary>
    public int ClipCount(ModelAnimations animations) =>
        _assets.TryGet<AnimationClipsAsset>(animations.Id, out var asset) ? asset.Count : 0;

    /// <summary>The name of clip <paramref name="index"/>, or null if there is no such clip (or it isn't loaded).</summary>
    public string? ClipName(ModelAnimations animations, int index) =>
        _assets.TryGet<AnimationClipsAsset>(animations.Id, out var asset) && (uint)index < (uint)asset.Count ? asset.Names[index] : null;

    /// <summary>The index of the clip named <paramref name="name"/> (exact match first, then ignoring case), or -1.</summary>
    public int FindClip(ModelAnimations animations, string name) =>
        _assets.TryGet<AnimationClipsAsset>(animations.Id, out var asset) ? asset.Find(name) : -1;

    /// <summary>Clip <paramref name="index"/>'s length in seconds, or 0.</summary>
    public float ClipDuration(ModelAnimations animations, int index) =>
        _assets.TryGet<AnimationClipsAsset>(animations.Id, out var asset) && (uint)index < (uint)asset.Count ? asset.Duration(index) : 0f;

    /// <summary>Clip <paramref name="index"/>'s number of keyframes (60 per second), or 0.</summary>
    public unsafe int ClipFrameCount(ModelAnimations animations, int index) =>
        _assets.TryGet<AnimationClipsAsset>(animations.Id, out var asset) && (uint)index < (uint)asset.Count ? asset[index].KeyFrameCount : 0;

    /// <summary>The loaded clips behind <paramref name="id"/>, resolved per frame so hot reloads apply.</summary>
    internal bool TryGetAnimations(int id, out AnimationClipsAsset asset) => _assets.TryGet(id, out asset!);
}
