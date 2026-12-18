using System.Numerics;
using Yeti.Graphics;
using Yeti.Scenes;

namespace Yeti.UI;

/// <summary>What a <see cref="UiWorldAnchor"/> does when its point leaves the screen or goes behind the camera.</summary>
public enum UiEdgeMode
{
    /// <summary>The element follows the point off-screen (hidden once it is <see cref="UiWorldSpace.CullMargin"/> outside, or behind the camera).</summary>
    Hide,

    /// <summary>
    /// The element stays inside the screen, inset by <see cref="UiWorldAnchor.EdgeMargin"/>, on the line from the screen
    /// center toward the point (also behind the camera): an off-screen indicator. Children with
    /// <see cref="UiAnchorPart"/> choose which parts show on and off screen.
    /// </summary>
    Clamp,
}

/// <summary>
/// Anchors a UI element (and its subtree) to a world position: an entity, or a world point, plus offsets. The element
/// is a child of a canvas (or any UI element); instead of its parent's rectangle, its <see cref="UiRect"/> resolves
/// against a zero-size rectangle at the projected point, so <c>UiRect.Center(size)</c> centers it on the point and
/// <c>UiRect.BottomCenter(Vector2.Zero, size)</c> stands it on the point (a nameplate).
/// </summary>
/// <remarks>
/// <para>Projection uses <see cref="Camera"/>, or the main camera: the main 3D camera when any <see cref="Camera3D"/>
/// exists, else the main 2D camera. The target's <c>RenderMatrix</c> is read in <see cref="Phase.PostUpdate"/> (after
/// transform propagation), so the element moves with what is drawn.</para>
/// <para>Anchored siblings draw (and are hit) far to near, after their non-anchored siblings. Distance scaling and
/// fading measure from a 3D camera; with a 2D camera the distance is 0. The result of each frame's projection is in
/// <see cref="UiWorldAnchorState"/>. Anchored elements inside a <see cref="UiStack"/> are placed by the stack instead.</para>
/// <para>Create it with the constructor: <c>default(UiWorldAnchor)</c> anchors to the world origin with no scaling.</para>
/// </remarks>
public struct UiWorldAnchor : IComponent
{
    /// <summary>The entity to follow; the null entity anchors to <see cref="Point"/>. A dead target hides the element.</summary>
    public Entity Target;

    /// <summary>The world point when <see cref="Target"/> is the null entity.</summary>
    public Vector3 Point;

    /// <summary>Added to the target's (or point's) world position, in world units (for example 2 m above a head).</summary>
    public Vector3 WorldOffset;

    /// <summary>Added after projection, in the canvas's layout units (y down).</summary>
    public Vector2 ScreenOffset;

    /// <summary>The camera to project through; the null entity (the default) uses the main camera.</summary>
    public Entity Camera;

    /// <summary>
    /// When positive, the element scales by <c>ReferenceDistance / distance</c> (clamped to <see cref="MinScale"/> ..
    /// <see cref="MaxScale"/>): full size at this distance, smaller further away. 0 (the default) keeps the canvas scale.
    /// </summary>
    public float ReferenceDistance;

    /// <summary>The smallest distance scale; 0 means no limit.</summary>
    public float MinScale;

    /// <summary>The largest distance scale; 0 means no limit.</summary>
    public float MaxScale;

    /// <summary>The distance at which fading starts (fully opaque before it).</summary>
    public float FadeStart;

    /// <summary>
    /// When positive, the element fades out between <see cref="FadeStart"/> and this distance and is hidden beyond it.
    /// 0 (the default) never fades or hides by distance.
    /// </summary>
    public float FadeEnd;

    /// <summary>What happens off-screen and behind the camera. Defaults to <see cref="UiEdgeMode.Hide"/>.</summary>
    public UiEdgeMode Edge;

    /// <summary>With <see cref="UiEdgeMode.Clamp"/>: how far inside the screen edge the point is kept, in pixels.</summary>
    public float EdgeMargin;

    /// <summary>
    /// Test whether something blocks the line from the camera to the point, through <see cref="UiWorldSpace.Occlusion"/>
    /// (the game's raycast); occluded elements are hidden, or drawn at <see cref="UiWorldSpace.OccludedAlpha"/>.
    /// </summary>
    public bool TestOcclusion;

    /// <summary>Anchors to <paramref name="target"/>, <paramref name="worldOffset"/> above or beside it.</summary>
    public UiWorldAnchor(Entity target, Vector3 worldOffset = default)
    {
        Target = target;
        WorldOffset = worldOffset;
        EdgeMargin = 24f;
    }

    /// <summary>Anchors to a fixed world point.</summary>
    public UiWorldAnchor(Vector3 point)
    {
        Point = point;
        EdgeMargin = 24f;
    }
}

/// <summary>
/// The result of projecting a <see cref="UiWorldAnchor"/>, written every frame by the UI layout. Read-only for games
/// (for example to rotate an off-screen arrow toward <see cref="EdgeDirection"/>); not saved in scenes.
/// </summary>
[Transient]
public struct UiWorldAnchorState : IComponent
{
    /// <summary>Whether the element is laid out and drawn this frame.</summary>
    public bool Visible;

    /// <summary>The point is behind the camera.</summary>
    public bool Behind;

    /// <summary>The projected point is inside the camera's viewport (and not behind it).</summary>
    public bool OnScreen;

    /// <summary>The element was clamped to the screen edge (<see cref="UiEdgeMode.Clamp"/>).</summary>
    public bool Clamped;

    /// <summary>The occlusion test reported the point blocked.</summary>
    public bool Occluded;

    /// <summary>Distance from a 3D camera to the point, in world units (0 for 2D cameras).</summary>
    public float Distance;

    /// <summary>The fade applied to the subtree, 0..1.</summary>
    public float Alpha;

    /// <summary>The distance scale applied to the subtree (1 without <see cref="UiWorldAnchor.ReferenceDistance"/>).</summary>
    public float Scale;

    /// <summary>The (possibly clamped) point in window pixels.</summary>
    public Vector2 ScreenPosition;

    /// <summary>The unit direction from the viewport center toward the point, in screen space (y down).</summary>
    public Vector2 EdgeDirection;
}

/// <summary>Which state of the nearest <see cref="UiWorldAnchor"/> above it a child shows in.</summary>
public enum UiAnchorShow
{
    /// <summary>Only while the anchor is not clamped (on screen).</summary>
    OnScreen,

    /// <summary>Only while the anchor is clamped to the screen edge: the off-screen indicator.</summary>
    OffScreen,
}

/// <summary>
/// Shows a child of an anchored element only on screen or only as the off-screen indicator
/// (<see cref="UiEdgeMode.Clamp"/>). Outside any anchor, <see cref="UiAnchorShow.OnScreen"/> parts show and
/// <see cref="UiAnchorShow.OffScreen"/> parts don't.
/// </summary>
public struct UiAnchorPart : IComponent
{
    /// <summary>When the part shows.</summary>
    public UiAnchorShow Show;

    /// <summary>Creates a part.</summary>
    public UiAnchorPart(UiAnchorShow show) => Show = show;
}

/// <summary>Tests whether something blocks the view of a world point: true when blocked.</summary>
/// <param name="from">The camera position.</param>
/// <param name="to">The anchored point.</param>
/// <param name="target">The anchor's target entity (the null entity for a point), so the test can skip it.</param>
public delegate bool UiOcclusionTest(Vector3 from, Vector3 to, Entity target);

/// <summary>
/// Settings for world-space UI (<see cref="UiWorldAnchor"/>) and the occlusion hook. A resource added by
/// <see cref="UiPlugin"/>.
/// </summary>
/// <remarks>
/// <c>Yeti.Client</c> doesn't reference physics, so occlusion is a hook the game wires:
/// <code>
/// ui.Occlusion = (from, to, target) =&gt; physics.Raycast(from, to - from, Vector3.Distance(from, to) - 0.1f, out _);
/// </code>
/// </remarks>
public sealed class UiWorldSpace
{
    /// <summary>The occlusion test for anchors with <see cref="UiWorldAnchor.TestOcclusion"/>; null (the default) never occludes.</summary>
    public UiOcclusionTest? Occlusion { get; set; }

    /// <summary>
    /// Test each anchor's occlusion every this many frames, staggered by entity, keeping the last result in between.
    /// Defaults to 1 (every frame); raise it for hundreds of tested anchors.
    /// </summary>
    public int OcclusionInterval { get; set; } = 1;

    /// <summary>The fade of an occluded element: 0 (the default) hides it.</summary>
    public float OccludedAlpha { get; set; }

    /// <summary>
    /// With <see cref="UiEdgeMode.Hide"/>, elements whose point is more than this many pixels outside the viewport are
    /// hidden (not laid out or drawn). Defaults to 128.
    /// </summary>
    public float CullMargin { get; set; } = 128f;

    /// <summary>Whether world-space anchors are laid out at all. Defaults to true.</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>Projection math for world-space UI, separate from the layout so it can be tested directly.</summary>
internal static class UiWorldProjection
{
    /// <summary>
    /// Projects <paramref name="world"/> through <paramref name="view"/> with <paramref name="anchor"/>'s options
    /// (occlusion excluded). Returns whether the element shows.
    /// </summary>
    public static bool Project(in CameraView view, Vector3 world, in UiWorldAnchor anchor, float cullMargin, out UiWorldAnchorState s)
    {
        s = new UiWorldAnchorState { Alpha = 1f, Scale = 1f };
        var vp = new Rect(view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight);
        var center = vp.Center;
        Vector2 screen, dir;
        if (view.Is3D)
        {
            var clip = Vector4.Transform(new Vector4(world, 1f), view.ViewProjection);
            s.Behind = !(clip.W > 1e-6f);
            s.Distance = Vector3.Distance(world, view.Position);
            if (!s.Behind)
            {
                screen = new Vector2(
                    vp.X + (clip.X / clip.W + 1f) * 0.5f * vp.Width,
                    vp.Y + (1f - clip.Y / clip.W) * 0.5f * vp.Height);
                dir = screen - center;
            }
            else
            {
                screen = center;
                dir = new Vector2(clip.X, -clip.Y); // behind: the unprojected direction keeps its true side
            }
        }
        else
        {
            screen = view.WorldToScreen(new Vector2(world.X, world.Y));
            dir = screen - center;
        }
        if (!float.IsFinite(screen.X) || !float.IsFinite(screen.Y)) return false;
        s.OnScreen = !s.Behind && vp.Contains(screen);
        s.EdgeDirection = dir.LengthSquared() > 1e-12f ? Vector2.Normalize(dir) : new Vector2(0, 1);

        if (anchor.FadeEnd > 0)
        {
            if (s.Distance >= anchor.FadeEnd) return false;
            if (anchor.FadeEnd > anchor.FadeStart)
                s.Alpha = 1f - Math.Clamp((s.Distance - anchor.FadeStart) / (anchor.FadeEnd - anchor.FadeStart), 0f, 1f);
        }
        if (anchor.ReferenceDistance > 0)
        {
            var k = anchor.ReferenceDistance / MathF.Max(s.Distance, 1e-3f);
            if (anchor.MinScale > 0) k = MathF.Max(k, anchor.MinScale);
            if (anchor.MaxScale > 0) k = MathF.Min(k, anchor.MaxScale);
            s.Scale = k;
        }

        if (anchor.Edge == UiEdgeMode.Clamp)
        {
            var margin = MathF.Max(0, anchor.EdgeMargin);
            var inner = new Rect(vp.X + margin, vp.Y + margin, MathF.Max(0, vp.Width - 2 * margin), MathF.Max(0, vp.Height - 2 * margin));
            if (s.Behind || !inner.Contains(screen))
            {
                var d = s.EdgeDirection;
                var hw = inner.Width * 0.5f;
                var hh = inner.Height * 0.5f;
                var t = MathF.Min(MathF.Abs(d.X) > 1e-6f ? hw / MathF.Abs(d.X) : float.PositiveInfinity,
                    MathF.Abs(d.Y) > 1e-6f ? hh / MathF.Abs(d.Y) : float.PositiveInfinity);
                if (!float.IsFinite(t)) t = 0;
                screen = inner.Center + d * t;
                s.Clamped = true;
            }
        }
        else
        {
            if (s.Behind) return false;
            var m = MathF.Max(0, cullMargin);
            if (screen.X < vp.X - m || screen.Y < vp.Y - m || screen.X > vp.Right + m || screen.Y > vp.Bottom + m) return false;
        }
        s.ScreenPosition = screen;
        s.Visible = true;
        return true;
    }

    /// <summary>The anchored world position, or false if the target is gone or has no matrix yet.</summary>
    public static bool WorldPosition(in UiWorldAnchor anchor, out Vector3 world)
    {
        if (anchor.Target == default)
        {
            world = anchor.Point + anchor.WorldOffset;
            return true;
        }
        if (!anchor.Target.IsAlive || !anchor.Target.TryGet<Transforms.RenderMatrix>(out var m))
        {
            world = default;
            return false;
        }
        world = m.Value.Translation + anchor.WorldOffset;
        return true;
    }
}
