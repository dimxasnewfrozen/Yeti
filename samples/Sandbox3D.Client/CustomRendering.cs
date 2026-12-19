using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Graphics;
using Yeti.Transforms;

/// <summary>
/// M11 rendering extensibility in the 3D sandbox (client only): a sphere with a custom toon surface shader
/// (assets/toon.frag, with rim color and band count as material uniforms), a magenta spot light on the ground next to
/// it, and a game-defined renderable kind, a ring of small cubes orbiting the sphere and casting shadows.
/// </summary>
internal static class CustomRendering
{
    public static readonly Vector3 SpherePosition = new(4f, 1.1f, 5f);

    public static void Add(App app)
    {
        var ring = new OrbitRing(SpherePosition, 1.9f, 8);
        app.Resources.Get<RenderPipeline>().Add(ring); // registered while building; attached at startup
        app.OnStartup(Setup);
    }

    private static void Setup(App app)
    {
        var meshes = app.Resources.Get<Meshes>();
        var material = new Material(new Color(90, 170, 255));
        try
        {
            material.Shader = app.Resources.Get<Shaders>().LoadSurface("toon.frag");
        }
        catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
        {
            app.Log.LogWarning("No toon shader, the sphere uses the default one: {Message}", e.Message);
        }
        material.Uniforms.Set("rimColor", new Color(255, 240, 180, 230));
        material.Uniforms.Set("bands", 3f);
        app.World.CreateEntity(new Transform3D(SpherePosition), new MeshRenderer(meshes.Sphere(0.9f, 32, 32), material));

        // A spot light shining down at the sphere from the side (its local -Z), so the sphere and the orbiting ring cast
        // shadows across the pool of light (M16: SpotLight.CastShadows).
        var spotAt = SpherePosition + new Vector3(3.2f, 4.2f, 0.6f);
        var aim = SpherePosition + new Vector3(-1.2f, -1.1f, -0.2f);
        app.World.CreateEntity(new Transform3D(spotAt, LookRotation(aim - spotAt)),
            new SpotLight(new Color(255, 70, 200), 3f, range: 11f, innerAngle: 18f, outerAngle: 28f, castShadows: true));
    }

    /// <summary>A rotation whose local -Z points along <paramref name="direction"/> (y up).</summary>
    private static Quaternion LookRotation(Vector3 direction)
    {
        var view = Matrix4x4.CreateLookAt(Vector3.Zero, direction, Vector3.UnitY);
        Matrix4x4.Invert(view, out var world);
        return Quaternion.CreateFromRotationMatrix(world);
    }
}

/// <summary>
/// A custom 3D renderable: one item (the whole ring), culled by its bounding sphere, drawn as <c>count</c> lit cubes
/// circling <c>center</c>; they also cast shadows.
/// </summary>
internal sealed class OrbitRing(Vector3 center, float radius, int count) : Renderable3D
{
    private Meshes _meshes = null!;
    private Mesh _cube;
    private Material _material = new(new Color(255, 200, 60)) { Emissive = 0.2f };

    protected override void Attach(App app)
    {
        _meshes = app.Resources.Get<Meshes>();
        _cube = _meshes.Cube(0.28f);
    }

    protected override void Gather(RenderGather3D items) => items.Add(0, center, radius + 0.5f, castShadows: true);

    protected override void Draw(ReadOnlySpan<int> items, RenderPass pass) => DrawRing(pass);

    protected override void DrawShadows(ReadOnlySpan<int> items, RenderPass pass) => DrawRing(pass);

    private void DrawRing(RenderPass pass)
    {
        var spin = (float)pass.Time * 0.8f;
        for (var i = 0; i < count; i++)
        {
            var angle = spin + i * (MathF.Tau / count);
            var at = center + new Vector3(MathF.Cos(angle) * radius, 0.35f * MathF.Sin(angle * 2f), MathF.Sin(angle) * radius);
            var world = Matrix4x4.CreateFromYawPitchRoll(angle * 2f, angle, 0);
            world.Translation = at;
            pass.Mesh(_cube, _material, world);
        }
    }
}
