using System.Numerics;
using BenchmarkDotNet.Attributes;
using Friflo.Engine.ECS;
using Friflo.Engine.ECS.Systems;
using Yeti.Transforms;

namespace Yeti.Benchmarks;

/// <summary>Scene layouts for <see cref="TransformPropagationBenchmarks"/>.</summary>
public enum TransformScene
{
    /// <summary>10,000 root Transform2D entities with no children.</summary>
    Flat2D,
    /// <summary>10,000 root Transform3D entities with no children.</summary>
    Flat3D,
    /// <summary>100 Transform2D trees, branching 4/4/5 (depth 4, 101 entities each): 10,100 entities.</summary>
    Trees2D,
    /// <summary><see cref="Trees2D"/> with interpolation enabled on every entity.</summary>
    Trees2DInterpolated,
}

/// <summary>Shared scene construction.</summary>
internal static class Scenes
{
    public const int FlatCount = 10_000;
    public const int TreeRoots = 100;
    public static readonly int[] Branching = [4, 4, 5]; // 1 + 4 + 16 + 80 = 101 per tree

    public static App CreateApp() => new(new AppConfig { FixedHz = 60 });

    public static void Populate(App app, TransformScene scene)
    {
        var world = app.World;
        switch (scene)
        {
            case TransformScene.Flat2D:
                for (var i = 0; i < FlatCount; i++)
                    world.CreateEntity(new Transform2D(new Vector2(i, i * 0.5f), i * 0.001f));
                break;
            case TransformScene.Flat3D:
                for (var i = 0; i < FlatCount; i++)
                    world.CreateEntity(new Transform3D(new Vector3(i, i * 0.5f, -i),
                        Quaternion.CreateFromYawPitchRoll(i * 0.001f, 0.2f, 0.1f)));
                break;
            case TransformScene.Trees2D:
            case TransformScene.Trees2DInterpolated:
                var interpolate = scene == TransformScene.Trees2DInterpolated;
                for (var r = 0; r < TreeRoots; r++)
                {
                    var root = world.CreateEntity(new Transform2D(new Vector2(r * 10f, 0), 0.1f));
                    if (interpolate) root.EnableInterpolation();
                    AddChildren(world, root, 0, interpolate);
                }
                break;
        }
    }

    private static void AddChildren(EntityStore world, Entity parent, int level, bool interpolate)
    {
        if (level >= Branching.Length) return;
        for (var i = 0; i < Branching[level]; i++)
        {
            var child = world.CreateEntity(new Transform2D(new Vector2(i + 1f, level + 1f), 0.05f * i, new Vector2(0.9f)));
            if (interpolate) child.EnableInterpolation();
            parent.AddChild(child);
            AddChildren(world, child, level + 1, interpolate);
        }
    }
}

/// <summary>
/// One <see cref="Phase.PostUpdate"/> (transform propagation) over about 10k entities. The setup runs one
/// frame first so WorldMatrix/RenderMatrix are already present: the benchmark measures steady state only.
/// </summary>
[MemoryDiagnoser]
public class TransformPropagationBenchmarks
{
    private App _app = null!;
    private SystemGroup _postUpdate = null!;
    private UpdateTick _tick;

    /// <summary>The scene to propagate.</summary>
    [Params(TransformScene.Flat2D, TransformScene.Flat3D, TransformScene.Trees2D, TransformScene.Trees2DInterpolated)]
    public TransformScene Scene { get; set; }

    /// <summary>Builds the scene and runs one frame so the matrices exist and FixedAlpha is mid-step.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _app = Scenes.CreateApp();
        Scenes.Populate(_app, Scene);
        _app.Startup();
        // 1.5 fixed steps: runs one fixed step, leaves FixedAlpha at 0.5 so interpolation does real work.
        _app.Update(_app.Time.FixedDelta * 1.5);
        _postUpdate = _app.GetPhase(Phase.PostUpdate);
        _tick = new UpdateTick((float)_app.Time.Delta, (float)_app.Time.Elapsed);
    }

    /// <summary>Releases the app.</summary>
    [GlobalCleanup]
    public void Cleanup() => _app.Shutdown();

    /// <summary>Runs the PostUpdate phase once.</summary>
    [Benchmark]
    public void PostUpdate() => _postUpdate.Update(_tick);
}

/// <summary>One <see cref="Phase.FixedUpdate"/> with 10k interpolated Transform2D entities (the snapshot copy).</summary>
[MemoryDiagnoser]
public class TransformSnapshotBenchmarks
{
    private App _app = null!;
    private SystemGroup _fixedUpdate = null!;
    private UpdateTick _tick;

    /// <summary>Creates 10k flat interpolated entities and runs one frame.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _app = Scenes.CreateApp();
        for (var i = 0; i < Scenes.FlatCount; i++)
            _app.World.CreateEntity(new Transform2D(new Vector2(i, 0), i * 0.001f)).EnableInterpolation();
        _app.Startup();
        _app.Update(_app.Time.FixedDelta * 1.5);
        _fixedUpdate = _app.GetPhase(Phase.FixedUpdate);
        _tick = new UpdateTick((float)_app.Time.FixedDelta, (float)_app.Time.FixedElapsed);
    }

    /// <summary>Releases the app.</summary>
    [GlobalCleanup]
    public void Cleanup() => _app.Shutdown();

    /// <summary>Runs the FixedUpdate phase once (transform snapshot + input latch).</summary>
    [Benchmark]
    public void FixedStep() => _fixedUpdate.Update(_tick);
}
