using System.Numerics;
using Yeti.Assets;
using Yeti.Client;
using Yeti.Graphics;
using Yeti.Navigation;
using Yeti.Navigation.Physics3D;
using Yeti.Physics2D;
using Yeti.Physics3D;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Editor.Tests;

/// <summary>The M17 editor tools behind the UI: controller gizmo geometry and bridges, and the navmesh bake command.</summary>
public class GameplayToolsTests
{
    /// <summary>A Draw from a client app that is built but never started (starting it needs a GPU).</summary>
    private static Draw NewDraw()
    {
        var client = new App();
        client.AddPlugin(new ClientPlugin());
        return client.Resources.Get<Draw>();
    }

    private static readonly ControllerColors Colors = new(Color.White, Color.White, Color.White, Color.White, Color.White);

    // ---------------------------------------------------------------- controller gizmos

    [Theory]
    [InlineData(typeof(CharacterController3D), typeof(ControllerView3D))]
    [InlineData(typeof(CharacterControllerState3D), typeof(ControllerStateView3D))]
    [InlineData(typeof(ControllerHit3D), typeof(ControllerHitView3D))]
    [InlineData(typeof(CharacterController2D), typeof(ControllerView2D))]
    [InlineData(typeof(CharacterControllerState2D), typeof(ControllerStateView2D))]
    [InlineData(typeof(ControllerHit2D), typeof(ControllerHitView2D))]
    [InlineData(typeof(NavDebugTriangle), typeof(NavTriangleView))]
    [InlineData(typeof(NavDebugEdge), typeof(NavEdgeView))]
    [InlineData(typeof(NavOffMeshLink), typeof(NavLinkView))]
    [InlineData(typeof(NavAgentDebugInfo), typeof(NavAgentView))]
    public void Every_mirrored_field_exists_in_the_package_type(Type source, Type mirror)
    {
        // The compiled copies skip fields they can't find, so a renamed field would silently draw zeros.
        Assert.Empty(OptionalTypes.MissingFields(source, mirror));
    }

    [Fact]
    public void A_capsule_wireframe_has_its_rings_sides_and_caps_at_the_right_distance()
    {
        var lines = new List<(Vector3, Vector3)>();
        var up = Vector3.Normalize(new Vector3(0, 1, 1)); // a tilted Up
        ControllerDebugDraw.Capsule(lines, new Vector3(1, 2, 3), up, 0.5f, 2f);
        Assert.Equal(2 * 16 + 4 + 4 * 8, lines.Count);
        foreach (var (a, b) in lines)
            foreach (var p in (ReadOnlySpan<Vector3>)[a, b])
            {
                // Every point is on the capsule's surface: 0.5 from the segment between the cap centres.
                var d = p - new Vector3(1, 2, 3);
                var along = Math.Clamp(Vector3.Dot(d, up), -0.5f, 0.5f);
                Assert.Equal(0.5f, (d - up * along).Length(), 3);
            }
    }

    [Fact]
    public void Feet_bands_and_orientation_follow_offset_and_up()
    {
        var c = new ControllerView3D { Shape = 0, Radius = 0.4f, Height = 1.8f, Offset = new Vector3(0, 0.9f, 0), Up = new Vector3(0, 2, 0) };
        Assert.Equal(Vector3.UnitY, ControllerDebugDraw.UpOf(c));
        Assert.Equal(new Vector3(5, 0, 0), ControllerDebugDraw.Feet(new Vector3(5, 0, 0), c));
        var tooShort = c with { Height = 0.5f }; // a capsule is at least two radii tall
        Assert.Equal(0.8f, ControllerDebugDraw.HeightOf(tooShort), 5);
        var box = new ControllerView3D { Shape = 1, Size = new Vector3(2, 1, 4), Up = Vector3.UnitX };
        Assert.Equal(2f, ControllerDebugDraw.BandRadius(box));
        Assert.True(Vector3.Distance(Vector3.UnitX, Vector3.Transform(Vector3.UnitY, ControllerDebugDraw.FromUp(Vector3.UnitX))) < 1e-5f);
        Assert.True(Vector3.Distance(-Vector3.UnitY, Vector3.Transform(Vector3.UnitY, ControllerDebugDraw.FromUp(-Vector3.UnitY))) < 1e-5f);
        var (x, z) = ControllerDebugDraw.Basis(Vector3.UnitY);
        Assert.Equal(0f, Vector3.Dot(x, z), 5);
        Assert.Equal(0f, Vector3.Dot(x, Vector3.UnitY), 5);

        var c2 = new ControllerView2D { Size = new Vector2(32, 64), Up = Vector2.Zero, Offset = new Vector2(0, -32) };
        Assert.Equal(new Vector2(0, -1), ControllerDebugDraw.UpOf(c2)); // 2D is +Y down
        Assert.Equal(new Vector2(10, 0), ControllerDebugDraw.Feet(new Vector2(10, 0), c2));
        var outline = new List<(Vector2, Vector2)>();
        ControllerDebugDraw.Capsule2D(outline, Vector2.Zero, new Vector2(0, -1), new Vector2(32, 64));
        Assert.Equal(2 + 2 * 8, outline.Count);
    }

    [Fact]
    public void The_3D_bridge_draws_selected_controllers_and_every_one_on_request()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new Physics3DPlugin()));
        t.World.CreateEntity(new Transform3D(new Vector3(0, -0.5f, 0)), RigidBody3D.Static, Collider3D.Box(new Vector3(20, 1, 20)));
        var a = t.World.CreateEntity(new Transform3D(new Vector3(0, 0.05f, 0)), new CharacterController3D { Offset = new Vector3(0, 1, 0) });
        t.World.CreateEntity(new Transform3D(new Vector3(3, 0.05f, 0)), new CharacterController3D());
        var physics = t.Get<PhysicsWorld3D>();
        for (var i = 0; i < 3; i++)
        {
            physics.Move(a, new Vector3(0, -0.1f, 0));
            t.Step();
        }
        Assert.True(a.Get<CharacterControllerState3D>().IsGrounded);

        var gizmos = ControllerDebugDraw.TryCreate(t.App);
        Assert.NotNull(gizmos);
        var draw = NewDraw();
        Assert.Equal(1, gizmos.Record(draw, [a], all: false, now: 1, Colors));
        var one = draw.Count3D;
        Assert.True(one > 68, $"{one} lines: capsule, bands and ground normal");
        Assert.Equal(2, gizmos.Record(draw, [], all: true, now: 1, Colors));
        Assert.Equal(0, gizmos.Record(NewDraw(), [], all: false, now: 1, Colors));
    }

    [Fact]
    public void The_2D_bridge_binds_the_worlds_ControllerHits_and_draws_their_normals()
    {
        using var t = TestApp.Create(app => app.AddPlugin(new Physics2DPlugin()));
        t.World.CreateEntity(new Transform2D(new Vector2(0, 10)), RigidBody2D.Static, Collider2D.Box(new Vector2(2000, 20)));
        var wall = t.World.CreateEntity(new Transform2D(new Vector2(80, -50)), RigidBody2D.Static, Collider2D.Box(new Vector2(32, 100)));
        var a = t.World.CreateEntity(new Transform2D(new Vector2(0, -32.5f)), new CharacterController2D());
        var physics = t.Get<PhysicsWorld2D>();
        t.Step();
        physics.Move(a, new Vector2(0, 1));
        t.Step();

        var gizmos = ControllerDebugDraw.TryCreate(t.App);
        Assert.NotNull(gizmos);
        var quiet = NewDraw();
        Assert.Equal(1, gizmos.Record(quiet, [a], all: false, now: 1, Colors));
        var withoutWallHit = quiet.Count;

        physics.Move(a, new Vector2(64, 0)); // into the wall: the bridge reads it through its ControllerHits delegate
        Assert.Contains(physics.ControllerHits.ToArray(), h => h.Other == wall);
        var hit = NewDraw();
        Assert.Equal(1, gizmos.Record(hit, [a], all: false, now: 1.1, Colors));
        Assert.True(hit.Count > withoutWallHit, $"{hit.Count} 2D lines with the wall hit, {withoutWallHit} before");

        // The hit history ages out, and other controllers' hits aren't drawn for this selection.
        var later = NewDraw();
        gizmos.Record(later, [a], all: false, now: 100, Colors);
        Assert.True(later.Count < hit.Count);
        var none = NewDraw();
        Assert.Equal(0, gizmos.Record(none, [wall], all: false, now: 1.1, Colors));
        Assert.Equal(0, none.Count);
    }

    [Fact]
    public void Without_physics_there_are_no_controller_gizmos()
    {
        using var t = TestApp.Create();
        Assert.Null(ControllerDebugDraw.TryCreate(t.App));
    }

    // ---------------------------------------------------------------- navigation

    private static TestApp NavApp(string assets) => TestApp.Create(new TestAppOptions { AssetDirectory = assets }, app => app
        .AddPlugin(new Physics3DPlugin())
        .AddPlugin(new NavigationPhysics3DPlugin())
        .AddPlugin(new NavigationPlugin()));

    [Fact]
    public async Task The_bake_command_writes_a_navmesh_next_to_the_scene_that_loads_back()
    {
        using var dir = new TempDir();
        using var t = NavApp(dir.Path);
        t.World.CreateEntity(new Transform3D(new Vector3(0, -0.1f, 0)), RigidBody3D.Static, Collider3D.Box(new Vector3(20, 0.2f, 20)));
        t.World.CreateEntity(new Transform3D(new Vector3(0, 1, -2)), RigidBody3D.Static, Collider3D.Box(new Vector3(1, 2, 16)));
        t.World.CreateEntity(new Transform3D(new Vector3(9, 0, 0)), new NavOffMeshLink(Vector3.Zero, new Vector3(4, 0, 0)));

        var nav = NavBridge.TryCreate(t.App.Resources);
        Assert.NotNull(nav);
        var baker = new NavMeshBaker(nav, t.Get<AssetServer>());
        var settings = nav.GetSettings();
        Assert.Equal(0.5f, settings.AgentRadius);
        settings.AgentRadius = 0.3f;
        Assert.True(baker.Start("levels/arena.scene.json", settings), baker.Message);
        Assert.Equal(0.3f, t.Get<NavMesh3D>().Settings.AgentRadius);
        Assert.Equal("levels/arena.navmesh", baker.TargetPath);
        await baker.Task!.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(NavBakeState.Saved, baker.Poll());
        Assert.Contains("polygons", baker.Message);
        var file = dir["levels/arena.navmesh"];
        Assert.True(File.Exists(file));
        int polygons;
        using (var stream = File.OpenRead(file)) polygons = NavMeshData.Read(stream).PolygonCount;
        Assert.True(polygons > 0);

        // The bake itself is applied by the navmesh's own update; the debug view reads it.
        t.Step();
        Assert.True(nav.IsReady);
        var view = new NavigationDebugDraw(nav);
        var draw = NewDraw();
        view.Record(draw);
        Assert.True(view.TriangleCount > 0);
        Assert.True(draw.Count3D > view.TriangleCount * 3, "triangles, boundary edges and the link arc");

        // "Use this navmesh": a fresh navmesh follows the file.
        t.Get<NavMesh3D>().Clear();
        t.Step();
        Assert.False(nav.IsReady);
        Assert.True(baker.Use("levels/arena.navmesh"), baker.Message);
        t.WaitForAssets();
        t.Step();
        Assert.True(nav.IsReady);
        Assert.Equal(polygons, t.Get<NavMesh3D>().Data!.PolygonCount);

        // Sampling and setting a destination, as the click tool does.
        Assert.True(nav.SamplePosition(new Vector3(-5, 3, -5), 4f, out var on));
        Assert.True(MathF.Abs(on.Y) < 0.5f, on.ToString());
        var agent = t.World.CreateEntity(new Transform3D(new Vector3(-5, 0, 5)), new NavAgent());
        Assert.True(nav.IsAgent(agent));
        Assert.True(nav.SetDestination(agent, on));
        Assert.True(agent.Get<NavAgent>().HasDestination);
        Assert.Equal(on, agent.Get<NavAgent>().Destination);
    }

    [Fact]
    public void A_bake_without_geometry_sources_fails_with_a_reason()
    {
        using var dir = new TempDir();
        using var t = TestApp.Create(new TestAppOptions { AssetDirectory = dir.Path }, app => app.AddPlugin(new NavigationPlugin(new NavigationConfig { IncludeTerrain = false })));
        var nav = NavBridge.TryCreate(t.App.Resources)!;
        var baker = new NavMeshBaker(nav, t.Get<AssetServer>());
        Assert.False(baker.Start("a.scene.json", nav.GetSettings()));
        Assert.Equal(NavBakeState.Failed, baker.State);
        Assert.Contains("NavigationPhysics3DPlugin", baker.Message);
        Assert.False(baker.Start("", nav.GetSettings()));
        Assert.False(baker.Use("missing.navmesh"));
    }

    [Fact]
    public void Navmesh_paths_and_link_arcs()
    {
        Assert.Equal("a/b.navmesh", NavMeshBaker.PathFor("a/b.scene.json"));
        Assert.Equal("a/b.navmesh", NavMeshBaker.PathFor(@"a\b.json"));
        Assert.Equal("b.navmesh", NavMeshBaker.PathFor("b"));
        var mid = NavigationDebugDraw.ArcPoint(Vector3.Zero, new Vector3(4, 0, 0), 1f, 0.5f);
        Assert.Equal(new Vector3(2, 1, 0), mid);
        Assert.Equal(new Vector3(4, 0, 0), NavigationDebugDraw.ArcPoint(Vector3.Zero, new Vector3(4, 0, 0), 1f, 1f));
        Assert.NotEqual(NavigationDebugDraw.AreaColor(1), NavigationDebugDraw.AreaColor(2));
    }

    [Fact]
    public void Without_the_navigation_plugin_there_are_no_navigation_tools()
    {
        using var t = TestApp.Create();
        Assert.Null(NavBridge.TryCreate(t.App.Resources));
    }

    [Fact]
    public void Cleared_optional_bone_names_go_back_to_null()
    {
        Assert.True(FieldEditor.IsNullableString(typeof(TwoBoneIK).GetField(nameof(TwoBoneIK.MidBone))));
        Assert.True(FieldEditor.IsNullableString(typeof(TwoBoneIK).GetField(nameof(TwoBoneIK.RootBone))));
        Assert.False(FieldEditor.IsNullableString(typeof(TwoBoneIK).GetField(nameof(TwoBoneIK.Weight))));
    }

    [Fact]
    public void Degree_fields_are_listed_by_declaring_type_and_name()
    {
        Assert.Equal((0f, 90f), FieldEditor.DegreeRange(typeof(CharacterController3D).GetField(nameof(CharacterController3D.SlopeLimit))));
        Assert.Equal((0f, 90f), FieldEditor.DegreeRange(typeof(CharacterController2D).GetField(nameof(CharacterController2D.SlopeLimit))));
        Assert.Equal((0f, 180f), FieldEditor.DegreeRange(typeof(LookAtIK).GetField(nameof(LookAtIK.MaxAngle))));
        Assert.Null(FieldEditor.DegreeRange(typeof(CharacterController3D).GetField(nameof(CharacterController3D.StepHeight))));
    }
}
