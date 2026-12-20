# Showcase credits

Asset policy (D-076 D5): **CC0 only** (Poly Haven, ambientCG), each listed here with its source URL and licence, at
most 60 MB in the repo in total, 1k/2k textures, compressed.

Licences checked on 2026-12-20: Poly Haven's licence page (https://polyhaven.com/license) and ambientCG's
(https://ambientcg.com/license) both state CC0 1.0 Universal for every asset. CC0 needs no attribution; it is given here
anyway.

## Third-party assets

All in `assets/`. Changes from the downloads: raylib's image loader (and so the engine's dev path) reads no JPEG, so every
texture was converted to PNG; ambientCG sets keep their colour and OpenGL-convention normal maps, and their ambient
occlusion and roughness maps are packed into one `_arm.png` (occlusion in red, roughness in green, glTF's packing).
Everything is at 512² except the three terrain colour layers (1024²). The Poly Haven models are the 1k glTF downloads
with their textures resized to 512² and converted to PNG (the `.gltf` image URIs renamed to match); geometry (`.bin`) is
unchanged.

| Asset | Author | Source | Licence | Used for | Size in repo |
|---|---|---|---|---|---|
| Grass 004 (`textures/grass_*`) | ambientCG (Lennart Demes) | https://ambientcg.com/view?id=Grass004 | CC0 1.0 | terrain grass layer | 2.84 MB |
| Rock 030 (`textures/rock_*`) | ambientCG (Lennart Demes) | https://ambientcg.com/view?id=Rock030 | CC0 1.0 | terrain rock layer (slopes) | 2.91 MB |
| Ground 037 (`textures/ground_*`) | ambientCG (Lennart Demes) | https://ambientcg.com/view?id=Ground037 | CC0 1.0 | terrain dirt by the stream | 3.22 MB |
| Bark 012 (`textures/bark_*`) | ambientCG (Lennart Demes) | https://ambientcg.com/view?id=Bark012 | CC0 1.0 | tree trunks | 1.68 MB |
| Bricks 059 (`textures/bricks_*`) | ambientCG (Lennart Demes) | https://ambientcg.com/view?id=Bricks059 | CC0 1.0 | hut walls | 1.30 MB |
| Planks 021 (`textures/planks_*`) | ambientCG (Lennart Demes) | https://ambientcg.com/view?id=Planks021 | CC0 1.0 | hut doors and gables | 0.90 MB |
| Roofing Tiles 006 (`textures/roof_*`) | ambientCG (Lennart Demes) | https://ambientcg.com/view?id=RoofingTiles006 | CC0 1.0 | hut roofs | 0.98 MB |
| Stone Fire Pit (`models/stone_fire_pit/`) | Sebastian Platen | https://polyhaven.com/a/stone_fire_pit | CC0 1.0 | the campfire | 1.43 MB |
| Wooden Lantern 01 (`models/wooden_lantern_01/`) | James Ray Cock | https://polyhaven.com/a/wooden_lantern_01 | CC0 1.0 | lanterns by the huts and along the stream | 2.19 MB |
| Rock 07 (`models/rock_07/`) | Jenelle van Heerden | https://polyhaven.com/a/rock_07 | CC0 1.0 | boulders along the stream | 1.52 MB |
| Barrel 03 (`models/barrel_03/`) | Serhii Khromov | https://polyhaven.com/a/barrel_03 | CC0 1.0 | barrels by the huts | 1.14 MB |
| **Total** | | | | | **20.1 MB** |

No HDRI: the procedural sky and its image-based lighting already carry the night-to-dawn change, which a fixed HDRI
couldn't.

## Generated in code

The terrain's shape and splat weights, the stream, the hut, door and roof meshes (with world-scaled UVs), the trees, the
grass, the material spheres and plinth, the rain streak texture, and every particle effect (`Valley.cs`, `Foliage.cs`,
`Effects.cs`). The sky is Yeti's procedural sky, driven by the default day cycle.

## Published builds

`dotnet publish` runs the M21 import pipeline (`YetiImportAssets`, see `Showcase.csproj`): the `textures/` PNGs become
BC7-compressed KTX2 with their mips (normal maps too: BC5 would drop their blue channel, which the lit and terrain
shaders still read). The models' PNGs stay as they are, because the `.gltf` files name them directly. Published, the
assets folder is 15.7 MB.
