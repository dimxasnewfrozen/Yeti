# Scenes and prefabs

A **scene** is a JSON file of entities and their components. A **prefab** is the same thing used as a building block: a scene you place inside other scenes, or spawn from code. Yeti doesn't distinguish the two. `level1.scene.json` and `coin.prefab.json` have the same format, and the extensions are only a naming convention.

## Making scenes and prefabs in the editor

- **File > New Scene...** writes an empty scene at the path you give (inside the asset folder) and opens it. Use it for a new level, or to build a prefab on its own.
- **File > Save Scene As...** saves the open scene under a new name and goes on editing the copy.
- **Save as Prefab...** in the Hierarchy's right-click menu turns an entity you built in a level into a prefab. It writes the entity and its children to a `.prefab.json` (the entity at the origin, authored ids, the same diff-friendly format), then replaces them with a [linked](#linked-scenes) instance of the new file in the same place. It's one undo step; undo brings the entities back and leaves the file.

## The file format

```json
{
  "version": 1,
  "entities": [
    {
      "id": 1,
      "parent": 0,
      "components": {
        "Yeti.Name": { "Value": "Coin" },
        "Yeti.Physics2D.Collider2D": { "Shape": "Circle", "Radius": 6, "IsTrigger": true },
        "Yeti.Transforms.Transform2D": { "Position": [56, 208] },
        "yeti.scripts": { "Items": [{ "Type": "Platformer.CoinPickup" }] }
      },
      "tags": ["Platformer.Coin"]
    }
  ]
}
```

It's designed to merge well in version control:

- **Stable ids.** Each entity keeps its `id` across saves, and `parent` refers to it.
- **One component per line**, sorted by name, so a change touches one line.
- **Identical bytes** when you re-save an unchanged scene.
- **No meta files.** Assets are referenced by path, such as `"player.png"`, relative to the asset folder.
- **Unknown components are skipped** with a warning. A server doesn't have the client's types (sprites, sounds), so it skips those and loads the rest of the same file.

Components are named by their full type name, or by `[SceneName("...")]` if the type has one. Give your types a `[SceneName]` if you might rename or move them; the files keep working. Mark a component `[Transient]` to keep it out of scene files altogether.

### What gets saved

Fields of numbers, strings, enums, vectors, colours, arrays, lists, nested structs, `Entity` references and asset handles all save. Asset handles save as the file's path, so these are saved too:

- **Render targets** loaded from a `.rendertarget.data.json` file: a camera's `Target`, or a material, sprite or UI image showing it. Loading the scene creates the target ([Rendering and shadows](rendering-and-shadows.md#render-targets)). A target made in code with `RenderTargets.Create` has no file and saves as none.
- **Post-processing:** a camera's `PostProcess`, including its `Effects` list: each effect's shader path, enabled flag and uniform values.
- **Sprite animators:** a `SpriteAnimator` saves its clip's **name**. Register the clip by name in code (`SpriteAnimations.Add("player.run", ...)`), before or after the scene loads, and the animator finds it ([Animation](animation.md#sprite-animation)). An unnamed clip saves as no clip.
- **Mesh colliders:** a `Collider3D`'s `Mesh` saves as the model file's path.

### Your own value types: `[SceneValueConverter]`

A type the serializer can't express as fields (a handle with a runtime id, a class with private state, a compact custom format) can name its own converter. Put `[SceneValueConverter]` on the type, and it saves wherever it's used, with no registration call and no ordering to get right:

```csharp
using System.Text.Json;
using Yeti.Scenes;

/// <summary>A reference to a quest by its id, saved as the quest's name.</summary>
[SceneValueConverter(typeof(QuestRefConverter))]
public readonly record struct QuestRef(int Id);

public sealed class QuestRefConverter : SceneValueConverter<QuestRef>
{
    public override void Write(Utf8JsonWriter writer, QuestRef value) => writer.WriteStringValue(Quests.NameOf(value.Id));
    public override QuestRef Read(JsonElement json) => new(Quests.IdOf(json.GetString() ?? ""));
}
```

(`Quests` stands for your own lookup.) The converter needs a public parameterless constructor. Yeti's own `SpriteClip` saves its name this way. `SceneValueConverters.Register` does the same from code, and wins over the attribute; register before the first scene that uses the type loads. A converted value is opaque to scenes: entity and asset references inside it aren't remapped, the Inspector doesn't edit it, and replication needs a custom codec for it.

## Loading scenes in code

Two resources handle scenes:

- **`SceneManager`** switches levels: it loads in the background, waits for the scene's assets, then swaps at a frame boundary, with an optional fade.
- **`Scenes`** loads and spawns scene files directly, for prefabs and tools.

```csharp
using Yeti.Scenes;

// Switch level: delete the current scene's entities, then load the new one, with a 0.4 s fade out and in.
var manager = app.Resources.Get<SceneManager>();
manager.Load("level2.scene.json", SceneLoadMode.Single, SceneTransition.Fade(0.4f));

// Add a scene on top of the current one (a HUD scene, a streamed room).
var room = manager.Load("room.scene.json", SceneLoadMode.Additive);
manager.Unload(room);
```

To stream a big world in cells of scenes around the player, use the `WorldStreamer` built on these additive loads ([World streaming and scale](world-streaming.md)).

A **Single** load deletes every root entity that isn't tagged `Persistent`. Tag the things that should survive a level change, such as the camera or a music player, with `Persistent`. `SceneManager.Events` reports `Loaded`, `Unloaded` and `Failed`; a failed load keeps the current scene.

Spawning a prefab from code:

```csharp
var scenes = app.Resources.Get<Scenes>();
SceneHandle bullet = scenes.Load("bullet.prefab.json");  // load once (synchronously) and keep the handle

Entity shot = scenes.Spawn(bullet, app.World);            // a copy; returns its root entity
shot.Teleport(new Transform2D(new Vector2(100, 50)));
```

If the prefab has one top-level entity, `Spawn` returns that entity. With several, it makes a new root and puts them under it. `SpawnAll` spawns them without a wrapping root.

**Keep the handle loaded** while copies of the prefab exist. A loaded scene is what holds its assets, such as textures and meshes, in memory. Load prefabs at startup and keep them in a resource, as Sandbox3D's `Prefabs` resource does.

`scenes.Save(world, "save.scene.json")` saves a whole world, and an overload takes a list of root entities. For save games, though, `SaveGames` (typed JSON slots) is usually a better fit than saving entities.

## Authored and runtime entities

The editor and your game both create entities, so Yeti keeps track of which is which:

- **Authored** entities are the ones you placed in the editor. They carry an `Authored` component with their id in the file.
- **Runtime** entities are the ones game code created: spawned bullets, particles, a camera made at startup.

When the editor saves, it keeps **only authored entities**. So you can press Play, let your game spawn things, Stop, and save, and your scene file contains exactly what you placed. The Hierarchy greys out runtime entities and marks them with `</>`, with the hint "created by code, not saved".

Components that game code adds to an authored entity at runtime *are* saved, unless they're `[Transient]`. Save in edit mode, where game systems don't run, and this won't surprise you.

> [!NOTE]
> If a world has no authored entities at all, for example a scene the game loaded itself and you're inspecting with F2, Save writes the whole world and logs a warning.

## Linked scenes

When you drag a prefab from Assets into the view, the editor places it **linked**: a new root entity with a `SceneLink` component, with the prefab's entities as its children. The Hierarchy marks it with a chain icon.

A linked instance follows its source:

- **Saving the parent scene** writes only the root (its transform, name, link and any other components on it) and a reference to the source file. The prefab's content isn't copied into your level.
- **When the source changes**, every instance refreshes in place: from an editor save, a hot reload, or a file you changed outside the editor. The root keeps its position, parent and name, and references to the root stay valid. The content is spawned fresh, so runtime state inside it starts over.
- **An instance can differ** from its prefab: see [Change one instance of a prefab](#change-one-instance-of-a-prefab). To change the prefab itself, right-click the instance and choose **Open Source Scene**, edit it, and save.


- **Alt-drag** places a plain, unlinked copy instead. `EditorConfig.PlaceLinkedByDefault` flips the default.
- A scene can't contain itself, directly or through other scenes. The editor refuses the drop and shows the chain.

In code, spawn a linked instance with `SpawnOptions.Linked`:

```csharp
var zone = scenes.Spawn(scenes.Load("goal-zone.scene.json"), app.World, default, SpawnOptions.Linked);
zone.Get<Transform3D>().Position = new Vector3(7, 1, 0);
```

**When content arrives.** A linked instance gets its content when it spawns if its source is loaded. A scene loaded with `LoadAsync` or through the `SceneManager` loads its links in the background, so their content fills in on a later frame. Code that must see the content, such as a save game that removes the enemies you defeated, waits for `scenes.LinksReady(roots)`:

```csharp
scenes.SpawnAll(level, world, roots);
if (scenes.LinksReady(roots)) ApplySave(save);
else pendingSave = save;   // check LinksReady again in a later step, then apply it
```

A link whose source failed to load, or is empty, counts as ready.

### Change one instance of a prefab

Click a placed prefab to select the instance; click again to select the part under the cursor (or pick it in the Hierarchy). Then edit it like anything else: change values, add or remove components, tags and scripts. The instance keeps what you changed and stays linked, so changes to the prefab still arrive for everything else.

- **What differs is marked:** a bar beside the field, a note on the component, a pencil in the Hierarchy.
- **Undo one change:** right-click the field or the component's header and choose **Revert to Prefab**. **Revert Object**, at the top, does it for the whole object.
- **Keep it for every instance:** **Apply to Prefab**, in the same places, writes the change into the prefab's file. Undo gives the file back.
- **See them all:** select the instance itself. **Overrides** lists each difference, with revert and apply.

This works in prefabs inside prefabs too. The changes belong to the scene you are editing; applying one to the prefab writes it to the outer prefab's file.

You can't add, delete or move a prefab's objects in one instance. Open the prefab, or use **Make Local**. You can put more objects *under* the instance: they belong to your scene.

**In the file**, an instance has a line for each difference, naming the entity by its id in the prefab. Renaming or reordering things in the prefab doesn't lose them:

```json
"yeti.scene-link": { "Scene": "lamp.prefab.json" },
"yeti.scene-overrides": { "Items": [
  { "Target": "2", "Component": "Yeti.Graphics.PointLight", "Field": "Intensity", "Value": 4 },
  { "Target": "2", "Component": "MyGame.Flicker", "Kind": "Add", "Value": { "Speed": 3 } }
] }
```

If the prefab loses the entity, component or field, the change is kept, does nothing, and shows as a warning in the list and the log. It works again when the thing comes back.

**In code**, change the instance's entities, then record the difference so that a reload of the prefab, or a save, keeps it:

```csharp
bulb.Get<PointLight>().Intensity = 4;
scenes.CaptureOverrides(instance);          // compares it with the prefab; not for every frame
foreach (var (change, state) in scenes.CheckOverrides(instance))
    if (state != SceneOverrideState.Applied) Console.WriteLine($"{change}: {state}");
scenes.RevertOverrides(instance, o => o.Field == "Intensity");
```

### Make Local

**Make Local** (right-click a linked instance, or in the Inspector) turns it into plain entities: the link is removed and the content becomes ordinary authored entities that you can edit and that are saved in full. It's undoable. Use it when one instance needs other objects than the prefab, or shouldn't follow it any more.

In code: `scenes.MakeLocal(instance)`.

### Working with linked content in code

The content of a linked instance is a child of its root, so its `Transform2D`/`Transform3D` is relative to the root, not the world. The `WorldTransforms` extension methods (in `Yeti.Transforms`) work in world space instead. They compute from the parent chain on the spot, so they're exact inside `FixedUpdate` and on the frame an entity spawned, before `WorldMatrix` has been updated:

```csharp
using Yeti.Transforms;

Vector2 where = coin.WorldPosition2D();            // WorldPosition() for 3D
coin.TeleportToWorld(new Vector2(320, 96));        // move it to a world position, through its parent
Vector3 tip = sword.LocalToWorld(new Vector3(0, 1, 0));
Matrix4x4 world = coin.ComputeWorldMatrix();
```

`TeleportToWorld` keeps rotation and scale and teleports, so an interpolated entity jumps instead of smearing.

When you delete "the coin", delete its root:

```csharp
var root = coin.Parent;
(root.IsAlive && root.Has<SceneLink>() ? root : coin).DeleteTree();
```

Character controllers (`CharacterController2D`/`3D`) and navigation agents (`NavAgent`) work inside linked content: they move in world space and write their result back relative to the root, so a placed, turned character prefab needs no unlinking. See [Physics](physics.md#character-controllers).

### Per-instance values

When every instance needs its own value, such as which patrol route an enemy walks, which door a key opens, or a spawner's wave, you can override it in each one. Or put a small component on the **link root**, and have the prefab's code read it from there: then the value is in plain sight on the object you place. The root is saved per instance in the parent scene, with its name and transform, and a refresh of the source keeps it.

```csharp
// The per-instance value: a plain component, set on each placed instance's root (Inspector or code).
[SceneName("mygame.patrol-route")]
public struct PatrolRoute : IComponent { public int Index; }

// The prefab's code finds its instance's root and reads it.
static Entity InstanceRoot(Entity e)
{
    for (var p = e; p.IsAlive; p = p.Parent)
        if (p.Has<SceneLink>()) return p;
    return e;
}

InstanceRoot(enemy).TryGet<PatrolRoute>(out var route);   // default (route 0) when the instance sets none
```

```json
"Yeti.Name": { "Value": "Enemy B" },
"Yeti.Transforms.Transform3D": { "Position": [52, 3.2, -48], "Rotation": [0, 0.84, 0, 0.54], "Scale": [1, 1, 1] },
"mygame.patrol-route": { "Index": 1 },
"yeti.scene-link": { "Scene": "enemy.prefab.json" }
```

Keep these components small and give them a sensible default, because an instance placed without one gets `default`. The Forest sample does this for its enemies' routes (`PatrolRoute` and `Placement.InstanceOf` in `Forest.Shared`). To change what is inside one instance, [override it](#change-one-instance-of-a-prefab).

## Safe renames

Renaming or moving an asset in the editor's Assets panel (right-click > **Rename**, or drag onto a folder) **updates every reference** to it before the file moves:

1. Every check runs first: the target must not exist, it must stay inside the asset folder, and no asset in use may already be loaded under the new name. If any check fails, nothing changes.
2. Scenes, prefabs and data assets that refer to the file are rewritten. Only real references change: the rewrite understands the file format, so an unrelated string that happens to match is left alone.
3. The file moves, and anything already loaded is re-keyed, so the open scene keeps its unsaved edits.

A warning lists anything it couldn't update. The rewriter skips hand-written files with JSON comments rather than lose them, and lists them for you to fix by hand.

What's covered: asset handle fields (`Texture`, `SceneHandle`, `SharedMaterial`, `DataAsset<T>`, ...) and `string` fields marked `[AssetPath]`, in scenes (prefab overrides too), prefabs, materials and data assets. What isn't: paths written in your C# code, such as `scenes.Load("level2.scene.json")`. Keep those in one place (a constants class) so they're easy to find.

In code, the same machinery is `AssetReferences.Rewrite` and `AssetServer.Rename`. `AssetReferences.Find` only looks: it lists the files that refer to an asset.

## Scene settings

A scene can carry a `SceneSettings` component with its own gravity, clear colour, ambient light, fog and shadow distance. The editor's **Scene Settings** panel (a tab next to the Inspector) edits it. When the scene is active, the engine applies its values and puts the previous ones back when it unloads.

A 3D scene can also carry a `SceneLook` with the rest of its lighting, shadows, wind and effects, and a `PostProcess` for cameras without their own. The **Lighting** panel (Window menu) edits all of it. [A scene's look](rendering-and-shadows.md#a-scenes-look) says what it holds and what wins when code, the scene and the player's settings disagree.

Placing or pasting a whole scene into another drops these components, so the level you're in keeps its own.

## See also

- [Your first 2D game](first-2d-game.md) builds prefabs and levels step by step.
- [The editor](editor.md) covers Play, Stop and keeping play-mode changes.
- API: [Scenes](xref:Yeti.Scenes.Scenes), [SceneManager](xref:Yeti.Scenes.SceneManager), [SceneLink](xref:Yeti.Scenes.SceneLink), [Authored](xref:Yeti.Scenes.Authored).
