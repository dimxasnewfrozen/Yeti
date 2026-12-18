using System.Text.Json;
using Microsoft.Extensions.Logging;
using Yeti.Animation;
using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Graphics;

/// <summary>
/// A named event on a skeletal clip fired this frame (a footstep, a hit frame, a sound cue). Read them all from
/// <see cref="Animators.Events"/>, or handle them in a script with <c>IScriptHandler&lt;AnimationEvent&gt;</c>.
/// </summary>
/// <remarks>Plain data: <see cref="Name"/> and <see cref="Clip"/> are the strings the event was defined with, shared, not copied.</remarks>
public readonly struct AnimationEvent
{
    /// <summary>Creates an event.</summary>
    public AnimationEvent(Entity entity, string name, string clip, float time)
    {
        Entity = entity;
        Name = name;
        Clip = clip;
        Time = time;
    }

    /// <summary>The entity whose <see cref="Animator"/> crossed the event.</summary>
    public Entity Entity { get; }

    /// <summary>The event's name, e.g. <c>footstep</c>.</summary>
    public string Name { get; }

    /// <summary>The clip it belongs to (the animator's <see cref="Animator.Clip"/> as resolved to the clip's own name).</summary>
    public string Clip { get; }

    /// <summary>Where it sits in the clip, in seconds (a normalized time already multiplied by the clip's length).</summary>
    public float Time { get; }

    /// <inheritdoc />
    public override string ToString() => $"AnimationEvent({Name} @ {Clip} {Time:0.###}s, {Entity})";
}

/// <summary>An event definition as loaded from a file: a name at a (possibly normalized) time.</summary>
internal readonly record struct ClipEventDef(string Name, float Time, bool Normalized);

/// <summary>Reads event definitions from the sidecar table and from glTF animation extras (worker thread).</summary>
internal static class AnimationEventSources
{
    /// <summary>
    /// Events by glTF animation index from <c>animations[i].extras.events</c>: an array of
    /// <c>{ "name": "footstep", "time": 0.4 }</c> (seconds) or <c>{ "name": ..., "normalizedTime": 0.5 }</c>. Anything
    /// else is ignored. Null when the file has none.
    /// </summary>
    public static List<ClipEventDef>[]? FromGltf(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("animations", out var animations) || animations.ValueKind != JsonValueKind.Array) return null;
        var count = animations.GetArrayLength();
        List<ClipEventDef>[]? result = null;
        var i = 0;
        foreach (var animation in animations.EnumerateArray())
        {
            if (animation.ValueKind == JsonValueKind.Object && animation.TryGetProperty("extras", out var extras)
                && extras.ValueKind == JsonValueKind.Object && extras.TryGetProperty("events", out var events)
                && events.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in events.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("name", out var n) || n.GetString() is not { Length: > 0 } name) continue;
                    float time;
                    bool normalized;
                    if (e.TryGetProperty("time", out var t) && t.ValueKind == JsonValueKind.Number) (time, normalized) = (t.GetSingle(), false);
                    else if (e.TryGetProperty("normalizedTime", out var nt) && nt.ValueKind == JsonValueKind.Number) (time, normalized) = (nt.GetSingle(), true);
                    else continue;
                    result ??= new List<ClipEventDef>[count];
                    (result[i] ??= []).Add(new ClipEventDef(name, time, normalized));
                }
            }
            i++;
        }
        return result;
    }

    /// <summary>Parses an <see cref="AnimationEventTable"/> file; invalid entries (no clip or name, non-finite time) are skipped.</summary>
    public static List<(string Clip, ClipEventDef Event)> FromTable(byte[] utf8, string path, ILogger log)
    {
        var (data, _) = DataAssets.Parse(utf8, path, typeof(AnimationEventTable), log);
        var list = new List<(string, ClipEventDef)>();
        foreach (var e in ((AnimationEventTable)data).Events ?? [])
        {
            if (string.IsNullOrEmpty(e.Clip) || string.IsNullOrEmpty(e.Name) || !float.IsFinite(e.Time)) continue;
            list.Add((e.Clip, new ClipEventDef(e.Name, e.Time, e.Normalized)));
        }
        return list;
    }
}
