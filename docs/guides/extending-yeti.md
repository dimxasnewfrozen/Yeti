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
| Fixed tick rate, max steps per frame | `AppConfig.FixedHz`, `MaxFixedStepsPerFrame` |
| Save folder, save storage | `AppConfig.DataDirectory`, `AppConfig.SaveStorage` (`ISaveStorage`) |
| Asset folder, hot reload, loader concurrency | `AppConfig.Assets` (`AssetConfig`) |
| 2D gravity, pixels per meter, tile collision | `Physics2DConfig` |
| 3D gravity, solver settings | `Physics3DConfig` |
| Light limits, shadow quality | `Lighting.MaxPointLights` etc., `Lighting.Shadows` |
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

Scene files can also hold types the serializer doesn't know: register a `SceneValueConverter<T>` with `SceneValueConverters`.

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

    protected override void Draw(ReadOnlySpan<int> items, RenderPass pass)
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

Sandbox3D's `CustomRendering.cs` is this example in full, with shadows. For materials, surface shaders (`Shaders.LoadSurface`) and replacing the default lit shader (`Lighting.Shader`), see [Your first 3D scene](first-3d-scene.md#a-custom-shader). Post-processing effects of your own are `PostEffect` shaders in a camera's `PostProcess.Effects`.

## Input from anywhere

`InputAction.Bind` takes keys, mouse buttons and gamepad inputs, but also any `IInputSource` or a plain function. Use that for on-screen touch controls, a replay system or an AI driver:

```csharp
var touchJumpHeld = false; // set by your own on-screen button
var jump = actions.Button("jump").Bind(Key.Space).Bind(() => touchJumpHeld ? 1f : 0f);
```

## Save storage

Save games and settings go through `ISaveStorage` (`AppConfig.SaveStorage`). The default writes atomic local files. Plug in your own for cloud saves, encryption or a console's save API.

## The editor

Games can add panels, inspectors, menu items, toolbar buttons and gizmos to the editor. See [The editor](editor.md#extending-the-editor).

## The SDK boundary

Yeti hides its backend libraries (the ECS, raylib, ImGui, Box2D, BepuPhysics, LiteNetLib, DotTiled): your code sees only `Yeti.*` types, `System.Numerics` and the .NET base library. That's deliberate. It keeps your game independent of library versions, and lets the engine swap a backend without breaking you. The extension points above are how you reach behind the curtain without depending on what's there.

## See also

- `docs/DESIGN.md`, the "Principles" section, and decisions D-038 to D-041 in [DECISIONS.md](../DECISIONS.md).
- API: [AppConfig](xref:Yeti.AppConfig), [IAssetLoader&lt;T&gt;](xref:Yeti.Assets.IAssetLoader`1), [RenderPipeline](xref:Yeti.Graphics.RenderPipeline).
