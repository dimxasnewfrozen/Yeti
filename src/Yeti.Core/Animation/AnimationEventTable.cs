using Yeti.Assets;
using Yeti.Scenes;

namespace Yeti.Animation;

/// <summary>One event definition in an <see cref="AnimationEventTable"/>: a name at a time on a clip.</summary>
public struct AnimationClipEvent
{
    /// <summary>The clip's name (exact match first, then ignoring case, like <c>Animator.Clip</c>).</summary>
    public string? Clip;

    /// <summary>The event's name, e.g. <c>footstep</c>.</summary>
    public string? Name;

    /// <summary>Seconds into the clip, or 0..1 of its length when <see cref="Normalized"/> is set. Clamped to the clip.</summary>
    public float Time;

    /// <summary>Whether <see cref="Time"/> is a fraction of the clip's length (0.5 is halfway) rather than seconds.</summary>
    public bool Normalized;

    /// <summary>Creates a definition.</summary>
    public AnimationClipEvent(string clip, string name, float time, bool normalized = false)
    {
        Clip = clip;
        Name = name;
        Time = time;
        Normalized = normalized;
    }
}

/// <summary>
/// The animation events of one model file, stored beside it as <c>&lt;model&gt;.anim.data.json</c> (for
/// <c>robot.glb</c>, <c>robot.anim.data.json</c>) so the editor can author them as a data asset. Loaded with the
/// clips (<c>Models.LoadAnimations</c> on clients, and by <see cref="AnimationTiming"/> on servers); editing the file hot-reloads them.
/// </summary>
/// <remarks>
/// Events defined here, in the glTF file (<c>animations[i].extras.events</c>) and in code
/// (<c>Animators.AddEvent</c>, or <see cref="AnimationTiming.AddEvent"/> on servers) all fire; nothing deduplicates them.
/// </remarks>
[DataAsset, SceneName("yeti.animation-events")]
public sealed class AnimationEventTable
{
    /// <summary>The suffix that replaces a model file's extension to name its event table: <c>.anim.data.json</c>.</summary>
    public const string Suffix = ".anim.data.json";

    /// <summary>The events, in any order.</summary>
    public AnimationClipEvent[]? Events;

    /// <summary>The event table path for the model or clip file at <paramref name="modelPath"/>.</summary>
    public static string PathFor(string modelPath) => Path.ChangeExtension(modelPath, null) + Suffix;
}

