# Benchmarks

BenchmarkDotNet benchmarks for engine hot paths, in `Yeti.Benchmarks`. They are dev-only: never packed and never run in CI.

| Class | Measures |
|---|---|
| `TransformPropagationBenchmarks` | One `PostUpdate` (transform propagation), parameterised by scene: 10k flat `Transform2D`, 10k flat `Transform3D`, 100 `Transform2D` trees of 101 (branching 4/4/5, depth 4, 10,100 entities), and the same trees with interpolation on every entity |
| `TransformSnapshotBenchmarks` | One `FixedUpdate` with 10k interpolated entities (the `Previous*` snapshot copy, plus the input latch) |
| `EcsFacadeBenchmarks` | What Yeti's `World` API costs over calling the ECS library underneath directly |
| `InputBenchmarks` | One `PreUpdate` evaluating 64 input actions with 3 bindings each |
| `PhysicsFollowBenchmarks` | One 2D physics `FixedUpdate` with 1,000 static boxes: unparented, parented to 100 resting kinematic bodies, or to 100 moving ones (each step re-pushes every child through `FollowParents`/`ParentMoved`) |

Each benchmark builds its scene and runs one frame in `[GlobalSetup]`, then calls a single phase directly through `app.GetPhase(phase).Update(tick)`, so only steady-state work is measured. All use `[MemoryDiagnoser]`: **steady state must allocate 0 B**, and any non-zero `Allocated` value is a bug to report. The one known exception is Box2D.NET's own ~350 B per 2D world step, which shows up in the Physics2D benchmarks.

## Running

Always use Release. From the repo root:

```sh
# everything, quick (a few minutes)
dotnet run -c Release --project benchmarks/Yeti.Benchmarks -- --filter '*' --job short

# one class, with the full default job for precise numbers
dotnet run -c Release --project benchmarks/Yeti.Benchmarks -- --filter '*TransformPropagation*'

# list the benchmarks without running them
dotnet run -c Release --project benchmarks/Yeti.Benchmarks -- --list flat
```

Results are printed to the console and written to `BenchmarkDotNet.Artifacts/` (git-ignored). When comparing before/after a change, run both on the same machine with nothing else busy, and report mean time and allocated bytes.
