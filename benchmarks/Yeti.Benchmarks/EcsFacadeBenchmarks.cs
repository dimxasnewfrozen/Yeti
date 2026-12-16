using System.Numerics;
using BenchmarkDotNet.Attributes;

namespace Yeti.Benchmarks;

/// <summary>A position component for <see cref="EcsFacadeBenchmarks"/>.</summary>
public struct BenchPosition : IComponent
{
    /// <summary>The position.</summary>
    public Vector2 Value;
}

/// <summary>A velocity component for <see cref="EcsFacadeBenchmarks"/>.</summary>
public struct BenchVelocity : IComponent
{
    /// <summary>The velocity.</summary>
    public Vector2 Value;
}

/// <summary>
/// The ECS facade against the storage it wraps, on 10k entities with two components: each pair of methods does
/// the same work through Yeti's API and directly through the backend (the baseline). The facade is meant to be
/// zero-cost, so each pair should match within noise.
/// </summary>
[MemoryDiagnoser]
public class EcsFacadeBenchmarks
{
    private const int Count = 10_000;

    private World _world = null!;
    private Query<BenchPosition, BenchVelocity> _query = null!;
    private Friflo.Engine.ECS.ArchetypeQuery<BenchPosition, BenchVelocity> _rawQuery = null!;
    private Entity[] _entities = null!;
    private Friflo.Engine.ECS.Entity[] _rawEntities = null!;
    private ForEachEntity<BenchPosition, BenchVelocity> _step = null!;

    /// <summary>Creates the entities and queries.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _world = new World();
        _entities = new Entity[Count];
        _rawEntities = new Friflo.Engine.ECS.Entity[Count];
        for (var i = 0; i < Count; i++)
        {
            _entities[i] = _world.CreateEntity(new BenchPosition { Value = new(i, 0) }, new BenchVelocity { Value = Vector2.One });
            _rawEntities[i] = _entities[i].Handle;
        }
        _query = _world.Query<BenchPosition, BenchVelocity>();
        _rawQuery = _world.Store.Query<BenchPosition, BenchVelocity>();
        _step = static (ref BenchPosition p, ref BenchVelocity v, Entity _) => p.Value += v.Value * 0.016f;
    }

    /// <summary>Chunk iteration through the backend.</summary>
    [Benchmark(Baseline = true)]
    public void RawChunks()
    {
        foreach (var (positions, velocities, _) in _rawQuery.Chunks)
        {
            var p = positions.Span;
            var v = velocities.Span;
            for (var i = 0; i < p.Length; i++)
                p[i].Value += v[i].Value * 0.016f;
        }
    }

    /// <summary>Chunk iteration through <see cref="Query{T1, T2}.Chunks"/>.</summary>
    [Benchmark]
    public void YetiChunks()
    {
        foreach (var chunk in _query.Chunks)
        {
            var p = chunk.Span1;
            var v = chunk.Span2;
            for (var i = 0; i < p.Length; i++)
                p[i].Value += v[i].Value * 0.016f;
        }
    }

    /// <summary><see cref="Query{T1, T2}.ForEach"/> with a cached static delegate.</summary>
    [Benchmark]
    public void YetiForEach() => _query.ForEach(_step);

    /// <summary>Random-access component reads and writes through backend entity handles.</summary>
    [Benchmark]
    public void RawEntityGet()
    {
        foreach (var e in _rawEntities)
            e.GetComponent<BenchPosition>().Value += e.GetComponent<BenchVelocity>().Value * 0.016f;
    }

    /// <summary>Random-access component reads and writes through <see cref="Entity.Get{T}"/>.</summary>
    [Benchmark]
    public void YetiEntityGet()
    {
        foreach (var e in _entities)
            e.Get<BenchPosition>().Value += e.Get<BenchVelocity>().Value * 0.016f;
    }
}
