namespace Yeti.Graphics;

/// <summary>
/// The clip-time and crossfade arithmetic of <see cref="Animators"/>, kept apart from the raylib skinning so it can be
/// tested headless. Times are in seconds.
/// </summary>
internal static class AnimatorTiming
{
    /// <summary>
    /// Advances <paramref name="animator"/>'s clip time by <paramref name="dt"/> × <see cref="Animator.Speed"/> while it
    /// is playing: a looping clip wraps (in both directions), a one-shot clip clamps to its ends, stops and sets
    /// <see cref="Animator.Finished"/>. Returns the time to sample, clamped to 0..<paramref name="duration"/>.
    /// </summary>
    public static float Advance(ref Animator animator, float duration, float dt)
    {
        if (animator.Playing && dt != 0)
        {
            animator.Time += dt * animator.Speed;
            if (animator.Loop && duration > 0)
            {
                animator.Time %= duration;
                if (animator.Time < 0) animator.Time += duration;
            }
            else if (animator.Time >= duration || animator.Time <= 0 && animator.Speed < 0)
            {
                animator.Time = Math.Clamp(animator.Time, 0f, duration);
                animator.Playing = false;
                animator.Finished = true;
            }
        }
        return Math.Clamp(animator.Time, 0f, duration);
    }

    /// <summary>
    /// Whether switching from clip <paramref name="currentIndex"/> to <paramref name="newIndex"/> crossfades: only between
    /// two valid, different clips of the same clip set, with a positive <paramref name="fade"/>.
    /// </summary>
    public static bool StartsCrossFade(bool sameClipSet, int currentIndex, int newIndex, float fade) =>
        sameClipSet && currentIndex >= 0 && newIndex >= 0 && newIndex != currentIndex && fade > 0;

    /// <summary>
    /// Advances a running crossfade by <paramref name="dt"/>: the fade clock by |dt|, and the outgoing clip's time by
    /// dt × <paramref name="speed"/>, looping within <paramref name="previousDuration"/>. Returns the blend weight of the
    /// new clip, 0..1; the fade is over at 1.
    /// </summary>
    public static float AdvanceCrossFade(ref float elapsed, float fadeDuration, ref float previousTime, float previousDuration, float dt, float speed)
    {
        elapsed += MathF.Abs(dt);
        var blend = fadeDuration > 0 ? Math.Clamp(elapsed / fadeDuration, 0f, 1f) : 1f;
        previousTime += dt * speed;
        if (previousDuration > 0)
        {
            previousTime %= previousDuration;
            if (previousTime < 0) previousTime += previousDuration;
        }
        return blend;
    }
}
