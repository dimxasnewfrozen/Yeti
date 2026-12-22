# Extending Yeti

Yeti is a library, not a framework. Your game owns `Main`, and every engine feature is a plugin built on the same public API your game uses. So when the engine's default doesn't suit you, you can usually turn it off, configure it, or swap in your own.

## The philosophy: mechanism, not policy

The engine's rule 10 (in `AGENTS.md`) says Yeti provides **mechanisms** and leaves **policy** to the game:

- **Every feature is opt-in or replaceable.** You can leave out a plugin, swap a default system, or supply your own implementation.
- **Every constant a game might care about is a setting** with a documented default: tick rate, units, limits, key bindings, file locations, light and shader limits.
- **The engine assumes nothing about your game:** not a genre, not a player entity, not a camera style, not 2D vs 3D, not single-player vs multiplayer.
- **Game-specific behaviour belongs in your game.** If a sample needs it, it lives in the sample, not the engine.

The rest of this page shows the main extension points.

## Leaving out or replacing built-in plugins

`new App()` adds the built-in plugins: transforms, input, assets, scenes, timing, persistence and scripts. Leave any of them out with `AppConfig.DefaultPlugins`:

```csharp
// A headless tool that needs no input, timers or saves.
var app = new App(new AppConfig
{
    DefaultPlugins = DefaultPlugins.All & ~(DefaultPlugins.Input | DefaultPlugins.Timing | DefaultPlugins.Persistence),
});
```

A plugin whose dependency is missing throws a clear `InvalidOperationException` that says what to add (scenes need assets, for example).

To **replace** one, put your version in `AppConfig.EarlyPlugins`. These are added *before* the built-ins, and `AddPlugin` skips a type that's already there. So either:

- add the built-in plugin's own type with a different configuration:

  ```csharp
  var app = new App(new AppConfig
  {
      // Scripts that throw keep running instead of being disabled.
      EarlyPlugins = [new ScriptsPlugin(new ScriptsConfig { DisableOnException = false })],
  });
  ```

- or clear its flag in `DefaultPlugins` and add your own plugin, which inserts the resources the rest of the engine expects. Built-in plugins only create a resource if it's missing, so your plugin can also just insert, say, its own `InputDevices` and keep the built-in systems.

On the client, `WindowConfig.Features` does the same for audio, UI, particles and animation:

```csharp
new ClientPlugin(new WindowConfig { Features = ClientFeatures.All & ~ClientFeatures.Audio })
```

## Swapping a system

Systems are ordinary objects in ordinary phases. To change an engine behaviour, disable the engine's system and add yours at the same `SystemOrder`. `app.GetPhase(phase)` lists a phase's systems, and every system has `Enabled`.

## Settings instead of constants

Most behaviour is a setting on a config record passed to a plugin. A few examples:

| What | Where |
|---|---|
| Fixed tick rate, max steps per frame, startup frames exempt from "fell behind" | `AppConfig.FixedHz`, `MaxFixedStepsPerFrame`, `StartupGraceFrames` (default 1) |
| Save folder, save storage | `AppConfig.DataDirectory`, `AppConfig.SaveStorage` (`ISaveStorage`) |
| Asset folder, hot reload, loader concurrency | `AppConfig.Assets` (`AssetConfig`) |
| 2D gravity, pixels per meter, tile collision | `Physics2DConfig` |
| 3D gravity, solver settings | `Physics3DConfig` |
| Light limits, shadow quality and cascades | `Lighting.MaxPointLights` etc., `Lighting.Shadows` |
| Instancing, GPU skinning | `Instancing`, `Animators.Skinning`, `Animators.MaxGpuBones` |
| Collision mesh limits | `Physics3DConfig.CollisionMeshMaxVertices` etc. |
| Connect timeout | `NetClientConfig.ConnectTimeout` |
| Every editor key, colour and limit | `EditorConfig` |
| Gamepad count, deadzones | `InputDevices.GamepadCount`, `InputActions.StickDeadzone` |

The API reference documents each default.

## Where assets come from: file providers

Asset loaders never touch the disk directly. They read through an `IFileProvider` (`AssetConfig.Files`), so you decide where files come from:

- `DiskFileProvider`: loose files (the default), with hot reload.
- `ZipFileProvider`: a packed archive, mounted at a folder.
- `LayeredFileProvider`: several providers, first match wins. Use it for patches and mods.

```csharp
using Yeti.Assets;

// Loose files override the packed archive: drop a file in assets/ to patch it.
var packed = new ZipFileProvider("assets.zip", "assets");
var app = new App(new AppConfig
{
    Assets = new AssetConfig
    {
        Root = "assets",
        Files = new LayeredFileProvider(DiskFileProvider.Instance, packed),
    },
});
```

You can implement `IFileProvider` yourself for an encrypted pack, a download cache or a platform's file system: it's `Exists`, `OpenRead`, `ReadAllBytes`, `EnumerateFiles` and an optional `Watch`.

## Custom asset loaders

Teach the `AssetServer` a new file type by implementing `IAssetLoader<T>`. Loading has two stages: `LoadOnWorker` decodes on a thread-pool thread, then the optional `FinishOnMainThread` does main-thread work such as a GPU upload.

```csharp
using System.Text;
using Yeti.Assets;

/// <summary>A dialogue file: one line of text per line.</summary>
public sealed class Dialogue
{
    public string[] Lines = [];
}

public sealed class DialogueLoader : IAssetLoader<Dialogue>
{
    public IReadOnlyList<string> Extensions { get; } = [".dialogue"];

    // On a worker thread: read only through the context, never File.*, so zips and custom providers work.
    public Dialogue? LoadOnWorker(AssetLoadContext context) =>
        new() { Lines = Encoding.UTF8.GetString(context.ReadAllBytes()).Split('\n') };
}
```

Register it and load files with it:

```csharp
var assets = app.Resources.Get<AssetServer>();
assets.Register(new DialogueLoader());          // Register(loader, replace: true) swaps out an existing loader

var id = assets.LoadNow<Dialogue>("intro.dialogue");
if (assets.TryGet<Dialogue>(id, out var dialogue)) { /* dialogue.Lines */ }
```

Hot reload works automatically. If your asset is built from other files too, declare them with `context.Dependency(path)` so it reloads when they change.

**Loaders can't leave the asset folder.** Every other file a load reads or declares (`context.ReadAllBytes(path)`, `OpenRead(path)`, `Exists`, `Dependency`) must resolve inside `context.ContainmentRoot`: the asset root, or, for an asset the game loaded by absolute path from outside it, that asset's own folder. Relative paths with `..` that stay inside work; a path that leaves (`../../secret.txt`, another drive, a network share) is refused. So a file's contents, such as a glTF buffer URI or a tileset path, can't make your game read files it never pointed at. The check runs before the file provider sees the path, so it holds for custom providers too.

To let components and scenes refer to your asset, give it a handle struct. Scenes then save it as the file's path and load it back:

```csharp
public readonly record struct DialogueHandle(int Id) : IAssetHandle<DialogueHandle>
{
    public int AssetId => Id;
    public static Type AssetType => typeof(Dialogue);
    public static DialogueHandle FromAssetId(int id) => new(id);
}
```

For plain data you edit in the editor, a [data asset](scripts-and-data-assets.md#data-assets) is usually simpler than a loader.

Scene files can also hold types the serializer doesn't know. Write a `SceneValueConverter<T>` and name it on the type with `[SceneValueConverter(typeof(MyConverter))]`, or register it with `SceneValueConverters.Register` before the first scene that uses it loads ([Scenes and prefabs](scenes-and-prefabs.md#your-own-value-types-scenevalueconverter) has an example).

## Custom rendering

Two extension points live on the client's `RenderPipeline` resource. Both draw through `RenderPass`, an immediate drawing API that uses Yeti types only.

**Render passes** hook into every camera's frame at a `RenderStage`: `BeforeScene` (a sky), `AfterScene`, `BeforePostProcess` (full-screen effects that should be bloomed) and `AfterPostProcess` (an overlay):

```csharp
using Yeti.Graphics;

var pipeline = app.Resources.Get<RenderPipeline>();
pipeline.AddPass(RenderStage.AfterScene, pass =>
{
    pass.Line3D(Vector3.Zero, new Vector3(0, 5, 0), Color.Red);
});
```

**Renderables** are your own kinds of drawable thing. They're gathered, culled, sorted and (in 3D) shadowed like the built-in sprites and meshes. Derive from `Renderable2D` or `Renderable3D`:

```csharp
sealed class OrbitRing(Vector3 center, float radius) : Renderable3D
{
    private Mesh _cube;
    private readonly Material _material = new(new Color(255, 200, 60));

    protected override void Attach(App app) => _cube = app.Resources.Get<Meshes>().Cube(0.3f);

    // One item, culled by its bounding sphere.
    protected override void Gather(RenderGather3D items) => items.Add(0, center, radius + 0.5f, castShadows: true);

    protected override void Draw(ReadOnlySpan<int> items, RenderPass pass) => DrawCubes(pass);

    // castShadows above puts the item in the shadow passes; Mesh writes depth only there.
    protected override void DrawShadows(ReadOnlySpan<int> items, RenderPass pass) => DrawCubes(pass);

    private void DrawCubes(RenderPass pass)
    {
        for (var i = 0; i < 8; i++)
        {
            var angle = (float)pass.Time + i * MathF.Tau / 8;
            var world = Matrix4x4.CreateTranslation(center + new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle)) * radius);
            pass.Mesh(_cube, _material, world);
        }
    }
}

app.Resources.Get<RenderPipeline>().Add(new OrbitRing(new Vector3(4, 1, 5), 2f));
```

Sandbox3D's `CustomRendering.cs` is this example in full. For thousands of copies of one mesh, draw them with `pass.MeshInstanced(mesh, material, worlds)` instead of one `Mesh` call each, or use the ready-made `MeshInstances` renderable ([Rendering and shadows](rendering-and-shadows.md#instancing)).

**Texture units.** OpenGL 3.3 guarantees 16 texture units, and the engine reserves some: 0 for a material's texture, 1..4 for `MaterialUniforms` textures, **9..12** for the M22 lighting inputs (motion data, last frame's bones, the screen-space reflections and the image-based lighting atlas), **13** for the GPU skinning bone texture, **14** for the directional shadow atlas and **15** for the spot/point shadow atlas. A renderable that binds its own textures should use units **5..8** (before M22 it was 5..12). On SDL3 the lit shaders also take storage buffers 12..15 and storage texture 12. [The table](rendering-and-shadows.md#texture-units) has the details.

### Shaders: includes and hooks

A surface shader (`Shaders.LoadSurface`, for `Material.Shader`, `ModelRenderer.Shader` or `Lighting.Shader` to replace the default everywhere) gets the engine's lighting through two includes, which the engine expands when it compiles:

- `#include "yeti_lighting.glsl"` in the `.frag`: every light, shadow and fog uniform, plus `yetiLight`, `yetiFog` and `yetiFacingNormal`.
- `#include "yeti_vertex.glsl"` in a `.vert`: the matrices and instancing attributes, `yetiModelMatrix`, `yetiNormalMatrix`, `yetiInstanceColor`, `yetiClipPosition` and the **`yetiDeform`** hook.

`yetiDeform(position, normal)` is where the engine bends vertices: it's empty for ordinary meshes and does GPU skinning in the variant the engine compiles for animated models. Call it first, on the object-space position and normal, and your vertex shader works for static meshes, instanced batches and skinned characters alike. The engine also compiles your `.vert` with `#define SHADOW_PASS 1` for the shadow maps, so vertex animation casts matching shadows. [Rendering and shadows](rendering-and-shadows.md#custom-surface-shaders) has a complete example.

Post-processing effects of your own are `PostEffect` screen shaders in a camera's `PostProcess.Effects` ([Rendering and shadows](rendering-and-shadows.md#post-processing)).

## Input from anywhere

`InputAction.Bind` takes keys, mouse buttons and gamepad inputs, but also any `IInputSource` or a plain function. Use that for on-screen touch controls, a replay system or an AI driver:

```csharp
var touchJumpHeld = false; // set by your own on-screen button
var jump = actions.Button("jump").Bind(Key.Space).Bind(() => touchJumpHeld ? 1f : 0f);
```

Bindings are also plain values. `InputAction.Bindings` lists them as `InputBinding`s of `InputControl`s, and `SetControl`, `SetBinding`, `AddBinding`, `RemoveBinding` and `ResetBindings` change them, so players can rebind any action. `InputRebinder` listens for the next key or button, `InputActions.FindConflicts` reports clashes within a `ConflictGroup`, `InputNames` names controls for display (Xbox, PlayStation or Nintendo labels, and the player's keyboard layout on SDL3), and `InputBindingsPlugin` saves only the player's changes. Sources and delegates stay game-owned and aren't rebindable. See [Settings and rebinding](settings-and-rebinding.md).

## Save storage

Save games and settings go through `ISaveStorage` (`AppConfig.SaveStorage`). The default writes atomic local files. Plug in your own for cloud saves, encryption or a console's save API.

## The editor

Games can add panels, inspectors, menu items, toolbar buttons and gizmos to the editor. See [The editor](editor.md#extending-the-editor).

## Backends

The window, input, audio, GPU and asset decoding sit behind Yeti's backend layer (M19, D-073). The renderers, the UI and the editor draw through a GPU device that the backend provides, so the same game runs on any backend without changes. Pick one in `WindowConfig.Backend`; leave it null for the default, native Vulkan on Windows and Linux (SDL3 on macOS, and on GPUs below native Vulkan's baseline):

```csharp
// The default: the same as leaving Backend out.
app.AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720, Backend = null }));
```

`ClientBackend` is opaque: backend packages hand out instances, and the interfaces behind it stay internal. Null (the default) means native Vulkan (SDL3 on macOS), so you don't need to name it. To name a backend, reference its package directly: `RaylibBackend.Create()` lives in `Yeti.Backend.Raylib`, `Sdl3Backend.Create()` in `Yeti.Backend.Sdl3` and `VulkanBackend.Create()` in `Yeti.Backend.Vulkan`; `Yeti.Client`'s own references to those packages don't expose their types to your game (they are compile-private dependencies), so add the `<PackageReference>` first ([Choosing a backend](backends.md)). What stays the same on every backend: your shaders (shader interface v2, or the deprecated GLSL 330) with the engine's includes, the [texture units](rendering-and-shadows.md#texture-units), and the coordinate helpers in `yeti_platform.glsl` (use `yetiFragCoord()`, not `gl_FragCoord`).

## The SDK boundary

Yeti hides its backend libraries (the ECS, raylib, ImGui, Box2D, BepuPhysics, LiteNetLib, DotTiled): your code sees only `Yeti.*` types, `System.Numerics` and the .NET base library. That's deliberate. It keeps your game independent of library versions, and lets the engine swap a backend without breaking you. The extension points above are how you reach behind the curtain without depending on what's there.

## See also

- `docs/DESIGN.md`, the "Principles" section, and decisions D-038 to D-041 and D-053 to D-056 in [DECISIONS.md](../DECISIONS.md).
- API: [AppConfig](xref:Yeti.AppConfig), [IAssetLoader&lt;T&gt;](xref:Yeti.Assets.IAssetLoader`1), [RenderPipeline](xref:Yeti.Graphics.RenderPipeline).
