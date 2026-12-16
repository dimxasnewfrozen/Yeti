# Decisions

These are settled choices. Newest is at the bottom. To change one, add a new entry that supersedes it.

**D-001: C# / .NET 10 LTS with standard open-source libraries** (2026-12-16)
The human chose C# with raylib over a C++ engine. Stack: Raylib-cs, System.Numerics, Microsoft.Extensions.Logging.

**D-002: Friflo.Engine.ECS for the ECS** (2026-12-16)
The human chose Friflo over Arch or a custom ECS, because it has a built-in hierarchy, serialization and systems. Yeti builds on Friflo's systems and queries rather than wrapping them.

**D-003: The engine ships as importable NuGet packages** (2026-12-16)
The engine is a library: the game owns `Main`, and both engine features and games use `IPlugin`. Packages: Yeti.Core, Yeti.Client, Yeti.Editor (plus planned physics and net packages). Distribution is private to start.

**D-004: Windows + Linux, with dedicated headless servers** (2026-12-16)
Because of the server requirement, `Yeti.Core` (and physics, net and game `*.Shared` projects) must never depend on raylib. Servers use `HeadlessRunner`.

**D-005: Raylib-cs 8.1 with rlImGui-cs 3.2** (2026-12-16)
rlImGui-cs declares a dependency on Raylib-cs 7.0.1. Running it on 8.1 was verified by a client smoke run with the overlay rendering. If an incompatibility shows up, fall back to Raylib-cs 7.0.2.

**D-006: Agent team** (2026-12-16)
The work is done by an orchestrator, which runs as the main session, plus six specialists: core, client, physics, netcode, tools and qa. Their ownership is set in AGENTS.md. Agents running in parallel each use a git worktree. Milestone branches merge to `main` only after the human approves.
