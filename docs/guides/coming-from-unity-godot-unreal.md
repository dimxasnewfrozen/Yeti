# Coming from Unity, Godot or Unreal

If you know another engine, most of Yeti will feel familiar under different names. This page maps the concepts, explains the biggest differences, and is honest about what Yeti doesn't have.

Yeti deliberately isn't a clone of any of them. It borrows what each does well, tries to fix their best-known pain points, and stays a small C# SDK ([D-043](../DECISIONS.md)).

## The big difference: entities, components, systems

In Unity, a GameObject carries MonoBehaviours that hold both data and behaviour. In Godot, a node *is* its behaviour. In Yeti:

- an **entity** is just an id,
- **components** are plain data structs on it,
- **systems** hold the logic and run over every entity that has the components they need.

That's the ECS model, like Unity DOTS or Unreal's Mass. It's fast and keeps gameplay testable. For the "this one door does this" kind of code, where classic per-object scripts are nicer, Yeti also has **scripts**. You can use both. [ECS basics](ecs-basics.md) explains when to pick which.

## Concept map

| Unity | Godot | Unreal | Yeti |
|---|---|---|---|
| GameObject | Node | Actor | `Entity` |
| Component (data side) | Node properties | ActorComponent | Component: a `struct` implementing `IComponent` |
| MonoBehaviour | Script on a node | Actor/Component logic, Blueprint | `Script` for per-entity logic, or a system for logic over many entities |
| System (DOTS) | (none) | Mass processor | `QuerySystem<...>` / `GameSystem` |
| Prefab | PackedScene (`.tscn`) | Blueprint class, Level Instance | A scene file (`*.prefab.json`) placed as a linked instance |
| Prefab variants, overrides | Editable children | Child Blueprints | Not supported. **Make Local** unlinks an instance instead. |
| Scene | Scene (`.tscn`) | Level / Map | Scene (`*.scene.json`) |
| ScriptableObject | Resource (`.tres`) | DataAsset | `[DataAsset]` type in a `.data.json`, referenced as `DataAsset<T>` |
| Singleton manager | Autoload | Subsystem, GameInstance | A resource: `app.Resources.Insert(new Score())` |
| `DontDestroyOnLoad` | Autoload node | GameInstance | The `Persistent` tag |
| `Update()` / `FixedUpdate()` | `_process` / `_physics_process` | `Tick` | `Phase.Update` / `Phase.FixedUpdate`, or `Script.OnUpdate` / `OnFixedUpdate` |
| `Time.deltaTime` | `delta` | `DeltaSeconds` | `Delta` (in systems and scripts) |
| Coroutines | `await`, signals | Timers, latent actions | `StartCoroutine` with `Wait.Seconds`; `Timers`; `Tweens` |
| `Instantiate` / `Destroy` | `instantiate()` / `queue_free()` | `SpawnActor` / `Destroy` | `Scenes.Spawn` / `Entity.Delete`, `DeleteTree` |
| `SceneManager.LoadScene` | `change_scene_to_file` | `OpenLevel` | `SceneManager.Load` (single or additive, with fades) |
| Input System actions | InputMap | Enhanced Input | `InputActions` |
| Rigidbody, Collider | RigidBody, CollisionShape | Physics body, collision | `RigidBody2D/3D`, `Collider2D/3D` |
| CharacterController (`Move`, `isGrounded`) | CharacterBody3D (`move_and_slide`) | Character Movement Component | `CharacterController2D/3D` moved by `PhysicsWorld2D/3D.Move`, results in `CharacterControllerState2D/3D`; gravity and jumping are your code, `JumpAssist3D` adds coyote time and buffering ([Physics](physics.md#character-controllers)) |
| NavMeshSurface (bake) | NavigationRegion3D | Nav Mesh Bounds Volume, Recast | `NavMesh3D.BakeAsync` (background) or a saved `.navmesh` asset; `Yeti.Navigation.Physics3D` bakes from colliders ([Navigation](navigation.md)) |
| NavMeshAgent | NavigationAgent3D | AI Move To, Path Following | `NavAgent`: set a destination, read `DesiredVelocity`, move it yourself (usually through a character controller) or set `MovesTransform` |
| NavMeshObstacle (carve), OffMeshLink | NavigationObstacle3D, NavigationLink3D | Nav Modifier, Nav Link Proxy | `NavObstacle`, `NavOffMeshLink` |
| `OnTriggerEnter` | `body_entered` signal | `OnComponentBeginOverlap` | `IScriptHandler<TriggerEnter2D>` on a script, or `CollisionEvents2D` in a system |
| Tags, layers | Groups | Tags | Tags (`ITag`); collider `Category`/`Mask`; `DrawOrder.Layer` |
| Tilemap | TileMap | Paper2D tile map | `TileMap2D` and the editor's Tile Map panel |
| uGUI / UI Toolkit | Control nodes | UMG | `Ui*` components (`UiCanvas`, `UiButton`, ...) |
| Animator (sprites) | AnimatedSprite2D | Paper2D flipbook | `SpriteAnimator` |
| Animator (3D clips) | AnimationPlayer | Animation sequence player | `Animator` (plays and crossfades glTF clips, GPU skinned) |
| Animator Controller (states, blend trees, layers, avatar masks) | AnimationTree (state machine, BlendSpace1D/2D) | Animation Blueprint (state machines, blend spaces, layered blend per bone) | `AnimationGraph` (`.animgraph.data.json`) played by an `AnimationGraphPlayer`; layers with bone masks, override or additive ([Animation](animation.md#animation-graphs)) |
| Animator parameters (`SetFloat`, `SetTrigger`) | AnimationTree parameters | Anim Blueprint variables | `AnimationParameters`, a headless Core component: set from shared gameplay or a server, and replicated |
| Animation Rigging (Two Bone IK, Multi-Aim), foot IK | SkeletonIK3D, LookAtModifier3D | Two Bone IK, Look At, foot placement | `TwoBoneIK` (with `PlaceOnGround`), `LookAtIK` |
| Animation events | Method call tracks | Anim notifies | Clip events (`Animators.AddEvent`, `.anim.data.json`, glTF extras) and sprite frame events, read in systems or `IScriptHandler<AnimationEvent>` |
| GPU instancing | MultiMesh | Instanced static mesh | Automatic for `MeshRenderer`s; `MeshInstances` for explicit sets |
| MeshCollider (convex or not) | ConvexPolygonShape3D, ConcavePolygonShape3D | Simple/complex collision | `Collider3D` with `ConvexHull` or `Mesh` and a `CollisionMesh` |
| `Application.wantsToQuit` | `NOTIFICATION_WM_CLOSE_REQUEST` | `UGameViewportClient::OnCloseRequested` | `Window.CloseRequested` (set `Cancel` to keep running) |
| Shader Graph, HLSL | Visual shader, Godot shader | Material editor | GLSL surface shaders (`Shaders.LoadSurface`, [shader interface v2](shader-migration.md)) |
| Packages (UPM) | Add-ons | Plugins | `IPlugin`s, shipped as NuGet packages |
| Editor windows | `EditorPlugin`, `@tool` | Editor Utility Widgets | `EditorExtensions` |
| NetworkObject, NetworkVariable | MultiplayerSynchronizer | Replicated properties | `Replicated` tag plus `Replicate<T>()` per component type |
| Play mode | Run Scene | Play In Editor | Play / Stop, and Run Server + Clients |
| Dedicated server build | Export with `--headless` | Dedicated server target | A `<Game>.Server` project, headless by construction |

## Pain points Yeti tries to fix

| The pain | What Yeti does |
|---|---|
| **Slow iteration** after a code change. | Rebuild & Reload (Ctrl+R) builds only your gameplay DLL and restarts the editor in about 4 s, keeping the world. |
| **Play-mode edits lost on Stop.** | Right-click a component, script or entity and choose **Keep ... after Stop**. |
| **Scene files that merge badly**, or GUID meta files. | Text JSON with stable ids, one component per line, sorted, and identical bytes on re-save. No meta files. |
| **Renames that break references.** | Renaming or moving an asset in the editor rewrites every scene, prefab and data asset that uses it. |
| **Second-class C#.** | C# is the only language, and the engine is a normal .NET library: your IDE, debugger, test framework and NuGet all just work. |
| **Painful multiplayer testing** and dedicated servers. | One click starts a server and N clients. A server is an ordinary build of your game, with no graphics dependency. |
| **Editor-only behaviour** that differs from the build. | The editor runs your real game code; there's no separate editor runtime. |
| **A heavy engine.** | Small, opt-in packages. Leave out what you don't use: a server doesn't ship a renderer. |
| **The engine owns your program.** | Your game owns `Main`. Engine features are plugins on the same public API your code uses. |
| **Gameplay tests need the editor.** | The app runs headless. The `Yeti.Testing` package gives tests a `TestApp` with deterministic time, simulated input and in-memory assets and saves ([Testing your game](testing.md)). |

## Things that work differently

- **Data and logic are separate.** Don't put methods that change other entities on components. Put them in systems, or in scripts.
- **Components are value types.** `entity.Get<T>()` returns a `ref`; a copy you change and don't write back is lost.
- **Fixed-step gameplay.** Movement and physics go in `FixedUpdate`. Read input edges with `WasPressedFixed` there.
- **No per-instance prefab overrides.** A linked instance is the prefab, exactly. Need a variation? Make another prefab, use a script field on the root, or **Make Local**.
- **Authored vs runtime.** The editor saves only what you placed, never what your code spawned during Play.
- **2D units are pixels with y down**, matching screen coordinates. 3D is meters with y up.
- **Shared code is headless.** Gameplay in `<Game>.Shared` can't touch sprites, sounds or the window, because a server runs it. Raise an event and let the client react.

## What Yeti doesn't have (yet)

Yeti is young. Some of these are planned and some are out of scope on purpose.

**Out of scope:** visual scripting, open-world streaming, an asset marketplace.

**Not there yet:**
- **Platforms:** Windows and Linux. A macOS (`osx-arm64`) cross-publish is offered but untested and unsigned, and there is no macOS editor. No mobile, web or console targets.
- **Distribution:** the Yeti packages aren't on NuGet yet, and YetiEditor has no installer; you run both from source. Games publish with one command ([Publishing](../PUBLISHING.md)).
- **Editor:** some undo steps (create, delete, paste, Make Local, script edits) don't survive a Rebuild & Reload, and there's no profiler beyond the F1 stats overlay (draw calls, instancing and shadow passes included). Game editor extensions reach YetiEditor through a separate editor project ([The editor](editor.md#extensions-in-yetieditor)).
- **Rendering:** PBR materials, image-based lighting, reflection probes, cascaded directional shadows plus spot and point light shadows, instancing, GPU skinning, GTAO, auto-exposure and filmic tone mapping are all there on both backends; clustered lighting, TAA, SSR, volumetric fog and GPU particles and foliage on the SDL3 backend ([what runs where](gpu-effects.md#what-runs-where)). Only one directional light casts shadows, and there are no lightmaps, global illumination or shader graph; ray-traced shadows, AO and reflections are opt-in on the native Vulkan backend ([Ray tracing](ray-tracing.md)) ([Rendering and shadows](rendering-and-shadows.md#whats-not-there-yet)).
- **Physics:** box, circle/sphere and capsule colliders, plus 3D convex-hull and triangle-mesh colliders (mesh colliders are static or kinematic only), and kinematic character controllers. No 2D polygon colliders, and no vehicles or one-way platforms built into the controller. Ragdolls, hitboxes and an interaction helper are building blocks ([Combat and interaction](combat-and-interaction.md)). Tile maps get collision automatically.
- **Navigation:** navmeshes, a 2D grid and agents with avoidance are there; crowd formations, flow fields and multi-size navmeshes in one bake aren't.
- **Animation:** state machines, blend trees, masked layers and two-bone and look-at IK, root motion, humanoid retargeting and ragdolls are there, but there is no graph editor yet (graphs are JSON or Inspector-edited data), no full-body IK and no morph targets.
- **Text:** left-to-right text without shaping, so no right-to-left or complex scripts.
- **Networking:** no lag compensation; no matchmaking or lobbies.

The [roadmap](../ROADMAP.md) has the full list of what's next.

## Where to start

1. [Getting started](getting-started.md): install, make a project, tour the editor.
2. [Your first 2D game](first-2d-game.md) or [Your first 3D scene](first-3d-scene.md).
3. [ECS basics](ecs-basics.md): the one guide to read properly before writing much code.
