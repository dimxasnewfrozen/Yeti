# Wildwood: a forest hunt

A short (2 to 5 minutes), playable, third-person hunt, built only from Yeti's packages (M24, D-078). A hunter with a
bow follows a stag's tracks through a sunlit forest (scanned firs, pines and broadleaf trees, young firs and pines, ferns, shrubs and grass,
clear air with thin sun shafts through the canopy) to a clearing, takes it with the bow, and the scene ends. The level is
original; the assets are CC0 or CC-BY ([CREDITS.md](CREDITS.md)); it uses the style of the reference, never its
characters, creatures, names, art or levels.

```sh
dotnet run --project samples/Wildwood/Wildwood.Client                  # play (native Vulkan on Windows and Linux)
dotnet run --project samples/Wildwood/Wildwood.Client -- --smoke-flow  # the autopilot plays it to "The End" (about 80 s)
dotnet test samples/Wildwood/Wildwood.Tests                            # the hunt, headless
dotnet run --project samples/Wildwood/Wildwood.Client -- --editor      # Debug: the level in the editor
```

## How to play

| Input | Does |
|---|---|
| WASD / left stick | Move, relative to the camera |
| Shift / left stick click | Walk: quiet. The stag hears you **run** within 26 m, and notices anyone within 9 m |
| Right mouse (hold) / left trigger | Raise the bow; the mouse aims (the camera moves over your shoulder) |
| Left mouse (hold, release) / right trigger | Draw, then let go to loose. A fuller draw flies faster and hits harder; the ring tightens as you draw |
| Right mouse drag (bow down) / right stick | Look around |
| R / Start | Hunt again, at the end |

Follow the trail. Each sign (hoofprints, a snapped branch, a call from ahead, scraped bark) shows a line when you reach
it; the last one is the clearing. Arrows drop with distance: aim a little high far out. A startled stag bolts along its
route and settles again a few seconds later.

Flags: `--smoke-flow`, `--smoke N` / `--smoke-frames N` (screenshot `wildwood-smoke.png` and exit), `--view
hunter|stag|aim` (a close look at the hunter, the stag, or the hunter drawing), `--bench` (with `--smoke N`:
mean frame time, draw counts and the costliest systems), `--no-woods`, `--no-undergrowth`, `--no-mist` (A/B),
`--cpu-skinning`, `--clips` (logs the models' clip names), `--build-world <dir>`, `--backend vulkan|sdl3|raylib`,
`--window WxH`, and the [developer panel's](#developer-panel).

## Developer panel

**F1** opens it (in Debug, the engine's own stats overlay is on F3). While it is open the mouse is the panel's: the view
doesn't turn and the bow stays down; WASD still walks. Closed, it does nothing at all: its overrides are empty and its
entities don't exist until it first opens.

- **Every feature has a switch**, live, and its GPU time beside its fallback's (`feature | fallback`, milliseconds, a
  rolling median refreshed twice a second): TAA, SSR, GTAO, bloom, depth of field, auto-exposure; the mist, the distance
  haze, contact shadows, image-based light, PBR or Classic; wind, leaf translucency, GPU foliage and its Hi-Z culling; VRS and
  meshlets; ray-traced shadows, occlusion, reflections and global light. `cam` marks a cost inside the camera pass, which
  only Measure can tell. Above them: the time of day, the quality tier, anisotropy and the tone mapper.
- **What can't run says why**: not on this backend (SDL3 and raylib have no wind, contact shadows, ray tracing, VRS or
  meshlets), not on this GPU, or not at this quality tier (depth of field needs Ultra). Meshlets are built as the models
  load, so their switch needs a run started with `--panel` or `--meshlets`. SDL3 and raylib have no GPU
  timestamps: the times stay empty and Measure reports the frame time delta.
- **Measure** runs the engine's A/B probe on the chosen feature: v-sync off, 120 frames to settle, then off and on over
  six pairs of 60 frames. Hold still. Quit other GPU work first.
- **Reset** returns to the level's own look. The panel holds only overrides over what it reads from the running level
  (`DevLook.cs`), so there is no second copy of the look to keep up to date. While something is overridden, Inspector
  edits to the camera's post stack and the clock don't stick; Reset first. The tier it picks isn't saved.

| Flag | Does |
|---|---|
| `--panel` | Start with the panel open |
| `--hour H` | The time of day (the level's clock says 8.25; the sky's photograph stays a morning) |
| `--rt on|off|LIST` | Ray tracing: all of it, or some of `shadows,ao,reflections,gi` (native Vulkan) |
| `--vrs on|off`, `--meshlets on|off` | Variable-rate shading, GPU meshlets (native Vulkan) |
| `--pan R` | Turn the camera at R radians per second of game time, to look for ghosting |
| `--measure F` | Measure one feature, log it and exit (1 if it can't run here): `taa`, `ssr`, `ao`, `bloom`, `dof`, `exposure`, `fog`, `haze`, `contact`, `ibl`, `pbr`, `wind`, `translucency`, `gpu-foliage`, `hiz`, `vrs`, `meshlets`, `rt-shadows`, `rt-ao`, `rt-reflections`, `rt-gi` |
| `--frame-times N` | V-sync off; print the median of N frame times (after 120 to settle) and exit |
| `--golden NAME` | Save `wildwood-NAME.png` at frame 240 with a fixed frame time and exit; `--smoke-frames N` takes another frame |

**Golden shots** are data: `assets/goldens/NAME.prefab.json` holds the camera (`wildwood.golden-shot`: field of view, and
the hour, haze, reflections or shadow bias where they differ from the level's) and whatever else the shot needs. The HUD is
hidden. To add one, add the file and its name to `DevOptions.Goldens`.

| Shot | Shows |
|---|---|
| `path` | The start of the trail behind the hunter, in the level's own light |
| `clearing` | The stag in the grass, in the level's own light |
| `night` | 22:00 in the clearing under a procedural night sky: a campfire (GPU particles, emissive logs, a shadowed point light), 40 fireflies that are each a light, and the mist they light |
| `rain` | The trail in the rain: GPU particles that die on the depth buffer, and puddles with screen-space reflections |

## Layout

| Folder | What |
|---|---|
| `Wildwood.Shared/` | The rules, headless: the hunter and the bow, arrows (gravity, hits), the stag (route, grazing, startling, falling), the trail, the hunt's phases, the autopilot. Client, tests and editor add `HuntPlugin`. |
| `Wildwood.Client/` | What a player sees, hears and presses: the forest's look and dressing, the camera, the keys, the HUD, sounds, the smoke flow, the developer panel (`Dev*.cs`, `Features.cs`, `Golden.cs`), and the `--build-world` tool. |
| `Wildwood.Tests/` | The hunt on the real level, headless: the autopilot from the first track to "The End", the trail's order, startling, restarts, the bow's maths; the developer panel's flags, overrides and Reset, and the golden shots' data. |
| `assets/` | The level, prefabs and data assets, the terrain and the woods' scatter set, models, textures, sounds. |

## How a team works on it

The game is built the way a studio would build it: **engineers write systems and components with tunable fields;
designers and artists build and tune the game in the editor.** Code finds things by what they are (components), never
by coordinates.

**Engineers** (C#, `Wildwood.Shared` and `Wildwood.Client`) own the behaviour: `HunterSystem` (moving, drawing and
loosing), `ArrowSystem`, `CreatureSystem`, `TrackSystem`, `HuntFlowSystem`, the camera, the HUD. A new behaviour gets a
component with fields a designer can tune, and a system.

**Designers** (the editor, `--editor` in Debug) own the level and the numbers:

| To change | Edit |
|---|---|
| Where the hunter starts, where the stag grazes, its route | `wildwood.scene.json`: move the `Hunter` and `Stag` instances and the `Stop` entities under `Stag route`; each `RoutePoint` names the next stop, how long the stag waits and whether it grazes. The stag's instance has a `CreatureRoute` naming its first stop (a per-instance value on the link root, D-043). |
| The trail and its signs | The `Track N` instances: each link root has a `Track` (order, kind, the radius you find it in, the line it shows). Add one by placing `hoofprints.prefab.json` or `broken-branch.prefab.json` and giving it a `Track`. The `Trail point` entities (in order) guide the autopilot and keep ferns off the trail (`FoliageExclusion`). |
| Speeds, the bow, the hunt's pacing | `hunt.data.json` (`HuntTuning`): run and walk speed, draw time, arrow speed, gravity and damage, the end's hold and fade. Saved changes hot-reload into a running game. |
| How the stag behaves | `stag.prefab.json`'s `Creature`: walk and gallop speed, hearing and notice distance, how long it stays alert and flees, its body for hits. `Health` on the same entity. |
| Light, mist, shadows | The `Look` entity's `ForestLook` (volumetric mist and its sun shafts, the distance haze, shadow cascades), the `Clock` (`TimeOfDay`, 8.25 = a low morning sun, where the sky panorama's sun is), the `Sun`, and the `Camera`'s sky and post stack. |
| The third-person camera | The `Camera` entity's `HuntCamera`: distance, shoulder, aim distance and field of view, mouse speed, the end shot. |
| How the forest is drawn | `dressing.data.json` (`ForestDressing`): per woods prototype a model (rocks, stumps, logs) or a plant file (the trees: three levels of detail with their distances, then an impostor; leaf translucency; wind), and the undergrowth's foliage layers (ferns, shrubs, woods grass, the clearing's grass, young firs and pines: density, scale, slope, distance, levels of detail, shadow distance, the area it grows in, stiffness, translucency, wind). |
| Animations | `hunter.animgraph.data.json`, `stag.animgraph.data.json` (Window > Animation Graph). `--clips` lists the clip names. |

**The loop:** edit in the editor (or the JSON), save, press Play (or keep the game running: data assets hot-reload),
tweak, commit the changed files. Scene and data files are one line per component, so reviews and merges stay small.

**The code tool.** `Wildwood.Client --build-world samples/Wildwood/assets` is where the first version of the level came
from: it lays out the terrain (the trail worn in dirt, the clearing flattened), places about 1,300 trees, rocks, stumps
and logs off the trail, synthesizes the sounds, and writes the prefabs, data
assets and level. It is the only code that knows coordinates. Running it again **overwrites** the editor's changes, so
after the first build the files belong to the editor; change the generator only to regenerate from scratch.

## What it uses

Terrain with four painted layers (grass and rock on the hills beyond the woods) and collision; a scatter set (`ScatterColliders` and a `ScatterRenderer`) for the
woods, each tree drawn as meshes with materials by part (trunk, branches, foliage) at three levels of detail and an
impostor, the lightest level casting the shadows; foliage translucency and hierarchical wind; GPU foliage layers with exclusions and interactors for the undergrowth; volumetric fog with sun shafts and fog
volumes; a panorama sky (a Poly Haven HDRI) turned to the time of day's sun; cascaded shadows; GTAO, TAA (the engine's defaults), auto-exposure, bloom (bright parts only), ACES (fitted) and grading;
skinned models with animation graphs; a bone attachment for the bow; decals for the hoofprints; linked prefabs with
per-instance components; data assets; an ambience zone; physics character controllers and raycasts.

## Rough edges (feedback for the engine)

- Fixed in M24 (A8): clip names were cut at 31 characters, the importer ignored `inverseBindMatrices` (the hunter
  stood in a T-pose), and a clip's last key wasn't held. The sample now uses the downloaded
  models and their own clip names (`CharacterArmature|Idle_Gun_Pointing`), and the death clip lays the stag down.
- No CC0 bow animation: the gun-pointing clip stands in.
- About 13 to 16 ms a frame on an RTX 4060 laptop GPU at 1600×900 (`--bench`, quiet GPU; the laptop's speed varies
  between sessions): about 11 ms of scene and 4 ms of shadows. The B1c saplings, shrubs and ground cost about 0.4 ms
  over B1b in the same session.
- A glTF model's own materials take no translucency or wind, and scatter draws model levels without wind, so the trees
  are plant files read by the sample (`Plants.cs`) into meshes with materials, one scatter renderer per part over the
  same instances. `Meshes.Create` takes no vertex colours, so the wind weights come from the height.
- The dev path doesn't decode `.hdr` (the sky's docs list it): the HDRI is a tone-mapped PNG.
- No CC0 or CC-BY rigged, animated realistic deer or hunter can be downloaded without an account: the stag and the
  hunter are still Quaternius' low-poly models (CREDITS.md).
