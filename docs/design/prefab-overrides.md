# Prefab overrides (M25 step 2)

A linked prefab instance (`SceneLink`) can differ from its prefab and stay linked. This page is the design; the user guide is [Scenes and prefabs](../guides/scenes-and-prefabs.md#change-one-instance-of-a-prefab).

## Rules

1. **An instance stores only its differences.** Everything else keeps coming from the prefab file.
2. **What can differ:** field values, and added or removed components, tags and scripts, on any entity of the prefab, at any nesting depth. The instance's own root entity belongs to the scene, so it was always free to change.
3. **Not covered:** adding, removing, moving or reordering the prefab's entities, and the order of its scripts. Children parented to the *instance root* are ordinary scene entities, as before.
4. **Nothing is dropped silently.** An override whose target is gone stays in the file, does nothing, and is reported.

## Where they live

`SceneOverrides` (`yeti.scene-overrides`) sits beside `SceneLink` on the instance root. It is an ordinary component, so saves, session snapshots (Ctrl+R), Play/Stop snapshots, undo of a delete, and copies carry it without special cases. One line per override, sorted by target, component, script and field:

```json
"yeti.scene-link": { "Scene": "props/lamp.prefab.json" },
"yeti.scene-overrides": { "Items": [
  { "Target": "1", "Component": "Yeti.Graphics.PointLight", "Field": "Intensity", "Value": 4 },
  { "Target": "2/5", "Component": "Yeti.Graphics.MeshRenderer", "Field": "Material.Roughness", "Value": 0.3 },
  { "Target": "3", "Component": "Game.Breakable", "Kind": "Add", "Value": { "Health": 20 } },
  { "Target": "3", "Component": "yeti.scripts", "Script": "Game.Flicker", "Field": "Speed", "Value": { "Value": 2 } }
] }
```

- **`Target`** is the entity's id in the prefab file. Every save keeps ids, so renaming, reordering and reparenting inside the prefab don't matter. In a nested prefab it is a path: `2/5` is entity 5 of the prefab that entity 2 links.
- **`Component`** is the scene name, **`Field`** the field, with dots through plain structs. A list or array is one value.
- **`Script`** is the script's type name; a second one of the same type is `Game.Flicker#2`. The field `$disabled` is its switch.
- **`Value`** follows the scene rules. An entity inside it is `"@2/5"` (an entity of the instance) or `"#0"`, an index into the item's `Entities`, an ordinary entity list that is remapped like any other.
- The file format version stays 1. An engine without overrides skips the component with its usual warning.

## Which root owns an override

The outermost linked root that isn't itself prefab content: the one in the scene being edited. A prefab that contains an instance can hold overrides of its own on it. They are part of that prefab and are applied first, the scene's last.

## Applying

`SceneLinks.Expand` spawns the prefab's entities, expands nested links, then applies the root's overrides. Content entities carry a transient `SceneLinkPart` (file id and source scene), so targets resolve without `Authored` marks, in games too. When only a nested prefab reloads, the overrides of every enclosing root that reach into it are applied again.

Applying changes values and components only. It creates and deletes no entities, so spawn order, and with it anything that numbers entities in that order (network ids), is the same with and without overrides, and on server and client.

## Recording

The editor doesn't record edits; it compares. After each finished edit, undo and redo, it compares the touched entities with a clean spawn of the prefab in a scratch world and rewrites the list:

- a difference is an override;
- an override that still holds its value stays, also when the prefab has caught up with it;
- one that was set back to the prefab's value goes;
- one whose target can't be found stays.

So every editing tool works on prefab content without knowing about overrides, and undo needs no code of its own. It only compares while the instance matches the prefab's loaded version: after a reload the instance is refreshed first, from the recorded list. `Scenes.CaptureOverrides` is the same thing for game code.

Rejected: recording in each command (every tool and extension would need to), and comparing at save time (a reload in between would lose the edits, and stale overrides couldn't be told from new ones).

## Revert and apply

- **Revert** takes the prefab's value from the scratch world and drops the item. Undo puts the item back and applies it.
- **Apply to prefab** loads the prefab as the editor would open it, applies the chosen items, saves it in the canonical layout and reloads it, so other instances follow. An override inside a nested prefab becomes an override in the outer prefab's file. One that points at an entity outside the prefab can't be applied and stays. Undo restores the file.

A refresh replaces the instance's entities. The engine reports old and new ones by target, so the editor's selection and history follow.
