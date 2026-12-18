using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Yeti.Assets;

namespace Yeti.Animation;

/// <summary>
/// The timing of a model file's animation clips without animating them: each clip's name and length and its named
/// events, read from the glTF file (durations and <c>animations[i].extras.events</c>) and its
/// <see cref="AnimationEventTable"/> sidecar (<c>robot.anim.data.json</c>). Headless (Core): an authoritative server
/// uses it to run attack windows (<c>hitbox_on:sword</c> ... <c>hitbox_off:sword</c>) at the same times the client's
/// animation fires them, without loading or sampling any animation.
/// </summary>
/// <remarks>
/// <para><b>Loading.</b> <see cref="LoadNow"/> (or <c>AssetServer.Load&lt;AnimationTiming&gt;</c>) reads a <c>.gltf</c>
/// or <c>.glb</c> file; the sidecar is a dependency, so editing it hot-reloads the timing. Clip names and lengths
/// follow the client's loader exactly: names are cut to 31 characters and a clip lasts its last keyframe's time
/// rounded down to the 60 keyframes per second the client samples at, so normalized event times resolve to the same
/// seconds on both sides. Clips can also be declared in code (<see cref="AddClip"/>), e.g. for tests or clips the
/// server only knows by length.</para>
/// <para><b>Events</b> from all three sources (glTF extras, the sidecar, <see cref="AddEvent"/>) are kept per clip,
/// sorted by time; nothing deduplicates them, as on the client. <see cref="Collect"/> and <see cref="ClipPlayhead"/>
/// use the client's crossing rule (half-open spans, loops unwrapped, see the animation guide), so a server stepping a
/// playhead at the fixed rate crosses each event on the same tick a client playing the clip from the same start
/// crosses it.</para>
/// </remarks>
public sealed class AnimationTiming
{
    /// <summary>The keyframe rate the client samples glTF clips at; a clip's length is a whole number of these frames.</summary>
    public const float FramesPerSecond = 60f;

    /// <summary>The longest clip name the client keeps (raylib's 32-byte name buffer, minus the terminator).</summary>
    public const int MaxNameLength = 31;

    private readonly List<string> _names = [];
    private readonly List<float> _durations = [];
    private readonly List<List<(string Name, float Time, bool Normalized)>> _defs = [];
    private float[]?[] _times = [];
    private string[]?[] _eventNames = [];

    /// <summary>The number of clips.</summary>
    public int ClipCount => _names.Count;

    /// <summary>Clip <paramref name="clip"/>'s name.</summary>
    public string ClipName(int clip) => _names[clip];

    /// <summary>Clip <paramref name="clip"/>'s length in seconds.</summary>
    public float Duration(int clip) => _durations[clip];

    /// <summary>The index of the clip named <paramref name="name"/> (exact match first, then ignoring case), or -1.</summary>
    public int FindClip(string? name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        for (var i = 0; i < _names.Count; i++)
            if (string.Equals(_names[i], name, StringComparison.Ordinal)) return i;
        for (var i = 0; i < _names.Count; i++)
            if (string.Equals(_names[i], name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>Declares a clip of <paramref name="duration"/> seconds (or changes an existing clip's length); returns its index.</summary>
    /// <exception cref="ArgumentException">The name is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The duration is negative or not finite.</exception>
    public int AddClip(string name, float duration)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!(duration >= 0) || !float.IsFinite(duration)) throw new ArgumentOutOfRangeException(nameof(duration), duration, "The duration must be finite and not negative.");
        var index = FindExact(name);
        if (index < 0)
        {
            index = _names.Count;
            _names.Add(name);
            _durations.Add(duration);
            _defs.Add([]);
        }
        else
        {
            _durations[index] = duration;
        }
        Invalidate();
        return index;
    }

    /// <summary>
    /// Adds an event named <paramref name="name"/> to clip <paramref name="clip"/> at <paramref name="time"/> seconds, or
    /// at that fraction of its length when <paramref name="normalized"/>; times are clamped to the clip. The same call as
    /// the client's <c>Animators.AddEvent</c>, so shared code can register events on both.
    /// </summary>
    /// <exception cref="ArgumentException">The clip doesn't exist, or a name is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="time"/> is not finite.</exception>
    public void AddEvent(string clip, string name, float time, bool normalized = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!float.IsFinite(time)) throw new ArgumentOutOfRangeException(nameof(time), time, "The time must be finite.");
        var index = FindClip(clip);
        if (index < 0) throw new ArgumentException($"No clip named '{clip}'.", nameof(clip));
        _defs[index].Add((name, time, normalized));
        Invalidate();
    }

    /// <summary>Clip <paramref name="clip"/>'s event times in seconds, sorted. Pair them with <see cref="EventName"/>.</summary>
    public ReadOnlySpan<float> EventTimes(int clip)
    {
        Resolve(clip);
        return _times[clip];
    }

    /// <summary>The name of event <paramref name="index"/> of clip <paramref name="clip"/> (the order of <see cref="EventTimes"/>).</summary>
    public string EventName(int clip, int index)
    {
        Resolve(clip);
        return _eventNames[clip]![index];
    }

    /// <summary>
    /// The first time (seconds) of the event named <paramref name="name"/> on clip <paramref name="clip"/>, or -1.
    /// </summary>
    public float FindEvent(int clip, string name)
    {
        if ((uint)clip >= (uint)_names.Count) return -1f;
        Resolve(clip);
        var names = _eventNames[clip]!;
        for (var i = 0; i < names.Length; i++)
            if (string.Equals(names[i], name, StringComparison.Ordinal)) return _times[clip]![i];
        return -1f;
    }

    /// <summary>
    /// The window between the first <paramref name="onEvent"/> and the first <paramref name="offEvent"/> after it on clip
    /// <paramref name="clip"/>, in seconds. False when either is missing.
    /// </summary>
    public bool TryGetWindow(int clip, string onEvent, string offEvent, out float start, out float end)
    {
        start = end = 0f;
        if ((uint)clip >= (uint)_names.Count) return false;
        var times = EventTimes(clip);
        var names = _eventNames[clip]!;
        var on = -1;
        for (var i = 0; i < names.Length && on < 0; i++)
            if (string.Equals(names[i], onEvent, StringComparison.Ordinal)) on = i;
        if (on < 0) return false;
        for (var i = on; i < names.Length; i++)
            if (string.Equals(names[i], offEvent, StringComparison.Ordinal))
            {
                (start, end) = (times[on], times[i]);
                return true;
            }
        return false;
    }

    /// <summary>
    /// Appends to <paramref name="hits"/> the indices (into <see cref="EventTimes"/>) of the events of clip
    /// <paramref name="clip"/> that a playhead crosses moving from the stored time <paramref name="start"/> to the stored
    /// time <paramref name="end"/>, having tried to move by <paramref name="delta"/> (signed), in crossing order, at most
    /// <paramref name="max"/>. The client's rule exactly; allocation-free.
    /// </summary>
    public void Collect(int clip, float start, float end, float delta, bool loop, List<int> hits, int max = 64)
    {
        ArgumentNullException.ThrowIfNull(hits);
        if ((uint)clip >= (uint)_names.Count) return;
        EventTiming.Collect(EventTimes(clip), start, end, delta, _durations[clip], loop, max, hits);
    }

    private int FindExact(string name)
    {
        for (var i = 0; i < _names.Count; i++)
            if (string.Equals(_names[i], name, StringComparison.Ordinal)) return i;
        return -1;
    }

    private void Invalidate()
    {
        _times = new float[]?[_names.Count];
        _eventNames = new string[]?[_names.Count];
    }

    private void Resolve(int clip)
    {
        if (_times.Length != _names.Count) Invalidate();
        if (_times[clip] != null) return;
        var defs = _defs[clip];
        var duration = _durations[clip];
        var times = defs.Count == 0 ? [] : new float[defs.Count];
        var names = defs.Count == 0 ? [] : new string[defs.Count];
        for (var i = 0; i < defs.Count; i++)
        {
            var t = defs[i].Normalized ? defs[i].Time * duration : defs[i].Time;
            times[i] = Math.Clamp(float.IsFinite(t) ? t : 0f, 0f, Math.Max(duration, 0f));
            names[i] = defs[i].Name;
        }
        EventTiming.Sort(times, names);
        _times[clip] = times;
        _eventNames[clip] = names;
    }

    // ---------------------------------------------------------------- loading

    /// <summary>
    /// Reads a model file's clip timing now, through <paramref name="assets"/> (cached and hot-reloaded like any asset;
    /// the result is the current version: get it again after a reload, or keep the id from
    /// <c>assets.LoadNow&lt;AnimationTiming&gt;(path)</c>). The loader is registered by <see cref="AssetsPlugin"/>.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
    /// <exception cref="InvalidDataException">The file isn't a readable glTF/GLB.</exception>
    public static AnimationTiming LoadNow(AssetServer assets, string path)
    {
        ArgumentNullException.ThrowIfNull(assets);
        var id = assets.LoadNow<AnimationTiming>(path);
        if (!assets.TryGet<AnimationTiming>(id, out var timing))
            throw new InvalidDataException(assets.GetError(id) ?? $"'{path}' has no animation timing.");
        return timing;
    }

    /// <summary>
    /// Reads clip timing from a glTF file's bytes (<c>.gltf</c> JSON or a <c>.glb</c>) and, optionally, an
    /// <see cref="AnimationEventTable"/> file's bytes. Pure: nothing is loaded from disk.
    /// </summary>
    /// <exception cref="InvalidDataException">The bytes aren't a glTF file.</exception>
    public static AnimationTiming Read(ReadOnlySpan<byte> gltfOrGlb, ReadOnlySpan<byte> eventTable = default, ILogger? log = null)
    {
        var timing = new AnimationTiming();
        var json = GltfJson(gltfOrGlb) ?? throw new InvalidDataException("Not a glTF file: no JSON.");
        try
        {
            ReadGltf(timing, json);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"Broken glTF JSON: {e.Message}", e);
        }
        if (!eventTable.IsEmpty)
        {
            var (data, _) = DataAssets.Parse(eventTable.ToArray(), "events", typeof(AnimationEventTable), log ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            foreach (var e in ((AnimationEventTable)data).Events ?? [])
            {
                if (string.IsNullOrEmpty(e.Clip) || string.IsNullOrEmpty(e.Name) || !float.IsFinite(e.Time)) continue;
                var clip = timing.FindClip(e.Clip);
                if (clip >= 0) timing._defs[clip].Add((e.Name, e.Time, e.Normalized));
            }
            timing.Invalidate();
        }
        return timing;
    }

    /// <summary>The JSON of a .gltf, or the JSON chunk of a .glb.</summary>
    internal static byte[]? GltfJson(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == 0x46546C67) // "glTF"
        {
            if (bytes.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]) != 0x4E4F534A) return null; // "JSON"
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
            return length > 0 && 20L + length <= bytes.Length ? bytes.Slice(20, length).ToArray() : null;
        }
        return bytes.ToArray();
    }

    private static void ReadGltf(AnimationTiming timing, byte[] json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        if (!root.TryGetProperty("animations", out var animations) || animations.ValueKind != JsonValueKind.Array) return;
        root.TryGetProperty("accessors", out var accessors);
        foreach (var animation in animations.EnumerateArray())
        {
            if (animation.ValueKind != JsonValueKind.Object) continue;
            var name = animation.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            if (name.Length > MaxNameLength) name = name[..MaxNameLength];
            // The last keyframe's time: the largest "max" of the samplers' input accessors (required by the glTF spec).
            var last = 0f;
            if (animation.TryGetProperty("samplers", out var samplers) && samplers.ValueKind == JsonValueKind.Array && accessors.ValueKind == JsonValueKind.Array)
                foreach (var sampler in samplers.EnumerateArray())
                {
                    if (!sampler.TryGetProperty("input", out var input) || !input.TryGetInt32(out var a) || a < 0 || a >= accessors.GetArrayLength()) continue;
                    if (accessors[a].TryGetProperty("max", out var max) && max.ValueKind == JsonValueKind.Array && max.GetArrayLength() > 0
                        && max[0].TryGetSingle(out var t) && float.IsFinite(t))
                        last = Math.Max(last, t);
                }
            // The client samples at 60 keyframes per second, keyframe count = whole frames + 1, so the length rounds down.
            var frames = (int)(last * FramesPerSecond);
            var index = timing._names.Count;
            timing._names.Add(name);
            timing._durations.Add(frames / FramesPerSecond);
            timing._defs.Add([]);
            if (animation.TryGetProperty("extras", out var extras) && extras.ValueKind == JsonValueKind.Object
                && extras.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Array)
                foreach (var e in events.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("name", out var en) || en.ValueKind != JsonValueKind.String
                        || en.GetString() is not { Length: > 0 } eventName) continue;
                    if (e.TryGetProperty("time", out var et) && et.ValueKind == JsonValueKind.Number) timing._defs[index].Add((eventName, et.GetSingle(), false));
                    else if (e.TryGetProperty("normalizedTime", out var nt) && nt.ValueKind == JsonValueKind.Number) timing._defs[index].Add((eventName, nt.GetSingle(), true));
                }
        }
        timing.Invalidate();
    }
}

/// <summary>Loads <see cref="AnimationTiming"/> from <c>.gltf</c>/<c>.glb</c> files and their event sidecars, headless.</summary>
internal sealed class AnimationTimingLoader(ILogger? log = null) : IAssetLoader<AnimationTiming>
{
    public IReadOnlyList<string> Extensions { get; } = [".gltf", ".glb"];

    public AnimationTiming LoadOnWorker(AssetLoadContext context)
    {
        if (!context.Exists(context.Path)) throw new FileNotFoundException($"Animation file not found: {context.Path}", context.Path);
        var table = context.Dependency(AnimationEventTable.PathFor(context.Path));
        var tableBytes = context.Exists(table) ? context.ReadAllBytes(table) : [];
        return AnimationTiming.Read(context.ReadAllBytes(), tableBytes, log);
    }
}

/// <summary>
/// A headless clip playhead with the client <c>Animator</c>'s clock and event rules: for servers that run attack windows
/// from <see cref="AnimationTiming"/> data without animating. Plain data; advance it once per fixed step.
/// </summary>
public struct ClipPlayhead
{
    /// <summary>The clip's index in the <see cref="AnimationTiming"/>; -1 plays nothing.</summary>
    public int Clip;

    /// <summary>Seconds into the clip.</summary>
    public float Time;

    /// <summary>Playback speed; 1 by default.</summary>
    public float Speed;

    /// <summary>Wrap at the end; otherwise stop there and set <see cref="Finished"/>.</summary>
    public bool Loop;

    /// <summary>Whether time advances.</summary>
    public bool Playing;

    /// <summary>Set when a one-shot clip reached its end.</summary>
    public bool Finished;

    /// <summary>Plays clip <paramref name="clip"/> from its start, once (or looping).</summary>
    public ClipPlayhead(int clip, bool loop = false)
    {
        Clip = clip;
        Time = 0f;
        Speed = 1f;
        Loop = loop;
        Playing = true;
        Finished = false;
    }

    /// <summary>
    /// Advances by <paramref name="dt"/> × <see cref="Speed"/> exactly as the client's animator does (loops wrap, one-shot
    /// clips stop at their end), appending the indices of the events crossed to <paramref name="crossed"/> (read their
    /// names with <see cref="AnimationTiming.EventName"/>). Returns how many were added.
    /// </summary>
    public int Advance(AnimationTiming timing, float dt, List<int> crossed)
    {
        ArgumentNullException.ThrowIfNull(timing);
        ArgumentNullException.ThrowIfNull(crossed);
        if ((uint)Clip >= (uint)timing.ClipCount || !Playing || dt == 0) return 0;
        var duration = timing.Duration(Clip);
        var start = Time;
        var delta = dt * Speed;
        Time += delta;
        if (Loop && duration > 0)
        {
            Time %= duration;
            if (Time < 0) Time += duration;
        }
        else if (Time >= duration || Time <= 0 && Speed < 0)
        {
            Time = Math.Clamp(Time, 0f, duration);
            Playing = false;
            Finished = true;
        }
        var before = crossed.Count;
        if (delta != 0) timing.Collect(Clip, start, Time, delta, Loop, crossed);
        return crossed.Count - before;
    }
}
