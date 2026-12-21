using System.Numerics;
using Yeti.Assets;
using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Terrains;
using Yeti.Transforms;
using Yeti.UI;

namespace Yeti.Client.Tests;

/// <summary>
/// The M18 review fixes in the renderer, window-free: shared terrain data, impostor staleness and bake budget, per-camera
/// occluder fades (entities and scatter), the transparency rule with LOD, scatter LOD hysteresis, the dither, the
/// typewriter reveal, the reverb hook's reference count and the new defaults.
/// </summary>
[Collection(ReverbProcessorCollection.Name)] // the reverb hook test: ReverbProcessor's user count is process-wide
public class RenderFixesTests
{
    private static App ClientApp(IFileProvider? files = null)
    {
        var app = files == null ? new App() : new App(new AppConfig { Assets = new AssetConfig { Files = files } });
        app.AddPlugin(new ClientPlugin(new WindowConfig { Features = ClientFeatures.None }));
        return app;
    }

    private static Matrix4x4 At(Vector3 p) => Matrix4x4.CreateTranslation(p);

    // ---------------------------------------------------------------- 1. terrain

    [Fact]
    public void Two_terrain_entities_sharing_one_asset_both_draw_at_their_own_origins()
    {
        var app = ClientApp();
        var assets = app.Resources.Get<AssetServer>();
        var data = TerrainAsset.LoadNow(assets, "yeti:terrain/flat?samples=65&size=64&chunk=16&height=50");
        var a = new Vector3(-100, 0, 0);
        var b = new Vector3(200, 5, 40);
        app.World.CreateEntity(new Terrain(data), new RenderMatrix { Value = At(a) });
        app.World.CreateEntity(new Terrain(data) { RenderLayer = 3, CastShadows = false }, new RenderMatrix { Value = At(b) });

        var kind = new TerrainKind { SkipGpu = true };
        kind.Attach(app, null!);
        var queue = new RenderQueue3D();
        kind.Gather(queue);

        Assert.Equal(1, kind.TerrainCount);  // one GPU copy of the data
        Assert.Equal(2, kind.InstanceCount); // two entities drawing it
        Assert.True(kind.SharesGpu(0, 1));
        var origins = new[] { kind.InstanceOrigin(0), kind.InstanceOrigin(1) };
        Assert.Contains(a, origins);
        Assert.Contains(b, origins);

        // 16 chunks each, around each origin, each with its own layer and shadow setting.
        var items = queue.Items.ToArray();
        Assert.Equal(32, items.Length);
        var nearA = items.Where(i => i.Center.X < 0).ToArray();
        var nearB = items.Where(i => i.Center.X > 100).ToArray();
        Assert.Equal(16, nearA.Length);
        Assert.Equal(16, nearB.Length);
        Assert.All(nearA, i => Assert.True(i.CastShadows && i.LayerBit == 1u));
        Assert.All(nearB, i => Assert.True(!i.CastShadows && i.LayerBit == 1u << 3));
        Assert.All(nearB, i => Assert.InRange(i.Center.X, b.X, b.X + 64));

        // The second entity removed: the shared copy stays for the first.
        kind.Gather(queue = new RenderQueue3D());
        Assert.Equal(1, kind.TerrainCount);
    }

    // ---------------------------------------------------------------- 2, 3. impostors

    private static (ImpostorRenderer Renderer, Impostors Settings, ImpostorRenderer.TestHooks Hooks) ImpostorRig()
    {
        var app = ClientApp();
        var settings = app.Resources.Get<Impostors>();
        var renderer = settings.Renderer!;
        var hooks = new ImpostorRenderer.TestHooks();
        renderer.Hooks = hooks;
        return (renderer, settings, hooks);
    }

    private static ImpostorSource Source(int model) => new(model, 0, 0, Color.White, 0f);

    [Fact]
    public void Impostor_bakes_are_budgeted_per_frame()
    {
        var (renderer, settings, _) = ImpostorRig();
        Assert.Equal(2, settings.MaxBakesPerFrame);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.MaxBakesPerFrame = 0);

        renderer.BeginFrame(1);
        var baked = Enumerable.Range(1, 5).Select(i => renderer.Request(Source(i))).Count(a => a != null);
        Assert.Equal(2, baked); // the rest wait (their groups draw the last mesh level meanwhile)
        Assert.Null(renderer.Request(Source(5)));
        renderer.BeginFrame(1); // a second kind gathering in the same frame: same budget
        Assert.Null(renderer.Request(Source(5)));

        renderer.BeginFrame(2);
        Assert.NotNull(renderer.Request(Source(1))); // cached: no budget used
        Assert.NotNull(renderer.Request(Source(3)));
        Assert.NotNull(renderer.Request(Source(4)));
        Assert.Null(renderer.Request(Source(5)));
        renderer.BeginFrame(3);
        Assert.NotNull(renderer.Request(Source(5)));
        Assert.Equal(5, settings.Count);
    }

    [Fact]
    public void Impostors_rebake_after_a_reload_retry_failures_and_go_with_their_asset()
    {
        var (renderer, settings, hooks) = ImpostorRig();
        var revision = 1L;
        var loaded = true;
        var fail = true;
        hooks.Revision = _ => revision;
        hooks.Loaded = _ => loaded;
        hooks.Bake = _ => fail ? null : new ImpostorAtlas();

        renderer.BeginFrame(1);
        Assert.Null(renderer.Request(Source(1))); // the bake failed: cached as failed...
        renderer.BeginFrame(2);
        fail = false;
        Assert.Null(renderer.Request(Source(1))); // ...and not retried while the asset is unchanged

        revision = 2; // the model reloaded: try again
        renderer.BeginFrame(3);
        var first = renderer.Request(Source(1));
        Assert.NotNull(first);
        renderer.BeginFrame(4);
        Assert.Same(first, renderer.Request(Source(1)));

        revision = 3; // reloaded again: a fresh atlas
        renderer.BeginFrame(5);
        var second = renderer.Request(Source(1));
        Assert.NotNull(second);
        Assert.NotSame(first, second);

        loaded = false; // unloaded: its atlas is freed at the next frame
        renderer.BeginFrame(6);
        Assert.Equal(0, settings.Count);
        Assert.Null(renderer.Peek(Source(1)));
    }

    // ---------------------------------------------------------------- 5, 8, 10. occluders per camera

    private const float Dt = 1f / 60f;

    private static (App App, CameraOccluders Occluders) OccluderApp()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        var occluders = new CameraOccluders();
        app.AddSystem(Phase.PostUpdate, new CameraOccluderSystem(occluders, null, null), SystemOrder.Engine + 70);
        app.Startup();
        return (app, occluders);
    }

    private static Entity Wall(App app, Vector3 at, int group = 0, bool fade = true) =>
        app.World.CreateEntity(new Transform3D(at, Quaternion.Identity, new Vector3(4, 3, 0.2f)),
            new CameraOccluder { BoundsSize = Vector3.One, FadeTime = 0f, Group = group, FadeWhenBlocking = fade });

    [Fact]
    public void Occluder_fades_show_only_in_the_camera_whose_focus_they_block()
    {
        var (app, occluders) = OccluderApp();
        var left = Wall(app, new Vector3(-20, 1, 5));  // between camera A and its player
        var right = Wall(app, new Vector3(20, 1, 5));  // between camera B and its player
        var camA = app.World.CreateEntity(new Camera3D());
        var camB = app.World.CreateEntity(new Camera3D());
        var minimap = app.World.CreateEntity(new Camera3D());
        app.Update(Dt);
        occluders.Focus(new Vector3(-20, 2, 10), new Vector3(-20, 1, 0), viewer: camA);
        occluders.Focus(new Vector3(20, 2, 10), new Vector3(20, 1, 0), viewer: camB);
        app.Update(Dt);

        occluders.BeginView(camA, ignore: false);
        Assert.NotEqual(0, occluders.FadeOf(left.Id, out _));
        Assert.Equal(0, occluders.FadeOf(right.Id, out _)); // the other player's wall: whole in this half of the split screen
        occluders.BeginView(camB, ignore: false);
        Assert.Equal(0, occluders.FadeOf(left.Id, out _));
        Assert.NotEqual(0, occluders.FadeOf(right.Id, out _));
        occluders.BeginView(minimap, ignore: false);
        Assert.Equal(0, occluders.FadeOf(left.Id, out _)); // no rig of its own: sees neither
        Assert.Equal(0, occluders.FadeOf(right.Id, out _));

        // Gathered once a frame, applied per camera: the same raw fade, two answers.
        var raw = occluders.RawFadeOf(left.Id, out _, out var viewers);
        occluders.BeginView(camA, ignore: false);
        Assert.Equal(raw, occluders.ForView(raw, viewers));
        occluders.BeginView(camB, ignore: false);
        Assert.Equal(0, occluders.ForView(raw, viewers));

        // A focus without a viewer and a group the game hides are seen by every camera, except one that ignores fades.
        var roof = Wall(app, new Vector3(0, 10, 50), group: 3, fade: false);
        occluders.SetGroupHidden(3, true);
        occluders.Focus(new Vector3(-20, 2, 10), new Vector3(-20, 1, 0));
        app.Update(Dt);
        occluders.BeginView(minimap, ignore: false);
        Assert.Equal(255, occluders.FadeOf(roof.Id, out _));
        Assert.NotEqual(0, occluders.FadeOf(left.Id, out _));
        occluders.BeginView(minimap, ignore: true);
        Assert.Equal(0, occluders.FadeOf(roof.Id, out _));
        Assert.Equal(0, occluders.FadeOf(left.Id, out _));
        Assert.True(CameraView.From3D(minimap, new Camera3D { IgnoreOccluderFades = true }, Matrix4x4.Identity, 8, 8).IgnoreOccluderFades);
    }

    [Fact]
    public void A_rig_registers_its_own_camera_as_the_viewer()
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        var occluders = new CameraOccluders();
        app.AddSystem(Phase.PostUpdate, new CameraRigSystem(new CameraRigs(), occluders), SystemOrder.Engine + 50);
        app.AddSystem(Phase.PostUpdate, new CameraOccluderSystem(occluders, null, null), SystemOrder.Engine + 70);
        app.Startup();
        var hero = app.World.CreateEntity(new Transform3D(Vector3.Zero));
        // Yaw 0: the camera sits on the hero's +Z side; the wall stands between them.
        var wall = app.World.CreateEntity(new Transform3D(new Vector3(0, 1.5f, 2.5f), Quaternion.Identity, new Vector3(6, 4, 0.2f)),
            new CameraOccluder { BoundsSize = Vector3.One, FadeTime = 0f });
        var camera = app.World.CreateEntity(new Transform3D(), new Camera3D(), new CameraRig
        {
            Target = hero, TargetOffset = new Vector3(0, 1, 0), Distance = 6f, Pitch = 0f, Yaw = 0f, Collision = false, FadeOccluders = true,
        });
        var other = app.World.CreateEntity(new Transform3D(), new Camera3D());
        for (var i = 0; i < 3; i++) app.Update(Dt);

        Assert.True(wall.Get<CameraOccluder>().Fade > 0f);
        occluders.BeginView(camera, ignore: false);
        Assert.NotEqual(0, occluders.FadeOf(wall.Id, out _));
        occluders.BeginView(other, ignore: false);
        Assert.Equal(0, occluders.FadeOf(wall.Id, out _));
    }

    [Fact]
    public void Occluders_close_to_the_camera_are_cut_away_instead_of_dithered()
    {
        var (app, occluders) = OccluderApp();
        var near = Wall(app, new Vector3(0, 1, 9));  // 1 m in front of the camera
        var far = Wall(app, new Vector3(0, 1, 3));
        app.Update(Dt);
        occluders.Focus(new Vector3(0, 1, 10), new Vector3(0, 1, 0));
        app.Update(Dt);
        Assert.Equal(0.7f, near.Get<CameraOccluder>().Fade, 3); // default: dithered to 30%
        occluders.CutawayDistance = 2f;
        occluders.Focus(new Vector3(0, 1, 10), new Vector3(0, 1, 0));
        app.Update(Dt);
        Assert.Equal(1f, near.Get<CameraOccluder>().Fade);
        Assert.Equal(0.7f, far.Get<CameraOccluder>().Fade, 3);
    }

    [Fact]
    public void Scatter_instances_fade_against_the_segments_the_camera_sees()
    {
        var (app, occluders) = OccluderApp();
        var cam = app.World.CreateEntity(new Camera3D());
        var other = app.World.CreateEntity(new Camera3D());
        app.World.CreateEntity(new CameraOccluder(), new Transform3D(new Vector3(100, 0, 0))); // so the pass runs
        app.Update(Dt);
        occluders.Focus(new Vector3(0, 2, 10), new Vector3(0, 1, 0), viewer: cam);
        app.Update(Dt);
        var foci = occluders.DrawnFoci;
        Assert.Equal(1, foci.Length);

        occluders.BeginView(cam, ignore: false);
        Assert.Equal((byte)MathF.Round((1f - 0.3f) * 255f), ScatterOccluders.Target(foci, occluders, new Vector3(0, 1.5f, 5), 1f, 0.3f)); // 70% gone
        Assert.Equal(0, ScatterOccluders.Target(foci, occluders, new Vector3(8, 1.5f, 5), 1f, 0.3f));  // beside the line
        Assert.Equal(255, ScatterOccluders.Target(foci, occluders, new Vector3(0, 1.5f, 5), 1f, 0f));  // opacity 0: cut away
        occluders.CutawayDistance = 5f;
        Assert.Equal(255, ScatterOccluders.Target(foci, occluders, new Vector3(0, 1.5f, 7), 1f, 0.3f)); // near the lens
        occluders.BeginView(other, ignore: false);
        Assert.Equal(0, ScatterOccluders.Target(foci, occluders, new Vector3(0, 1.5f, 5), 1f, 0.3f)); // another camera's focus

        var prototype = new ScatterPrototype();
        Assert.False(prototype.FadeAsOccluder);
        Assert.Equal(0.3f, prototype.OccluderOpacity);
    }

    // ---------------------------------------------------------------- 6, 7. transparency

    private sealed class FakeModels : IAssetLoader<ModelAsset>
    {
        public IReadOnlyList<string> Extensions { get; } = [];

        public ModelAsset LoadOnWorker(AssetLoadContext context) => new() { Bounds = new BoundingSphere(Vector3.Zero, 1f) };
    }

    private static (App App, Model Model) ModelApp()
    {
        var files = new Yeti.Testing.MemoryFileProvider(Path.Combine(Path.GetTempPath(), "yeti-render-fixes"));
        files.Write("tree.glb", [1, 2, 3]);
        var app = ClientApp(files);
        var assets = app.Resources.Get<AssetServer>();
        assets.Register<ModelAsset>(new FakeModels(), replace: true);
        return (app, Model.FromAssetId(assets.LoadNow<ModelAsset>("tree.glb")));
    }

    [Fact]
    public void Model_transparency_follows_the_material_rule_with_and_without_lod()
    {
        Assert.True(new ModelRenderer(default, new Color(255, 255, 255, 128)).IsTransparent);
        Assert.False(new ModelRenderer(default, new Color(255, 255, 255, 128)) { AlphaCutoff = 0.5f }.IsTransparent); // cut out, opaque
        Assert.False(new ModelRenderer(default, Color.White).IsTransparent);
        Assert.Equal(new Material(new Color(255, 255, 255, 128)) { AlphaCutoff = 0.5f }.IsTransparent,
            new ModelRenderer(default, new Color(255, 255, 255, 128)) { AlphaCutoff = 0.5f }.IsTransparent);

        var (app, model) = ModelApp();
        var glass = app.World.CreateEntity(new RenderMatrix { Value = At(new Vector3(0, 0, 0)) }, new ModelRenderer(model, new Color(255, 255, 255, 128)));
        var leaves = app.World.CreateEntity(new RenderMatrix { Value = At(new Vector3(5, 0, 0)) }, new ModelRenderer(model, new Color(255, 255, 255, 128)) { AlphaCutoff = 0.5f });
        var lodGlass = app.World.CreateEntity(new RenderMatrix { Value = At(new Vector3(10, 0, 0)) }, new ModelRenderer(model, new Color(255, 255, 255, 128)), new LodGroup());
        var lodLeaves = app.World.CreateEntity(new RenderMatrix { Value = At(new Vector3(15, 0, 0)) }, new ModelRenderer(model, new Color(255, 255, 255, 128)) { AlphaCutoff = 0.5f }, new LodGroup());
        _ = (glass, leaves, lodGlass, lodLeaves);

        var queue = new RenderQueue3D();
        var plain = new ModelRendererKind();
        plain.Attach(app, null!);
        plain.Gather(queue);
        var lod = new LodRendererKind();
        lod.Attach(app, null!);
        lod.Gather(queue);
        var items = queue.Items.ToArray();
        Assert.Equal(4, items.Length);
        bool TransparentAt(float x) => items.Single(i => MathF.Abs(i.Center.X - x) < 0.01f).Transparent;
        Assert.True(TransparentAt(0));
        Assert.False(TransparentAt(5));
        Assert.True(TransparentAt(10));  // a LOD'd translucent model draws in the transparent pass too
        Assert.False(TransparentAt(15));
        Assert.All(items.Where(i => i.Transparent), i => Assert.False(i.CastShadows));
    }

    // ---------------------------------------------------------------- 9. scatter hysteresis

    [Fact]
    public void Scatter_instances_keep_their_level_inside_the_hysteresis_band()
    {
        var view = new LodView();
        view.Begin(CameraView.From3D(default, new Camera3D(), Matrix4x4.Identity, 800, 600));
        var group = new LodGroup { Metric = LodMetric.Distance, Hysteresis = 0.2f };
        var lods = new Lods();
        float[] thresholds = [LodMath.Threshold(LodMetric.Distance, 50f), LodMath.Threshold(LodMetric.Distance, 100f)];
        var table = view.States.Instances(field: 7, chunk: new object(), count: 4, frame: 1);
        Assert.Equal(4, table.Levels.Length);

        int At(float distance, ref byte state) => view.Choose(group, lods, thresholds, new Vector3(0, 0, -distance), 1f, ref state, store: true).Slot;
        ref var s = ref table.Levels[2];
        Assert.Equal(0, At(45f, ref s));
        Assert.Equal(0, At(52f, ref s)); // just past 50 m: kept (needs 1/52 < 0.8/50, past 62.5 m)
        Assert.Equal(1, At(65f, ref s));
        Assert.Equal(1, At(48f, ref s)); // back inside 50 m: kept until 1/d ≥ 1.2/50 (41.7 m)
        Assert.Equal(0, At(40f, ref s));
        byte fresh = 0;
        Assert.Equal(1, At(52f, ref fresh)); // without state, the raw level: it would pop at the threshold

        // Tables are per camera, field and chunk; unused ones are pruned.
        var chunk = new object();
        Assert.Same(view.States.Instances(1, chunk, 4, 10), view.States.Instances(1, chunk, 2, 11));
        Assert.NotSame(view.States.Instances(1, chunk, 4, 11), view.States.Instances(2, chunk, 4, 11));
        view.States.Prune(before: 11);
        Assert.Equal(2, view.States.InstanceTableCount);
    }

    // ---------------------------------------------------------------- 10. dither

    [Fact]
    public void The_dither_is_exact_fixed_point_matching_the_shaders()
    {
        // M20: integer arithmetic, so GL and SPIR-V compilers (and this mirror) agree bit for bit. Every value is a
        // multiple of 2^-24 in (0, 1), the same for any point inside a pixel, and spread evenly like the float IGN.
        var bins = new int[16];
        for (var y = 0; y < 64; y++)
            for (var x = 0; x < 64; x++)
            {
                var t = LodMath.Dither(x + 0.5f, y + 0.5f);
                Assert.InRange(t, 1f / 16777216f, 1f - 1f / 16777216f);
                Assert.Equal(t, MathF.Round(t * 16777216f) / 16777216f);
                Assert.Equal(t, LodMath.Dither(x + 0.1f, y + 0.9f));
                bins[(int)(t * 16)]++;
            }
        Assert.All(bins, n => Assert.InRange(n, 256 * 3 / 4, 256 * 5 / 4)); // 4,096 pixels, 256 per bin when even
        Assert.Equal((((4398u * 7 + 383u * 15) & 131071u) * 13564u >> 1) & 16777215u, (uint)(LodMath.Dither(3.5f, 7.5f) * 16777216f));
        foreach (var shader in new[] { "lit.frag", "impostor.frag" })
            Assert.Contains("((inner * 13564u) >> 1) & 16777215u", LitShader.ReadResource(shader));
    }

    [Fact]
    public void The_dither_has_no_small_repeating_grid()
    {
        // A 4x4 ordered matrix repeats every 4 pixels; the interleaved gradient noise doesn't.
        var repeats = 0;
        for (var y = 0; y < 32; y++)
            for (var x = 0; x < 32; x++)
                if (MathF.Abs(LodMath.Dither(x + 0.5f, y + 0.5f) - LodMath.Dither(x + 4.5f, y + 0.5f)) < 1e-4f) repeats++;
        Assert.True(repeats < 32, $"{repeats} of 1024 pixels repeat 4 px later");
        var frag = LitShader.ReadResource("lit.frag");
        Assert.Contains("yetiDither", frag);
        Assert.DoesNotContain("yetiBayer", frag);
        // The occluder fade's pattern is decorrelated from the crossfade's (transposed). Updated in M23 A6c: since A6b both read
        // yetiFragCoord, which keeps the pattern on the native window.
        Assert.Contains("yetiFragCoord().yx", frag);
    }

    // ---------------------------------------------------------------- 11. settings

    [Fact]
    public void Ssao_blur_sharpness_and_decal_routing_are_settings()
    {
        Assert.Equal(40f, AmbientOcclusion.DefaultBlurSharpness);
        Assert.Equal(AmbientOcclusion.DefaultBlurSharpness, new PostProcess().AmbientOcclusion.BlurSharpness);
#pragma warning disable CS0618 // testing the deprecated field
        Assert.Equal(AmbientOcclusion.DefaultBlurSharpness, new Ssao().BlurSharpness);
        Assert.Equal(Ssao.DefaultBlurSharpness, new PostProcess().Ssao.BlurSharpness);
#pragma warning restore CS0618
        var decals = new Decals();
        Assert.True(decals.WindowCamerasUsePostBuffer);
        decals.WindowCamerasUsePostBuffer = false;
        Assert.False(decals.WindowCamerasUsePostBuffer);
    }

    // ---------------------------------------------------------------- 12. typewriter

    [Fact]
    public void Plain_text_reveal_counts_characters_and_surrogate_pairs()
    {
        Assert.Equal(0, UiTextDraw.RevealIndex("Hello", 0));
        Assert.Equal(3, UiTextDraw.RevealIndex("Hello", 3));
        Assert.Equal(5, UiTextDraw.RevealIndex("Hello", 99));
        Assert.Equal(3, UiTextDraw.RevealIndex("a\U0001F600b", 2)); // the emoji is one character, two chars of string
        Assert.Null(new UiText("x").MaxVisibleCharacters); // all of it by default
    }

    // ---------------------------------------------------------------- 13. reverb

    [Fact]
    public void The_reverb_hook_is_reference_counted_across_apps()
    {
        var device = new Yeti.Backend.SilentAudio(simulateDevice: true);
        ReverbProcessor.Attach(device); // App 1
        ReverbProcessor.Attach(device); // App 2
        ReverbProcessor.Detach(); // App 2 goes away: App 1 keeps its reverb
        Assert.Equal(1, device.SendProcessors);
        Assert.Equal(1, ReverbProcessor.Users);
        ReverbProcessor.Detach();
        ReverbProcessor.Detach(); // an extra detach is harmless
        Assert.Equal(0, device.SendProcessors);
        Assert.Equal(0, ReverbProcessor.Users);
    }

    // ---------------------------------------------------------------- 14. overlay

    [Fact]
    public void The_stats_overlay_starts_hidden()
    {
        Assert.False(new Yeti.Editor.DebugOverlayConfig().StartVisible);
        Assert.False(new Yeti.Editor.EditorConfig().Overlay.StartVisible);
    }
}
