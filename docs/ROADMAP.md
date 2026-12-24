# Roadmap

What Yeti does today, what comes next, and what it won't do. There are no dates: things ship when they work. The full record of what was built, milestone by milestone, is in [Milestones](MILESTONES.md), and the reasons behind it are in [Decisions](DECISIONS.md).

## Today: public preview

You can make and publish a 2D, 3D or online game with Yeti now, on Windows and Linux. "Preview" means two things: you run Yeti from its source, and public API can still change between versions ([Release notes](RELEASE-NOTES.md) lists every break).

| Area | State |
|---|---|
| Editor | Scenes, prefabs with overrides, terrain, scatter, tile maps, materials, animation graphs, dialogue, behaviour trees, Play and Stop, code reload, publishing |
| Runtime | ECS, C# scripts, 2D and 3D physics, animation, navigation, AI, audio, UI, saves, localization |
| Rendering | Native Vulkan 1.3 with ray tracing; SDL3 and OpenGL 3.3 as fallbacks |
| Multiplayer | Authoritative servers, prediction, encrypted connections, Docker images |
| Ready-made behaviours | Players, cameras, health, combat, doors, spawners, enemies, quests and menus, set up without code |
| Learning | Guides for every feature, twelve how-tos, and a whole game built step by step |

## Next

**1. One renderer.** Native Vulkan becomes the only renderer. Sound moves from raylib to SDL3 first, then the OpenGL and SDL3 drawing paths go. That means less code, simpler checks, and one look on every machine. Games will need a GPU with Vulkan 1.3, and will say so clearly when it's missing.

**2. Ready to ship.** What a released game needs around it:

- a game icon, set in the project
- licence notices collected into every published build
- button pictures that follow the player's controller, and a check on a Steam Deck
- Steam support as an add-on rather than a part of the engine, and publish hooks that make such add-ons possible
- a store-neutral "Ship your game" guide

**3. Easy to get.** The `Yeti.*` packages on NuGet, and a YetiEditor download for Windows and Linux, so nobody has to build it from source.

**4. A real game.** A complete game made in Yeti and published on a store. It's the best way to find what's missing.

## Later

- **An open source ecosystem.** First, community packages you can find and add from the editor's Packages panel, with their author, licence and version shown before any of their code runs. After that, a place to share models, sounds and tools.
- **More without code:** lists of "when this happens, do that" on an object, and paths drawn in the viewport for patrols, doors and platforms.
- **Asset thumbnails** in the editor.
- **Character shading:** hair, skin, eyes and cloth, once there is a realistic character to use it on.

## Not planned

- **Node-based visual scripting.** Dialogue, animation and AI have visual graphs; other logic is C#.
- **Fees or royalties.** Yeti is [MIT licensed](https://github.com/dimxasnewfrozen/Yeti/blob/main/LICENSE).
- **Consoles, phones and the web.** Nothing is scheduled.
- **Lobbies and matchmaking** in the engine. Your login service or a platform does that.

## Known issues

| Where | What |
|---|---|
| Rendering | Thin grass blades shimmer in motion; temporal anti-aliasing only partly hides it |
| Rendering | A panorama sky keeps its brightness when the time of day changes |
| Ray tracing | Shadows of thin branches nearly disappear, and grass gets no ray-traced ambient occlusion |
| Ray tracing | Terrain bounces white light instead of its own colours |
| OpenGL fallback | 3D scenes are black on some Intel integrated GPUs (seen on Raptor Lake). Use a GPU with Vulkan 1.3 |
| SDL3 fallback | One particle shader raises a Vulkan validation error |
| Windows, NVIDIA | Two of about 80 runs crashed in the driver while closing. The likely cause is fixed, but too rare to prove |
| Editor | Some long labels overflow in the Animation Graph panel |
| Editor | Patrol routes draw over menus in the edit view |
| macOS | Published games are experimental: CI builds them, but nobody has tried one on a real Mac |

Limits of each feature are at the end of its guide. Found something else? [Open an issue](https://github.com/dimxasnewfrozen/Yeti/issues).
