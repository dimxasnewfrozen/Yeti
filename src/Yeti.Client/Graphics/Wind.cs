using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// The world's wind, a resource added by <see cref="Client.ClientPlugin"/>: the direction, strength and gusts
/// that move every surface with a <see cref="WindResponse"/> (<see cref="Material.Wind"/>, <see cref="ModelRenderer.Wind"/>,
/// <see cref="FoliagePrototype.Wind"/>). Hierarchical: a trunk sways from its base, branches bend and leaves flutter, and
/// gusts (a scrolling noise) travel across the world along the wind. Change it at any time from the main thread.
/// </summary>
/// <remarks>
/// <para>Nothing moves unless a surface opts in with a response: ordinary meshes have none, so existing scenes don't
/// change. <see cref="FoliageSettings"/>' wind keeps bending foliage layers from their roots (and their interaction with
/// <see cref="FoliageInteractor"/>s); this wind adds their branch bend and leaf flutter.</para>
/// <para>Native Vulkan backend (renderer v2) only; SDL3 and OpenGL draw surfaces at rest. Shadow maps move with the
/// surfaces; ray-traced effects see them at rest (<see cref="RayTracing"/>).</para>
/// <para>The time is <see cref="Time.Elapsed"/>, so fixed-step captures (goldens) are repeatable.</para>
/// </remarks>
public sealed class Wind
{
    private float _strength = 1f, _gustStrength = 0.6f, _gustScale = 40f, _defaultHeight = 8f;

    /// <summary>The wind's direction on the XZ plane (normalized when used; zero means no wind). Default (1, 0.35), as <see cref="FoliageSettings.WindDirection"/>.</summary>
    public Vector2 Direction { get; set; } = new(1f, 0.35f);

    /// <summary>
    /// How hard the steady wind blows, multiplying every <see cref="WindResponse"/>: 1 (the default) moves a surface by its
    /// response's meters, 0 stills everything.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative or not a number.</exception>
    public float Strength
    {
        get => _strength;
        set => _strength = NonNegative(value, nameof(Strength));
    }

    /// <summary>How much a gust adds to <see cref="Strength"/> at its peak. Default 0.6; 0 for a steady wind.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative or not a number.</exception>
    public float GustStrength
    {
        get => _gustStrength;
        set => _gustStrength = NonNegative(value, nameof(GustStrength));
    }

    /// <summary>The size of a gust's patch (meters): about the distance between neighbouring gusts. Default 40.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not above 0.</exception>
    public float GustScale
    {
        get => _gustScale;
        set
        {
            if (!(value > 0f)) throw new ArgumentOutOfRangeException(nameof(value), "GustScale must be above 0 meters.");
            _gustScale = value;
        }
    }

    /// <summary>How fast gusts travel along <see cref="Direction"/> (meters per second). Default 8.</summary>
    public float GustSpeed { get; set; } = 8f;

    /// <summary>How often a trunk sways (Hz). Default 0.25.</summary>
    public float TrunkFrequency { get; set; } = 0.25f;

    /// <summary>How often a branch bends (Hz). Default 0.9.</summary>
    public float BranchFrequency { get; set; } = 0.9f;

    /// <summary>How often a leaf flutters (Hz). Default 4.</summary>
    public float FlutterFrequency { get; set; } = 4f;

    /// <summary>
    /// The trunk height (object-space meters) used when a response's <see cref="WindResponse.Height"/> is 0 and the
    /// renderer doesn't know the mesh's bounds. Default 8.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Not above 0.</exception>
    public float DefaultHeight
    {
        get => _defaultHeight;
        set
        {
            if (!(value > 0f)) throw new ArgumentOutOfRangeException(nameof(value), "DefaultHeight must be above 0 meters.");
            _defaultHeight = value;
        }
    }

    private static float NonNegative(float value, string name)
    {
        if (!(value >= 0f)) throw new ArgumentOutOfRangeException(nameof(value), name + " can't be negative.");
        return value;
    }
}

/// <summary>
/// How a surface moves in the <see cref="Wind"/>: the meters its trunk, branches and leaves move at
/// <see cref="Wind.Strength"/> 1. All zero (the default) is no wind, so existing surfaces stay still.
/// </summary>
/// <remarks>
/// <para><b>Weights.</b> With <see cref="VertexColors"/> the mesh's vertex colours say what moves, the common convention
/// for wind-painted trees: <b>R</b> the leaf flutter mask (1 flutters), <b>G</b> the branch phase (0..1, so branches don't
/// move in step), <b>B</b> the branch stiffness (1 doesn't bend), <b>A</b> the trunk weight (0 at the base, 1 where the
/// trunk sway is full). Without it (the default, for CC0 meshes without painted colours) every weight comes from the
/// vertex's object-space height over <see cref="Height"/>: the trunk sway grows with its square, the branch bend and the
/// flutter with it, and the branch phase from the vertex's position. A mesh without vertex colours reads white.</para>
/// <para><b>Motion.</b> The trunk leans along the wind and sways around the lean, and sinks a little to keep its length;
/// a branch bends along the wind and up; a leaf flutters up and down along the wind, fast. Each object takes its phase
/// from where it stands and its gust from the noise there. The previous frame's wind goes into the motion vectors, so
/// temporal anti-aliasing doesn't smear.</para>
/// </remarks>
public struct WindResponse
{
    /// <summary>How far the top of the trunk moves (meters at <see cref="Wind.Strength"/> 1). Trees about 0.1 to 0.4.</summary>
    [Range(0, 4, SoftMax = 1), Unit(FieldUnit.Meters)]
    public float Trunk;

    /// <summary>How far a branch tip bends (meters at strength 1). Trees about 0.05 to 0.2.</summary>
    [Range(0, 4, SoftMax = 1), Unit(FieldUnit.Meters)]
    public float Branch;

    /// <summary>How far a leaf flutters (meters at strength 1). Leaves about 0.01 to 0.05.</summary>
    [Range(0, 4, SoftMax = 0.2), Unit(FieldUnit.Meters)]
    public float Flutter;

    /// <summary>
    /// The object-space height (meters, before the object's scale) of the trunk: the sway grows from nothing at the
    /// object's origin to full there. 0 (the default) uses the top of the mesh's bounds where the renderer knows them,
    /// else <see cref="Wind.DefaultHeight"/>; foliage uses <see cref="FoliagePrototype.BendHeight"/>.
    /// </summary>
    [Range(0), Unit(FieldUnit.Meters)]
    public float Height;

    /// <summary>Whether the weights come from the vertex colours (the convention in the remarks); false (the default) from the height.</summary>
    public bool VertexColors;

    /// <summary>A response with trunk, branch and flutter amounts (meters at <see cref="Wind.Strength"/> 1).</summary>
    public WindResponse(float trunk, float branch = 0f, float flutter = 0f)
    {
        Trunk = trunk;
        Branch = branch;
        Flutter = flutter;
    }

    /// <summary>Whether anything moves: a trunk, branch or flutter amount above 0.</summary>
    public readonly bool IsEnabled => Trunk > 0f || Branch > 0f || Flutter > 0f;
}

/// <summary>
/// The wind's draw-record values and the C# twin of yeti_wind.glsl, for the renderer, tests and tools. Pure,
/// no allocation.
/// </summary>
internal static class WindMath
{
    /// <summary>The largest amount a response member may ask for (meters): 4.</summary>
    public const float MaxAmount = 4f;

    /// <summary>
    /// The frame's wind members of the draw record: <c>yetiWind</c> (xy direction, z strength, w time),
    /// <c>yetiWindGust</c> (x gust strength, y 1 / gust scale, z gust speed, w seconds since last frame's wind, 0: none) and
    /// <c>yetiWindWave</c> (trunk, branch and flutter angular frequencies). Zero strength when the direction is zero.
    /// </summary>
    public static (Vector4 Wind, Vector4 Gust, Vector4 Wave) Frame(Wind wind, float time, float step)
    {
        var d = wind.Direction;
        d = d.LengthSquared() > 1e-12f && float.IsFinite(d.X) && float.IsFinite(d.Y) ? Vector2.Normalize(d) : Vector2.Zero;
        var still = d == Vector2.Zero;
        return (new Vector4(d, still ? 0f : wind.Strength, time),
            new Vector4(still ? 0f : wind.GustStrength, 1f / wind.GustScale, Finite(wind.GustSpeed), step > 0f && step < 0.25f ? step : 0f),
            new Vector4(Finite(wind.TrunkFrequency) * MathF.Tau, Finite(wind.BranchFrequency) * MathF.Tau, Finite(wind.FlutterFrequency) * MathF.Tau, 0f));
    }

    /// <summary>
    /// <paramref name="response"/> as the draw record's <c>yetiWindResponse</c>: trunk, branch and flutter (each clamped
    /// to 0..<see cref="MaxAmount"/>), and the trunk height (its own, else <paramref name="boundsHeight"/> when above 0,
    /// else <paramref name="defaultHeight"/>), negated for vertex-colour weights. Zero when nothing moves.
    /// </summary>
    public static Vector4 Pack(in WindResponse response, float boundsHeight, float defaultHeight)
    {
        if (!response.IsEnabled) return Vector4.Zero;
        var height = response.Height > 0f && float.IsFinite(response.Height) ? response.Height
            : boundsHeight > 0f && float.IsFinite(boundsHeight) ? boundsHeight : defaultHeight;
        height = MathF.Max(height, 0.01f);
        return new Vector4(Amount(response.Trunk), Amount(response.Branch), Amount(response.Flutter), response.VertexColors ? -height : height);
    }

    /// <summary>Whether two responses move the same (instanced batches share one): both off, or every member equal.</summary>
    public static bool Same(in WindResponse a, in WindResponse b) =>
        !a.IsEnabled && !b.IsEnabled
        || a.Trunk == b.Trunk && a.Branch == b.Branch && a.Flutter == b.Flutter && a.Height == b.Height && a.VertexColors == b.VertexColors;

    /// <summary>The top of a bounding sphere above the object's origin (meters): its center's Y plus its radius.</summary>
    public static float BoundsHeight(in BoundingSphere bounds) => bounds.Center.Y + bounds.Radius;

    /// <summary>yeti_wind.glsl's integer hash of a lattice cell, 0..1.</summary>
    public static float Hash(int x, int y)
    {
        var h = unchecked(((uint)x * 0x8da6b343u) ^ ((uint)y * 0xd8163841u));
        h = unchecked((h ^ (h >> 15)) * 0x2c1b3c6du);
        h ^= h >> 12;
        return (h & 0xffffu) / 65535f;
    }

    /// <summary>yeti_wind.glsl's smooth value noise at <paramref name="p"/>, 0..1.</summary>
    public static float Noise(Vector2 p)
    {
        var fx = MathF.Floor(p.X);
        var fy = MathF.Floor(p.Y);
        int x = (int)fx, y = (int)fy;
        var u = Smooth(p.X - fx);
        var v = Smooth(p.Y - fy);
        var a = float.Lerp(Hash(x, y), Hash(x + 1, y), u);
        var b = float.Lerp(Hash(x, y + 1), Hash(x + 1, y + 1), u);
        return float.Lerp(a, b, v);

        static float Smooth(float t) => t * t * (3f - 2f * t);
    }

    /// <summary>
    /// yeti_wind.glsl's gust (0..1) at world <paramref name="xz"/> and <paramref name="time"/>: two octaves of noise
    /// scrolling along the wind at the gust speed, shaped into patches.
    /// </summary>
    public static float Gust(Vector2 xz, Vector4 wind, Vector4 gust, float time)
    {
        var p = (xz - new Vector2(wind.X, wind.Y) * (time * gust.Z)) * gust.Y;
        var n = Noise(p) * 0.65f + Noise(p * 2.03f + new Vector2(17.3f, 5.1f)) * 0.35f;
        var t = Math.Clamp((n - 0.3f) / 0.5f, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>
    /// yeti_wind.glsl's <c>yetiWindOffset</c>: the world displacement (meters) of a vertex at object-space
    /// <paramref name="position"/> with vertex colour <paramref name="color"/> (0..1), on an object standing at world
    /// <paramref name="pivot"/>, at <paramref name="time"/>.
    /// </summary>
    public static Vector3 Offset(Vector3 position, Vector4 color, Vector3 pivot, Vector4 wind, Vector4 gust, Vector4 wave, Vector4 response, float time)
    {
        if (response == Vector4.Zero || wind.Z <= 0f && gust.X <= 0f) return Vector3.Zero;
        var height = MathF.Abs(response.W);
        var painted = response.W < 0f;
        var h = Math.Clamp(position.Y / MathF.Max(height, 0.01f), 0f, 1f);
        var trunkWeight = painted ? color.W : h * h;
        var branchWeight = painted ? 1f - color.Z : h;
        var flutterWeight = painted ? color.X : h;
        var branchPhase = painted ? color.Y : Fract(Vector3.Dot(position, new Vector3(0.37f, 0.71f, 0.53f)));
        var direction = new Vector2(wind.X, wind.Y);
        var pivotPhase = pivot.X * 0.173f + pivot.Z * 0.297f;
        var amount = wind.Z + gust.X * Gust(new Vector2(pivot.X, pivot.Z), wind, gust, time);

        var sway = MathF.Sin(time * wave.X + pivotPhase);
        var across = MathF.Sin(time * wave.X * 1.37f + pivotPhase * 2.1f);
        var trunk = (direction * (0.6f + 0.4f * sway) + new Vector2(-direction.Y, direction.X) * (0.15f * across)) * (amount * response.X * trunkWeight);

        var phase = branchPhase * MathF.Tau + pivotPhase;
        var bend = 0.5f + 0.5f * MathF.Sin(time * wave.Y + phase);
        var branch = new Vector3(direction.X, 0.3f, direction.Y) * (bend * amount * response.Y * branchWeight);

        var flutter = MathF.Sin(time * wave.Z + phase * 3f + Vector3.Dot(position, new Vector3(1.7f, 2.3f, 1.9f)));
        var leaf = new Vector3(direction.X * 0.4f, 1f, direction.Y * 0.4f) * (flutter * amount * response.Z * flutterWeight);

        var offset = new Vector3(trunk.X, 0f, trunk.Y) + branch + leaf;
        var lean = MathF.Max(position.Y, 0.05f);
        offset.Y -= MathF.Min(trunk.LengthSquared() / (2f * lean), lean * 0.9f);
        return offset;
    }

    private static float Fract(float x) => x - MathF.Floor(x);

    private static float Amount(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, MaxAmount) : 0f;

    private static float Finite(float value) => float.IsFinite(value) ? value : 0f;
}
