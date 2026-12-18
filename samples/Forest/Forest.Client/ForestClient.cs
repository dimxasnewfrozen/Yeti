using System.Globalization;
using System.Numerics;
using Forest;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Graphics;
using Yeti.Physics3D;
using Yeti.Transforms;

/// <summary>The client side of the slice: what it adds on top of Forest.Shared, module by module.</summary>
static class ForestClient
{
    /// <summary>The robots' animation graph and R-7's conversation, relative to the asset root.</summary>
    public const string GraphPath = "robot.animgraph.data.json", DialoguePath = "npc.dialogue.data.json";

    public static void Add(App app, ForestOptions options)
    {
        var state = app.Resources.Insert(new ClientState { Options = options, TopDown = options.TopDown, Scripted = options.SmokeFlow });

        // Foot placement and anything else that asks "where's the ground" casts through physics, skipping characters.
        var physics = app.Resources.Get<PhysicsWorld3D>();
        app.Resources.Get<Animators>().Raycast = (Vector3 origin, Vector3 direction, float distance, out Vector3 point) =>
        {
            var hit = physics.Raycast(origin, direction, distance, ~ForestPlugin.CharacterCategory, out var info);
            point = info.Point;
            return hit;
        };

        Visuals.Add(app, state);
        CameraControl.Add(app, state);
        Controls.Add(app, state);
        GameAudio.Add(app, state);
        Hud.Add(app, state);
        if (options.SmokeFlow) SmokeFlow.Add(app, state);
        Smoke.Add(app, state);

        app.OnStartup(a =>
        {
#if DEBUG
            if (options.Editor)
            {
                // The editor opens the level for editing (authored entities, saved by Ctrl+S); Play runs the game on it.
                var editor = a.Resources.Get<Yeti.Editor.EditorState>();
                editor.ScenePath = ForestPlugin.MainScene;
                editor.OpenScene(ForestPlugin.MainScene);
            }
#endif
            if (options.Continue && !ForestSaves.Load(a)) a.Log.LogWarning("--continue: no save in slot {Slot}", ForestSaves.Slot);
            if (options.Hour >= 0)
                foreach (var chunk in a.World.Query<Yeti.Atmosphere.TimeOfDay>().Chunks)
                    foreach (ref var t in chunk.Span1) t.Hours = options.Hour;
            // --view forest: the player starts out in the woods, between the clearing and the first patrol.
            var game = a.Resources.Get<ForestGame>();
            if (options.View == "forest" && game.Player.IsAlive && a.Resources.Get<Yeti.Terrains.TerrainQueries>().SampleHeight(new Vector3(30, 0, -12), out var ground))
                game.Player.Teleport(game.Player.Get<Yeti.Transforms.Transform3D>() with { Position = new Vector3(30, ground, -12) });
        });
    }
}

/// <summary>Client-only state the modules share.</summary>
sealed class ClientState
{
    public ForestOptions Options = null!;

    /// <summary>The main camera (rig, sky, post-processing, listener).</summary>
    public Entity Camera;

    /// <summary>Top-down camera instead of third person (C toggles).</summary>
    public bool TopDown;

    /// <summary>The smoke flow writes the player's input instead of the keys.</summary>
    public bool Scripted;

    /// <summary>The pause menu or the inventory is open: the keys don't drive the player.</summary>
    public bool MenuOpen, InventoryOpen;

    /// <summary>The player the client's attachments (IK goals, trail, camera target) were made for.</summary>
    public Entity AttachedPlayer;
}

/// <summary><c>--smoke N</c> (screenshot and exit), <c>--view</c> presets and <c>--bench</c> (average frame time).</summary>
static class Smoke
{
    public static void Add(App app, ClientState state)
    {
        var options = state.Options;
        var window = app.Resources.Get<Window>();
        double sum = 0;
        var frames = 0;
        var logged = false;
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            var t = app.Time.RealElapsed;
            if (options.Bench && !logged && t >= 2.0)
            {
                sum += app.Time.RealDelta;
                frames++;
                if (options.Smoke > 0 && t >= options.Smoke - 0.1)
                {
                    logged = true;
                    var stats = app.Resources.Get<RenderStats>();
                    var ms = sum / frames * 1000.0;
                    app.Log.LogInformation("forest bench ({View}): {Ms} ms/frame ({Fps} FPS) over {Frames} frames; last frame {Draws} draw calls, {Instances} instances, {Shadows} shadow tiles",
                        options.View ?? "spawn", ms.ToString("F2", CultureInfo.InvariantCulture), (1000.0 / ms).ToString("F0", CultureInfo.InvariantCulture),
                        frames, stats.DrawCalls, stats.Instances, stats.ShadowPasses);
                }
            }
            if (options.Smoke <= 0 || options.SmokeFlow || t < options.Smoke) return;
            window.Screenshot("forest-smoke.png");
            app.RequestExit();
        }), SystemOrder.Late + 50);
    }
}
