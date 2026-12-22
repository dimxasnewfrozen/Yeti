using System.Globalization;
using System.Numerics;
using Yeti;
using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Wildwood.Client;

/// <summary>
/// The screen: a title card, the hint each track gives, a quiet caption at the clearing, the bow's sight and draw while
/// aiming, and the end: a fade to black, "The End", the time and the restart key. Text only, no art.
/// </summary>
internal sealed class HudSystem(HuntState hunt, ClientState state, Draw draw, Window window) : GameSystem
{
    private const float HintSeconds = 6f;
    private static readonly Color Ink = new(244, 238, 222), Shadow = new(0, 0, 0, 170);
    private int _seen;
    private string? _hint;
    private float _hintAt = -100f;
    private string _endLine = "";
    private int _generation = -1;

    protected override void OnUpdate()
    {
        if (_generation != hunt.Generation) (_generation, _seen, _hint, _hintAt) = (hunt.Generation, 0, null, -100f);
        for (; _seen < hunt.EventCount; _seen++)
        {
            var e = hunt.Events[_seen];
            if (e.Kind == HuntEventKind.TrackFound && e.Entity.IsAlive && e.Entity.TryGet<Track>(out var track) && track.Hint != null)
                (_hint, _hintAt) = (track.Hint, hunt.Elapsed);
            else if (e.Kind == HuntEventKind.Startled) (_hint, _hintAt) = ("It heard you. Walk (Shift) to stay quiet.", hunt.Elapsed);
        }
        if (state.Shot.IsAlive) return; // a golden shot
        if (state.Scripted && hunt.Phase == HuntPhase.End && hunt.PhaseTime > 2f) return;
        var screen = draw.Screen;
        float w = window.Width, h = window.Height, unit = h / 720f;
        var fade = hunt.Phase switch
        {
            HuntPhase.Fading => Math.Clamp(hunt.PhaseTime / MathF.Max(0.01f, hunt.Tuning.FadeSeconds), 0f, 1f),
            HuntPhase.End => 1f,
            _ => 0f,
        };

        // The title card.
        if (hunt.Phase == HuntPhase.Tracking && hunt.Elapsed < 7f)
        {
            var a = Alpha(hunt.Elapsed, 0.5f, 7f, 1.5f);
            Centered(screen, "W I L D W O O D", h * 0.30f, 54f * unit, a);
            Centered(screen, "Follow the stag's tracks through the old wood.", h * 0.30f + 64f * unit, 22f * unit, a * 0.9f);
        }
        // The latest track's hint.
        if (_hint != null && hunt.Phase <= HuntPhase.Stalking && hunt.Elapsed - _hintAt < HintSeconds)
            Centered(screen, _hint, h * 0.80f, 24f * unit, Alpha(hunt.Elapsed - _hintAt, 0.3f, HintSeconds, 1f));
        // The sight and the draw.
        if (hunt.Hunter.IsAlive && hunt.Hunter.TryGet<Hunter>(out var hunter) && hunter.Aiming && hunt.Phase <= HuntPhase.Stalking)
        {
            var c = new Vector2(w * 0.5f, h * 0.5f);
            var r = (14f - 8f * hunter.Draw) * unit;
            screen.CircleOutline(c, r, new Color(255, 255, 255, 200), 1.5f * unit);
            screen.Circle(c, 1.6f * unit, Ink);
            var bar = new Vector2(120f * unit, 4f * unit);
            screen.Rect(c + new Vector2(-bar.X * 0.5f, 70f * unit), bar, new Color(0, 0, 0, 120));
            var full = hunter.Draw >= 1f;
            screen.Rect(c + new Vector2(-bar.X * 0.5f, 70f * unit), new Vector2(bar.X * hunter.Draw, bar.Y), full ? new Color(255, 214, 140) : Ink);
        }
        // The keys, while tracking.
        if (hunt.Phase <= HuntPhase.Stalking && hunt.Elapsed > 7f && !state.Scripted)
            screen.Text("WASD move  -  Shift walk quietly  -  Right mouse raise the bow and look  -  Left mouse draw, release to loose",
                new Vector2(16f * unit, h - 30f * unit), 16f * unit, new Color(244, 238, 222, 150));

        // The end.
        if (fade > 0f) screen.Rect(Vector2.Zero, new Vector2(w, h), new Color(0, 0, 0, (byte)(255 * fade)));
        if (hunt.Phase == HuntPhase.End)
        {
            if (_endLine.Length == 0 || hunt.PhaseTime < 0.05f)
                _endLine = string.Create(CultureInfo.InvariantCulture, $"{(int)(hunt.Elapsed - hunt.PhaseTime) / 60}:{(int)(hunt.Elapsed - hunt.PhaseTime) % 60:00}  -  {Shots()} arrows");
            var a = Math.Clamp(hunt.PhaseTime / 1.2f, 0f, 1f);
            Centered(screen, "The End", h * 0.42f, 60f * unit, a);
            Centered(screen, _endLine, h * 0.42f + 78f * unit, 20f * unit, a * 0.8f);
            Centered(screen, "Press R to hunt again", h * 0.42f + 112f * unit, 20f * unit, a * 0.8f);
        }
    }

    private int Shots() => hunt.Hunter.IsAlive && hunt.Hunter.TryGet<Hunter>(out var h) ? h.Shots : 0;

    private void Centered(ScreenDraw screen, string text, float y, float size, float alpha)
    {
        if (alpha <= 0f) return;
        var width = draw.MeasureText(text, size).X;
        var at = new Vector2((window.Width - width) * 0.5f, y);
        screen.Text(text, at + new Vector2(0, 2f), size, Shadow with { A = (byte)(Shadow.A * alpha) });
        screen.Text(text, at, size, Ink with { A = (byte)(255 * alpha) });
    }

    /// <summary>Fades in over <paramref name="fadeIn"/>, holds, and fades out over <paramref name="fadeOut"/> before <paramref name="length"/>.</summary>
    private static float Alpha(float t, float fadeIn, float length, float fadeOut) =>
        Math.Clamp(MathF.Min(t / fadeIn, (length - t) / fadeOut), 0f, 1f);
}

/// <summary>
/// The hunt's sounds, from its events: the bow's release, an arrow landing, a hit, the stag's call when a track says it is
/// ahead, its snort when it startles. The forest's wind and birds are an ambience zone in the level.
/// </summary>
internal sealed class HuntSoundsSystem(HuntState hunt, ClientState state) : GameSystem
{
    private Sound _twang, _thunk, _hit, _call, _snort;
    private int _seen, _generation = -1;

    protected override void OnUpdate()
    {
        var audio = Resources.Get<AudioPlayer>();
        if (!_twang.IsValid)
        {
            var sounds = Resources.Get<Sounds>();
            (_twang, _thunk, _hit, _call, _snort) = (sounds.Load("sounds/bow-release.wav"), sounds.Load("sounds/arrow-thunk.wav"),
                sounds.Load("sounds/arrow-hit.wav"), sounds.Load("sounds/stag-call.wav"), sounds.Load("sounds/stag-snort.wav"));
        }
        if (_generation != hunt.Generation) (_generation, _seen) = (hunt.Generation, 0);
        for (; _seen < hunt.EventCount; _seen++)
        {
            var e = hunt.Events[_seen];
            switch (e.Kind)
            {
                case HuntEventKind.Shot: audio.Play(_twang, 0.7f); break;
                case HuntEventKind.Miss: At(audio, _thunk, e.Position, 0.8f); break;
                case HuntEventKind.Hit: At(audio, _hit, e.Position, 1f); break;
                case HuntEventKind.Startled: At(audio, _snort, e.Position, 1f); break;
                case HuntEventKind.TrackFound when e.Entity.IsAlive && e.Entity.TryGet<Track>(out var t) && t.Kind == TrackKind.Call && hunt.Creature.IsAlive:
                    At(audio, _call, hunt.Creature.WorldPosition(), 1.6f);
                    break;
            }
        }
    }

    /// <summary>Plays a sound as if from <paramref name="at"/>: quieter with distance, panned to its side of the camera.</summary>
    private void At(AudioPlayer audio, Sound sound, Vector3 at, float volume)
    {
        if (!state.Camera.IsAlive) return;
        var eye = state.Camera.WorldPosition();
        var d = Vector3.Distance(eye, at);
        var right = new Vector3(-MathF.Cos(state.LookYaw), 0, MathF.Sin(state.LookYaw));
        var pan = d > 0.01f ? Math.Clamp(Vector3.Dot(Vector3.Normalize(at - eye), right), -1f, 1f) * 0.8f : 0f;
        audio.Play(sound, Math.Clamp(volume / (1f + d / 12f), 0f, 1f), 1f, pan);
    }
}
