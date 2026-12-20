using System.Numerics;
using Yeti.Scenes;
using Yeti.Streaming;
using Yeti.Systems;
using Yeti.Testing;
using Yeti.Transforms;

namespace Yeti.Tests.Streaming;

public class WorldStreamerTests
{
    private const string CellJson =
        """{ "version": 1, "entities": [ { "id": 1, "components": { "Yeti.Name": { "Value": "Cell" }, "Yeti.Transforms.Transform3D": { "Position": [1, 0, 2] } } } ] }""";

    /// <summary>A test app with streaming, a cell scene file, a source entity at <paramref name="at"/>, and the streamer's events collected.</summary>
    private static (TestApp Test, WorldStreamer Streamer, Entity Source, List<StreamingEvent> Events) Create(Vector3 at, bool source = true)
    {
        var events = new List<StreamingEvent>();
        var test = TestApp.Create(new TestAppOptions { FixedHz = 10 }, app =>
        {
            app.AddPlugin(new WorldStreamingPlugin());
            var streamer = app.Resources.Get<WorldStreamer>();
            app.AddSystem(Phase.First, new ActionSystem(() => events.AddRange(streamer.Events.ToArray())), WorldStreamingPlugin.SystemOrderInFirst + 1);
        });
        test.Files.Write("cell.scene.json", System.Text.Encoding.UTF8.GetBytes(CellJson));
        var player = default(Entity);
        if (source)
        {
            player = test.World.CreateEntity(new Transform3D(at));
            player.AddTag<StreamingSource>();
            test.Step(); // propagate its WorldMatrix
        }
        return (test, test.Get<WorldStreamer>(), player, events);
    }

    /// <summary>A row of cells 0..count-1 along X (10 m each), all the same scene, placed at their cells.</summary>
    private static StreamingWorld Row(int count, float load = 5f, float unload = 15f)
    {
        var chunks = new StreamingChunk[count];
        for (var i = 0; i < count; i++) chunks[i] = new StreamingChunk(i, 0, "cell.scene.json", placeAtCell: true);
        return new StreamingWorld { CellSize = 10f, LoadDistance = load, UnloadDistance = unload, Chunks = chunks };
    }

    /// <summary>Lets every started load finish and the streamer see it.</summary>
    private static void Settle(TestApp test)
    {
        for (var i = 0; i < 20; i++)
        {
            test.WaitForAssets();
            test.Step();
        }
    }

    private static void MoveTo(TestApp test, Entity source, Vector3 position)
    {
        source.Get<Transform3D>().Position = position;
        test.Step(); // propagation runs in PostUpdate; the streamer sees it next frame
    }

    [Fact]
    public void Cells_within_load_distance_load_and_are_placed_at_their_cell()
    {
        var (test, streamer, _, events) = Create(new Vector3(15, 0, 5)); // inside cell 1
        using var _ = test;
        streamer.Use(Row(5));
        Settle(test);

        // Cell 1 contains the source (distance 0); cells 0 and 2 are 5 m away (= load distance); 3 and 4 are farther.
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(0, 0));
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(1, 0));
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(2, 0));
        Assert.Equal(StreamingCellState.Unloaded, streamer.GetState(3, 0));
        Assert.Equal(3, streamer.LoadedCount);
        Assert.Equal(3, test.FindAll("Cell").Count);
        Assert.Equal(3, events.Count(e => e.Kind == StreamingEventKind.Loaded));

        // PlaceAtCell: the scene's (1, 0, 2) moved by the cell's minimum corner (x * 10, 0, 0).
        Assert.True(streamer.TryGetInstance(2, 0, out var instance));
        var cell2 = test.FindAll("Cell").Single(e => e.Get<SceneMember>().Instance == instance.Id);
        Assert.Equal(new Vector3(21, 0, 2), cell2.Get<Transform3D>().Position);
    }

    [Fact]
    public void Hysteresis_keeps_a_cell_between_the_load_and_unload_distances()
    {
        var (test, streamer, source, events) = Create(new Vector3(5, 0, 5)); // in cell 0
        using var _ = test;
        streamer.Use(Row(3, load: 2f, unload: 12f));
        Settle(test);
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(0, 0));
        Assert.Equal(StreamingCellState.Unloaded, streamer.GetState(1, 0)); // 5 m away, load distance 2

        MoveTo(test, source, new Vector3(21, 0, 5)); // cell 0's edge is 11 m away: inside the band, so it stays
        Settle(test);
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(0, 0));
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(1, 0)); // 1 m away
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(2, 0)); // inside it

        MoveTo(test, source, new Vector3(23, 0, 5)); // 13 m from cell 0: past the unload distance
        Settle(test);
        Assert.Equal(StreamingCellState.Unloaded, streamer.GetState(0, 0));
        Assert.Contains(events, e => e.Kind == StreamingEventKind.Unloaded && e.Cell == new StreamingCell(0, 0));
        Assert.Equal(2, test.FindAll("Cell").Count);

        // Walking back to 11 m doesn't reload it (load distance 2): no flicker at the edge of the band.
        MoveTo(test, source, new Vector3(21, 0, 5));
        Settle(test);
        Assert.Equal(StreamingCellState.Unloaded, streamer.GetState(0, 0));
    }

    [Fact]
    public void A_respawn_with_frames_without_any_source_keeps_the_world_loaded()
    {
        var (test, streamer, source, events) = Create(new Vector3(15, 0, 5)); // cells 0..2 load
        using var _ = test;
        streamer.Use(Row(5));
        Settle(test);
        Assert.Equal(3, streamer.LoadedCount);
        events.Clear();

        // The player dies: its entity is destroyed, and the new one appears a few frames later elsewhere.
        source.Delete();
        test.Step(3);
        Assert.Equal(3, streamer.LoadedCount);
        Assert.DoesNotContain(events, e => e.Kind == StreamingEventKind.Unloaded);

        var respawned = test.World.CreateEntity(new Transform3D(new Vector3(45, 0, 5))); // in cell 4
        respawned.AddTag<StreamingSource>();
        Settle(test);
        // Streaming resumes from the new source: cells 3 and 4 load, 0 and 1 (past 15 m) unload, 2 (15 m) stays.
        Assert.Equal(StreamingCellState.Unloaded, streamer.GetState(0, 0));
        Assert.Equal(StreamingCellState.Unloaded, streamer.GetState(1, 0));
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(2, 0));
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(4, 0));
    }

    [Fact]
    public void Loads_per_frame_and_the_loaded_cap_are_budgets()
    {
        var (test, streamer, _, _) = Create(new Vector3(25, 0, 5));
        using var _ = test;
        streamer.MaxLoadsPerFrame = 1;
        streamer.Use(Row(5, load: 100f, unload: 200f)); // every cell is wanted
        test.Frame(0);
        Assert.Equal(1, streamer.PendingCount + streamer.LoadedCount); // one started this frame
        Assert.Equal(StreamingCellState.Loading, streamer.GetState(2, 0)); // the nearest first

        streamer.MaxLoadsPerFrame = 8;
        streamer.MaxLoadedCells = 3;
        Settle(test);
        Assert.Equal(3, streamer.LoadedCount);
        // The three nearest to x = 25: cells 2 (inside), 1 and 3 (5 m).
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(1, 0));
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(2, 0));
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(3, 0));
        Assert.Equal(StreamingCellState.Unloaded, streamer.GetState(0, 0));
    }

    [Fact]
    public void Priority_beats_distance()
    {
        var (test, streamer, _, _) = Create(new Vector3(5, 0, 5));
        using var _ = test;
        var world = Row(4, load: 100f, unload: 200f);
        world.Chunks![3].Priority = 5; // the farthest cell matters most
        streamer.MaxLoadedCells = 1;
        streamer.Use(world);
        Settle(test);
        Assert.Equal(1, streamer.LoadedCount);
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(3, 0));
    }

    [Fact]
    public void A_server_can_load_every_cell_without_sources()
    {
        var (test, streamer, _, events) = Create(default, source: false);
        using var _ = test;
        streamer.LoadAll = true;
        streamer.MaxLoadsPerFrame = 2;
        streamer.Use(Row(6));
        test.Frame(0);
        Assert.Equal(2, streamer.PendingCount + streamer.LoadedCount); // budgets still apply
        Settle(test);
        Assert.Equal(6, streamer.LoadedCount);
        Assert.Equal(6, events.Count(e => e.Kind == StreamingEventKind.Loaded));

        // Without LoadAll and with no source, nothing changes (no source, no change); Use(null) empties the world.
        streamer.LoadAll = false;
        streamer.MaxUnloadsPerFrame = 10;
        Settle(test);
        Assert.Equal(6, streamer.LoadedCount);
        Assert.Equal(0, events.Count(e => e.Kind == StreamingEventKind.Unloaded));
        streamer.Use(null);
        Settle(test);
        Assert.Equal(0, streamer.LoadedCount);
        Assert.Equal(6, events.Count(e => e.Kind == StreamingEventKind.Unloaded));
        test.AssertCount<SceneMember>(0);
    }

    [Fact]
    public void A_naming_pattern_finds_the_cells_that_exist()
    {
        var (test, streamer, _, _) = Create(new Vector3(5, 0, 5));
        using var _ = test;
        test.Files.Write("world/c_0_0.scene.json", System.Text.Encoding.UTF8.GetBytes(CellJson));
        test.Files.Write("world/c_1_0.scene.json", System.Text.Encoding.UTF8.GetBytes(CellJson));
        streamer.Use(new StreamingWorld { CellSize = 10f, LoadDistance = 50f, UnloadDistance = 60f, Pattern = "world/c_{x}_{y}.scene.json", PatternMaxX = 3, PatternMaxY = 3 });
        Assert.Equal(2, streamer.CellCount); // c_2_0, c_0_1 ... don't exist
        Settle(test);
        Assert.Equal(2, streamer.LoadedCount);
    }

    [Fact]
    public void A_missing_scene_fails_and_is_retried_after_the_delay()
    {
        var (test, streamer, _, events) = Create(new Vector3(5, 0, 5));
        using var _ = test;
        streamer.RetryDelay = 3.0; // longer than Settle's 2 s
        streamer.Use(new StreamingWorld { CellSize = 10f, Chunks = [new StreamingChunk(0, 0, "missing.scene.json")] });
        Settle(test);
        Assert.Equal(StreamingCellState.Failed, streamer.GetState(0, 0));
        Assert.Single(events, e => e.Kind == StreamingEventKind.Failed);
        Assert.True(test.Log.Contains("cell (0, 0) (missing.scene.json) failed to load; retrying in 3 s"), "the streamer logs the failed cell");

        test.Files.Write("missing.scene.json", System.Text.Encoding.UTF8.GetBytes(CellJson));
        test.StepSeconds(1.5); // now past the retry delay (real time)
        Settle(test);
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(0, 0));
    }

    [Fact]
    public void A_single_scene_load_unloading_the_cells_is_reported_and_they_reload()
    {
        var (test, streamer, source, events) = Create(new Vector3(5, 0, 5));
        using var _ = test;
        source.AddTag<Persistent>();
        test.Files.Write("level.scene.json", System.Text.Encoding.UTF8.GetBytes("""{ "version": 1, "entities": [] }"""));
        streamer.Use(Row(1));
        Settle(test);
        Assert.Equal(1, streamer.LoadedCount);

        test.Get<SceneManager>().Load("level.scene.json"); // replaces every additive scene
        Settle(test);
        Assert.Contains(events, e => e.Kind == StreamingEventKind.Unloaded);
        Assert.Equal(StreamingCellState.Loaded, streamer.GetState(0, 0)); // the source is still there: it came back
        Assert.Single(test.FindAll("Cell"));
    }

    [Fact]
    public void Cell_maths()
    {
        var world = new StreamingWorld { CellSize = 10f, Origin = new Vector2(-5, -5) };
        Assert.Equal(new StreamingCell(0, 0), world.CellAt(new Vector3(0, 99, 0)));
        Assert.Equal(new StreamingCell(-1, 1), world.CellAt(new Vector3(-6, 0, 6)));
        Assert.Equal(new Vector2(15, -5), world.CellMin(2, 0));
        Assert.Equal(0f, StreamingWorld.DistanceToCell(new Vector2(3, 3), Vector2.Zero, 10f));
        Assert.Equal(5f, StreamingWorld.DistanceToCell(new Vector2(13, 14), Vector2.Zero, 10f), 4);
        Assert.Equal("w/3_-2.scene.json", StreamingWorld.Expand("w/{x}_{y}.scene.json", 3, -2));
    }
}
