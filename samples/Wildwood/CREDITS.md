# Wildwood credits

Asset policy (D-078, last addendum): **CC0 or CC-BY** (any version; no NC, ND or SA), each listed here with its author,
source URL and licence, at most 150 MB in the repo, textures 2k at most, PNG (the engine's dev path reads no JPEG).

Licences checked on 2026-12-22 (the B1b assets again at download time): Poly Haven's licence page (https://polyhaven.com/license) states CC0 1.0 Universal for
every asset; the Quaternius models' pages on Poly Pizza list "CC0 1.0" with Quaternius as the creator, and Quaternius'
own pack pages (https://quaternius.com) state CC0. CC0 needs no attribution; it is given here anyway.

Nothing here comes from an existing game: the hunter, the stag, the forest and the level are original to this sample
(D-078).

## Third-party assets

All in `assets/`. Changes from the downloads are listed per row; "8-bit PNG" means the Poly Haven 1k PNG maps (some
16-bit) were re-encoded as 8-bit PNG, at the same 1024² size. The `.gltf` files are Poly Haven's 1k glTF downloads with
their image URIs pointed at those PNGs; geometry (`.bin`) is unchanged.

| Asset | Author | Source | Licence | Used for | Changes | Size in repo |
|---|---|---|---|---|---|---|
| Hooded Adventurer (`models/quaternius/hunter.glb`) | Quaternius | https://poly.pizza/m/y9KWOVG21R | CC0 1.0 | the hunter, with its 24 clips (no bow clip exists, see below) | the sword's mesh unhooked from the hand; the four identical skins merged and the four body meshes made one skinned node; the clip names' `CharacterArmature\|` prefix dropped; the mesh re-bound to the node rest pose (positions and normals pre-skinned, inverse bind matrices rewritten), because Yeti's importer takes the bind pose from the rest pose | 1.56 MB |
| Stag (`models/quaternius/stag.glb`) | Quaternius | https://poly.pizza/m/tQdzbZ1Cmw (Ultimate Animated Animal Pack) | CC0 1.0 | the creature: walk, gallop, graze, alert, death | none | 1.04 MB |
| Wooden Bow (`models/quaternius/bow.glb`) | Quaternius | https://poly.pizza/m/QnpqjLSKFU | CC0 1.0 | the hunter's bow | none | 0.04 MB |
| Arrow (`models/quaternius/arrow.glb`) | Quaternius | https://poly.pizza/m/Rt48KEPDGt | CC0 1.0 | arrows | none | 0.02 MB |
| Dry Branches Medium 01 (`models/dry_branches_medium_01/`) | Rico Cilliers | https://polyhaven.com/a/dry_branches_medium_01 | CC0 1.0 | the broken-branch tracks | 8-bit PNG | 7.07 MB |
| Tree Stump 01 (`models/tree_stump_01/`) | Rob Tuytel | https://polyhaven.com/a/tree_stump_01 | CC0 1.0 | stumps in the woods | 8-bit PNG | 7.88 MB |
| Rock Moss Set 01 (`models/rock_moss_set_01/`) | Kless Gyzen | https://polyhaven.com/a/rock_moss_set_01 | CC0 1.0 | mossy rock clusters in the woods | 8-bit PNG | 5.50 MB |
| Dead Tree Trunk (`models/dead_tree_trunk/`) | Rob Tuytel | https://polyhaven.com/a/dead_tree_trunk | CC0 1.0 | fallen logs | 8-bit PNG | 8.38 MB |
| Forest Leaves 02 (`textures/forest_leaves_02_*`) | Rob Tuytel | https://polyhaven.com/a/forest_leaves_02 | CC0 1.0 | terrain: the leaf-litter floor | colour and normal maps only | 6.03 MB |
| Forest Ground 04 (`textures/forest_ground_04_*`) | Rob Tuytel, Rico Cilliers | https://polyhaven.com/a/forest_ground_04 | CC0 1.0 | terrain: the clearing and mossy patches | colour and normal maps only | 5.53 MB |
| Dirt Floor (`textures/dirt_floor_*`) | eye-candy.xyz | https://polyhaven.com/a/dirt_floor | CC0 1.0 | terrain: the trail | 8-bit PNG; colour and normal maps only | 4.90 MB |
| Fern 02 (`models/plants/fern.*`) | Rob Tuytel, Rico Cilliers | https://polyhaven.com/a/fern_02 | CC0 1.0 | ferns (foliage layer) | 8-bit PNG, the alpha map merged into the colour map's alpha; the four ferns' meshes merged into one plant file (`plant.py`, below) | 1.88 MB |
| Shrub 04 (`models/plants/shrub.*`) | Rico Cilliers | https://polyhaven.com/a/shrub_04 | CC0 1.0 | shrubs (foliage layer) | as Fern 02 | 2.49 MB |
| Grass Medium 01 (`models/plants/grass.*`) | Rob Tuytel, Rico Cilliers | https://polyhaven.com/a/grass_medium_01 | CC0 1.0 | grass clumps in the woods | three of its clumps (tall a, tall b, mid b) as one plant file; PNG, normal and ARM maps at 512² | 1.62 MB |
| Fir Tree 01 (`models/trees/fir/`) | Rob Tuytel, Rico Cilliers | https://polyhaven.com/a/fir_tree_01 | CC0 1.0 | fir trees in the woods | tree a only, as a plant file (`tree.py`, below): trunk, branches and twigs at three levels of detail (the 4.1M-triangle twigs thinned to 3.5%, 1.2% and 0.3% and grown 2.2×, 3.2×, 5.5× about their attachment points; the wood decimated); the dead branches left out; PNG, branch maps at 512² | 21.2 MB |
| Pine Tree 01 (`models/trees/pine/`) | Rob Tuytel, Rico Cilliers | https://polyhaven.com/a/pine_tree_01 | CC0 1.0 | pine trees in the woods | tree a only, as Fir Tree 01 (twigs 3%, 0.9%, 0.25%) | 22.6 MB |
| Tree Small 02 (`models/trees/broadleaf/`) | Rico Cilliers | https://polyhaven.com/a/tree_small_02 | CC0 1.0 | broadleaf trees in the woods | scaled 2.6× (about 12 m); as Fir Tree 01 (leaves 11%, 3%, 0.8%) | 22.8 MB |
| Aerial Grass Rock (`textures/aerial_grass_rock_*`) | Rob Tuytel | https://polyhaven.com/a/aerial_grass_rock | CC0 1.0 | terrain: grass and rock on the rim hills beyond the woods | 8-bit PNG, colour and normal maps only | 3.77 MB |
| Kloofendal 28d Misty (`textures/kloofendal_28d_misty_2k.png`) | Greg Zaal, Jenelle van Heerden | https://polyhaven.com/a/kloofendal_28d_misty | CC0 1.0 | the sky (a panorama turned so its sun, 28.7° up, is the clock's sun at 8.25) | the 2k HDR tone-mapped to an 8-bit PNG (the dev path decodes no `.hdr`) | 1.77 MB |
| **Total third-party** | | | | | | **about 129 MB** |

**The bow animation.** No CC0 character pack we could find has a bow clip. The hunter raises the bow with Quaternius'
`Idle_Gun_Pointing` (the arm held out) and looses with `Gun_Shoot`; the bow model is held in the right hand
(`HeldItem` on `Wrist.R`). A proper draw clip is a later art task.

## Generated by the sample (CC0)

Made by `Wildwood.Client --build-world` (`WorldBuilder.cs`, `Generators.cs`) and committed:

- **The hoofprint decal** (`textures/hoofprint.png`).
- **The sounds** (`sounds/`, 0.62 MB): wind, three birds, the bow's release, an arrow landing, a hit, the stag's call
  and snort, all synthesized.
- **The terrain, the woods' scatter set, the level, prefabs and data assets** (`*.terrain`, `*.scatter`, `*.json`).

The grass clump in the clearing is built in code (`Look.cs`).

**Plant files.** The trees and plants are Poly Haven scans turned into plain glTF files by two offline scripts (Python
with NumPy, Pillow and fast-simplification, kept out of the repo): `tree.py` splits a tree by material into trunk,
branches and foliage, bakes texture transforms into the UVs, thins the leaves and twigs by whole connected pieces (a
twig keeps all its needles) and grows the survivors about the point nearest the trunk, decimates the wood, and writes
one mesh per part and level (`trunk.0` .. `foliage.2`); `plant.py` merges a plant's meshes into one. `Plants.cs` reads
them into meshes with materials, so the leaves take translucency and the trees sway in the wind.

**Total in the repo: 130.3 MB** (`samples/Wildwood/assets`).
