# AGENTS.md: Yeti

These are the rules for every agent and human working in this repo. Read this file first, then the docs for your area. If this file and a doc disagree, this file wins, and the doc should be fixed.

## Project facts

- **What it is:** Yeti, a C# game engine using an entity component system (ECS), shipped as NuGet packages. The architecture is in `docs/DESIGN.md`, the plan in `docs/ROADMAP.md`, what was built in `docs/MILESTONES.md`, and settled choices in `docs/DECISIONS.md`.
- **Platform:** .NET 10 (`net10.0`). This machine's SDK may be newer; `global.json` rolls forward. Tests run on xUnit v3 via Microsoft.Testing.Platform.
- **Targets:** Windows and Linux. Dedicated servers run headless on Linux.
- **Libraries:** Friflo.Engine.ECS, Raylib-cs, ImGui.NET (with Yeti's own ImGui renderer, D-073), System.Numerics, System.Text.Json, Box2D.NET, DotTiled, BepuPhysics v2 (D-020), LiteNetLib (D-023) and DotRecast (D-057). M20 (D-074): SDL3 (SDL3-CS, plus SDL3-CS.MacOS in M21), Glslang.NET, Vortice.SpirvCross and SharpGLTF for the SDL3 backend. M21 (D-075): BCnEncoder.Net with CommunityToolkit.HighPerformance (build time only, `Yeti.Import`), ufbx (vendored C, `Yeti.Import.Fbx`), and Valve's Steamworks redistributable through Yeti's own binding (`Yeti.Steam`; a rule-8 exception, supplied by the game developer, never in the repo). M23 (D-077): Vortice.Vulkan and Vortice.VulkanMemoryAllocator (VMA) for the native Vulkan backend (`Yeti.Backend.Vulkan`). The full list is the stack table in `docs/DESIGN.md`.

## Where things go

| Path | What | Owner |
|---|---|---|
| `src/Yeti.Core/` | App, phases, loop, resources, transforms, hierarchy, assets core, scenes, serialization | **core-engineer** |
| `src/Yeti.Client/`, `src/Yeti.Backend*/` | client runner, backend-agnostic rendering on the GPU device, cameras, sprites, models, shaders, input, audio; the backend contracts and the raylib backend (D-073) | **client-engineer** |
| `src/Yeti.Physics2D/`, `src/Yeti.Physics3D/` | Box2D.NET and BepuPhysics bridges | **physics-engineer** |
| `src/Yeti.Net/`, `deploy/` | LiteNetLib transport, replication, server hosting (Docker, Linux) | **netcode-engineer** |
| `src/Yeti.Editor/`, `templates/` | ImGui editor, debug tools, `dotnet new` template | **tools-engineer** |
| `samples/` | Example games | whoever the brief names (tools-engineer by default) |
| `tests/`, `.github/`, `Directory.*.props`, `global.json`, `Yeti.slnx`, `benchmarks/` | Tests infrastructure, CI, build config, central package versions | **qa-engineer** (authors add tests for their own code) |
| `docs/`, `AGENTS.md`, `CLAUDE.md`, `.claude/` | Design, roadmap, decisions, agent definitions | **orchestrator** |

Stay inside your area. If you need a change somewhere else, make the smallest possible edit and call it out in your hand-off, or ask the orchestrator to route it to the owner.

## Engine rules

1. **Core stays headless.** `Yeti.Core`, physics, networking, and any game's `*.Shared` project must never reference raylib, ImGui or any graphics type. Only `Yeti.Client`, `Yeti.Editor` and the client backends (`Yeti.Backend*`) may, and of those only `Yeti.Backend.Raylib` references Raylib-cs (D-073). A server build that pulls in raylib counts as a bug.
2. **Yeti is an SDK (D-012, D-013).** Public Yeti signatures never expose third-party types: raylib, ImGui, Box2D, BepuPhysics, LiteNetLib, DotTiled, DotRecast, SDL3, Glslang, Vortice (SPIRV-Cross, and Vulkan and VMA in the native backend), SharpGLTF, BCnEncoder, CommunityToolkit, or Friflo (other than the base interface behind `Yeti.IComponent`). The list `tests/Shared/SdkBoundary.cs` and `tools/check-sdk-boundary.ps1` enforce is authoritative. Wrap them in Yeti types. Engine packages reference backend libraries with `PrivateAssets="compile"`. Samples and games use only `Yeti.*`, System.Numerics and the BCL.
3. **The engine is a library.** Engine features are `IPlugin`s that use the same public API games use. Don't add *behaviour* that only engine code can reach. The one sanctioned exception: engine packages may access the backing libraries, including Friflo's `EntityStore`, through `InternalsVisibleTo`, in order to implement Yeti's public API.
4. **Public API is deliberate.** Types are `internal` unless they are meant for games. Every public member has XML docs, because the build treats warnings as errors. If you change a public signature another package uses, list it under "Contracts changed" in your hand-off.
5. **ECS conventions:**
   - Components are `struct`s holding plain data, and don't reference engine services.
   - Systems hold the logic and get their dependencies through the constructor.
   - Singletons go in `app.Resources`.
   - Don't name types after Friflo's built-ins (`Position`, `Rotation`, `Scale3`, `Transform`, ...). Use `Transform2D` and the like.
6. **Phases:**
   - Simulation that must match between client and server goes in `FixedUpdate` and uses the system's `Delta` (the fixed step there).
   - Raw devices (`InputDevices`) and the frame clock are read only in `First`/`PreUpdate`/`Update`. Fixed systems may read `InputAction` state; use `WasPressedFixed`/`WasReleasedFixed` for edges there, never `WasPressed` (D-010).
   - Gameplay moves transforms in `FixedUpdate`. Anything moved outside it renders up to one step late if interpolated; use `Teleport` for jumps and respawns. Reparenting an interpolated entity snaps it for one frame automatically.
   - Drawing goes in `Render`/`RenderUI` and is client only. Renderers read `RenderMatrix`; gameplay, physics and servers read `WorldMatrix`.
   - **Hot-path math:** on .NET 10, `Matrix4x4.CreateRotationZ` and the 16-argument `Matrix4x4` constructor cost roughly 100–400 ns each. In per-entity code, set fields on a `default` matrix instead (see `Transform2D.ToMatrix`).
7. **No allocations per frame** in systems: no LINQ, no closures that capture changing state, no `new` of reference types. Iterate with Yeti queries (chunk spans or `ref` parameters).
8. **Dependencies:**
   - Package versions live only in `Directory.Packages.props`, which qa-engineer owns, so route version changes through the orchestrator.
   - A library that isn't in the DESIGN.md stack table needs the **human's approval** first.
   - Every dependency must be open source under a permissive license (MIT, BSD, zlib or Apache-2.0). Bundled fonts may also be SIL OFL 1.1 (D-073).
9. **Determinism where it's cheap:** seed randomness explicitly in shared simulation code, and never read wall-clock time in `FixedUpdate`.
10. **General purpose: mechanism, not policy.** Yeti must not decide things that belong to the game.
    - Every engine feature is opt-in or can be replaced: a game can leave out a plugin, swap a default system, or supply its own implementation.
    - Every constant a game might care about is a setting with a documented default. This covers tick rate, units, limits, thresholds, key bindings, file locations, and light and shader limits.
    - Engine code never assumes a genre, a player entity, a camera style, 2D vs 3D, or single-player vs multiplayer.
    - Game-specific behaviour belongs in samples, not in `src/`.
    - When a feature has to pick a default, the hand-off lists it and says how a game overrides it.

## Code standards

- **`.editorconfig` is authoritative** for formatting, naming and analyzer severities. It follows the .NET runtime and Microsoft C# conventions where the codebase agrees: file-scoped namespaces, `System` usings first, `var`, explicit accessibility, `_camelCase` private fields, PascalCase for everything else that isn't a local or parameter (internal fields and static readonly fields included). Don't add per-project style settings.
- **Run `dotnet format Yeti.slnx` before committing.** CI runs `dotnet format Yeti.slnx --verify-no-changes` and fails on any difference.
- **Analyzers run in the build** (`AnalysisLevel` latest-recommended, `EnforceCodeStyleInBuild`), and warnings are errors in every project. Fix a finding rather than suppressing it. If a rule doesn't fit, turn it off in `.editorconfig` with a one-line reason; for a single site, use `[SuppressMessage(..., Justification = "...")]` or a `#pragma` with a reason comment. Only SDK analyzers: a third-party analyzer package is a dependency (rule 8).
- **Public docs:** every public and protected member in `src/` and `samples/` has a `<summary>` that says what it is for, not just its name (rule 4). Overrides of documented members use `<inheritdoc/>`. Tests, benchmarks and tools don't need docs.

## Verification commands

Run these from the repo root. Nothing is done until the relevant ones pass.

```sh
dotnet build Yeti.slnx                                   # 0 warnings, 0 errors (warnings are errors)
dotnet format Yeti.slnx --verify-no-changes              # formatting, style and analyzers clean (CI checks this)
dotnet test                                              # all tests pass
dotnet run --project samples/Bounce.Server -- --ticks 120       # headless smoke (also Platformer.Server, Sandbox3D.Server)
(cd samples/Bounce.Client && dotnet run -- --smoke 3)         # Windows with a display: writes <sample>-smoke.png in the working directory; look at it
pwsh tools/check-headless.ps1                                # server-side projects have no graphics deps
pwsh tools/check-sdk-boundary.ps1                            # samples use no backend library (Windows PowerShell: powershell -ExecutionPolicy Bypass -File ...)
dotnet pack -c Release                                   # engine packages build
```

**Verification budget:** keep it lean, because the human watches token use.
- Specialists verify their task with `dotnet build Yeti.slnx` only (0 warnings), unless the brief asks for more.
- **Tests come with changes** (since M14). Every fix or feature adds or updates tests for what it changes. Use `Yeti.Testing` for gameplay-level tests, keep tests deterministic, and don't sleep or read the wall clock. A milestone's qa pass reviews the code and checks the coverage. Before M14, the human had deferred all tests to one testing milestone.
- Specialists run their own new or changed tests with `dotnet test --filter`, not the full suite.
- **Each check runs once.** The full list above runs once per milestone, at integration, before the PR. That includes the full test suite, the goldens, the Forest `--smoke-flow`, the device self-test, the editor smoke and pack.
  - Don't run checks per step or after each merge.
  - Re-run a check only after it genuinely failed and code changed to fix it, and then re-run only that check.
  - Never re-capture for known noise, such as the Debug `forest-editor` campfire pixels. Record known noise in `yeti-goldens/README.md` instead.
- **Expensive visual checks only where they can catch something** (the human, 2026-12-21):
  - **Goldens:** a step captures goldens only on a backend whose drawing it changes, and only the 2–3 scenes it affects. The full set on every backend runs once, at the milestone's integration. Backends a step doesn't touch are never re-captured.
  - **Screenshots:** an agent looks at screenshots only when its step adds or changes a visual feature.
  - **Benchmarks:** only when a decision depends on the number, as one interleaved round (three only for a default flip), on a quiet machine. Don't bench while other agents share the GPU.
  - **Briefs** list only the checks the step can affect.
- **No extra runs** (the human, 2026-12-22): a step runs the build and its own tests, and nothing else unless its brief names a decision that needs it. No full suites, repeat loops, re-runs after a clean rebase, or extra metrics. When a test already proves a fix, stop there.
- **Clean up processes.** Stop every process you start (sample servers, login services, clients) before you hand off. Leftover processes lock `bin/` and break the next build.

## Workflow

- **Roles:** the lead session is the **orchestrator** (`.claude/agents/orchestrator.md`). It plans from `docs/ROADMAP.md`, assigns work, integrates, verifies and keeps the docs up to date. Specialists do the work in their own area.
- **Builds:** two agents must not run `dotnet build` or `dotnet test` in the same checkout at the same time, because they would collide in `bin/` and `obj/`. Agents running in parallel each get their own git worktree. Serial agents use the main checkout.
- **Branches:** milestone work happens on a branch named `m<n>-<slug>`. Agents commit on their own branch or worktree branch when the brief says to. Merging to `main` needs the human's OK.
- **Commit messages:** `<area>: <imperative summary>`, e.g. `core: add Transform2D hierarchy propagation`, with the co-author trailer from the session.
- **Decisions:** anything that changes the design or architecture gets an entry in `docs/DECISIONS.md`. The orchestrator writes it; specialists propose it in their hand-off.

### Hand-off format (every agent ends its task with this)

```
## Done
- what was built, in 1–5 bullets
## Files
- paths created/changed
## Verified
- exact commands run and their results (build OK 0 warnings; 23/23 tests passed; screenshot checked: ...)
## Contracts changed
- public API other packages/agents depend on (or "none")
## Needs from others / open issues
- blockers, assumptions, follow-ups, proposed decisions
```

Report failures plainly. If something compiles but wasn't run or looked at, say so.
