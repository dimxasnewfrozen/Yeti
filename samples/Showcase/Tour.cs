using Yeti;
using Yeti.Graphics;
using Yeti.Terrains;
using Yeti.Transforms;
using Yeti.UI;

namespace Showcase;

/// <summary>Whether the tour is playing and how far it is (seconds of game time).</summary>
internal sealed class TourState
{
    public bool Playing;
    public float Time;
    public bool PanelWasShown;

    /// <summary>Starts the tour from the beginning.</summary>
    public void Start()
    {
        Playing = true;
        Time = 0f;
    }
}

/// <summary>
/// Plays <see cref="TourPath"/>: places the camera (heights above the terrain), moves the time-of-day slider and walks
/// through the meadow. Runs on the game clock, so <c>--smoke-frames</c> captures the same frame every time; it runs after
/// the fly camera, so the keyboard and mouse don't fight it, and stops at the end, leaving the camera there.
/// </summary>
internal sealed class TourSystem(TourState tour, CameraState camera, PanelState panel, TerrainQueries terrain) : GameSystem
{
    private bool _started;

    protected override void OnUpdate()
    {
        if (!tour.Playing || !camera.Camera.IsAlive || !panel.Root.IsAlive) return;
        if (!_started)
        {
            // The panel goes away for the recording; F1 still brings it back.
            _started = true;
            tour.PanelWasShown = !panel.Root.HasTag<UiHidden>();
            if (tour.PanelWasShown) panel.Root.AddTag<UiHidden>();
        }
        else tour.Time += (float)App.Time.Delta;
        var key = TourPath.Sample(tour.Time);
        var eye = OnGround(key.Eye);
        var (yaw, pitch) = TourPath.Look(eye, OnGround(key.Target));
        (camera.Position, camera.Yaw, camera.Pitch) = (eye, yaw, pitch);
        ref var t = ref camera.Camera.Get<Transform3D>();
        t.Position = eye;
        t.Rotation = System.Numerics.Quaternion.CreateFromYawPitchRoll(yaw, pitch, 0f);
        panel.Time.Get<UiSlider>().Value = key.Day;
        var walking = key.Walk || camera.Walking;
        if (walking != camera.Camera.Has<FoliageInteractor>())
        {
            if (walking) camera.Camera.Add(new FoliageInteractor { Radius = 1.1f, Strength = 0.45f });
            else camera.Camera.Remove<FoliageInteractor>();
        }
        if (tour.Time < TourPath.Duration) return;
        tour.Playing = false;
        _started = false;
        if (tour.PanelWasShown) panel.Root.RemoveTag<UiHidden>();
    }

    private System.Numerics.Vector3 OnGround(System.Numerics.Vector3 p) =>
        p with { Y = p.Y + (terrain.SampleHeight(p with { Y = 0f }, out var ground) ? ground : Valley.Height(p.X, p.Z)) };
}
