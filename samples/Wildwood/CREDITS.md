# Wildwood credits

Asset policy (D-078, last addendum): **CC0 or CC-BY** (any version; no NC, ND or SA), each listed here with its author,
source URL and licence, at most 150 MB in the repo, textures 2k at most, PNG (the engine's dev path reads no JPEG).

Licences checked on 2026-12-22 (the B1b and B1c assets again at download time): Poly Haven's licence page (https://polyhaven.com/license) states CC0 1.0 Universal for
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
| Hooded Adventurer (`models/quaternius/hunter.glb`) | Quaternius | https://poly.pizza/m/y9KWOVG21R | CC0 1.0 | the hunter, with its 24 clips (no bow clip exists, see below) | the sword's mesh unhooked from the hand (and dropped from the file); otherwise as downloaded | 1.49 MB |
| Stag (`models/quaternius/stag.glb`) | Quaternius | https://poly.pizza/m/tQdzbZ1Cmw (Ultimate Animated Animal Pack) | CC0 1.0 | the creature: walk, gallop, graze, alert, death | the file carries every clip twice (short names and `AnimalArmature\|` names, the same keys to 0.003): the short-named copy dropped | 0.67 MB |
| Wooden Bow (`models/quaternius/bow.glb`) | Quaternius | https://poly.pizza/m/QnpqjLSKFU | CC0 1.0 | the hunter's bow | none | 0.04 MB |
| Arrow (`models/quaternius/arrow.glb`) | Quaternius | https://poly.pizza/m/Rt48KEPDGt | CC0 1.0 | arrows | none | 0.02 MB |
| Dry Branches Medium 01 (`models/dry_branches_medium_01/`) | Rico Cilliers | https://polyhaven.com/a/dry_branches_medium_01 | CC0 1.0 | the broken-branch tracks | 8-bit PNG | 7.07 MB |
| Tree Stump 01 (`models/tree_stump_01/`) | Rob Tuytel | https://polyhaven.com/a/tree_stump_01 | CC0 1.0 | stumps in the woods | 8-bit PNG | 7.88 MB |
| Rock Moss Set 01 (`models/rock_moss_set_01/`) | Kless Gyzen | https://polyhaven.com/a/rock_moss_set_01 | CC0 1.0 | mossy rock clusters in the woods | 8-bit PNG | 5.50 MB |
| Dead Tree Trunk (`models/dead_tree_trunk/`) | Rob Tuytel | https://polyhaven.com/a/dead_tree_trunk | CC0 1.0 | fallen logs | 8-bit PNG | 8.38 MB |
| Dirt Floor (`textures/dirt_floor_*`) | eye-candy.xyz | https://polyhaven.com/a/dirt_floor | CC0 1.0 | terrain: the trail | 8-bit PNG; colour and normal maps only | 4.90 MB |
| Fern 02 (`models/plants/fern.*`) | Rob Tuytel, Rico Cilliers | https://polyhaven.com/a/fern_02 | CC0 1.0 | ferns (foliage layer) | 8-bit PNG, the alpha map merged into the colour map's alpha; the four ferns' meshes merged into one plant file (`plant.py`, below) | 1.88 MB |
| Shrub 04 (`models/plants/shrub.*`) | Rico Cilliers | https://polyhaven.com/a/shrub_04 | CC0 1.0 | shrubs (foliage layer) | as Fern 02 | 2.49 MB |
| Grass Medium 01 (`models/plants/grass.*`) | Rob Tuytel, Rico Cilliers | https://polyhaven.com/a/grass_medium_01 | CC0 1.0 | grass clumps in the woods | three of its clumps (tall a, tall b, mid b) as one plant file; PNG, normal and ARM maps at 512² | 1.62 MB |
| Fir Tree 01 (`models/trees/fir/`) | Rob Tuytel, Rico Cilliers | https://polyhaven.com/a/fir_tree_01 | CC0 1.0 | fir trees in the woods | tree a only, as a plant file (`tree.py`, below): trunk, branches and twigs at three levels of detail (branches two: they stop at the middle distance) (the 4.1M-triangle twigs thinned to 3.5%, 1.2% and 0.3% and grown 2.2×, 3.2×, 5.5× about their attachment points; the wood decimated); the dead branches left out; PNG, branch maps at 512² | 21.8 MB |
| Pine Tree 01 (`models/trees/pine/`) | Rob Tuytel, Rico Cilliers | https://polyhaven.com/a/pine_tree_01 | CC0 1.0 | pine trees in the woods | tree a only, as Fir Tree 01 (twigs 3%, 0.9%, 0.25%); the trunk uses Fir Tree 01's bark maps (the same scan) | 18.5 MB |
| Tree Small 02 (`models/trees/broadleaf/`) | Rico Cilliers | https://polyhaven.com/a/tree_small_02 | CC0 1.0 | broadleaf trees in the woods | scaled 2.6× (about 12 m); as Fir Tree 01 (leaves 11%, 3%, 0.8%) | 23.5 MB |
| Fir Sapling (`models/trees/fir/sapling_fir.*`) | Rob Tuytel, Rico Cilliers | https://polyhaven.com/a/fir_sapling | CC0 1.0 | young firs between the trees (foliage layer) | sapling a only, as Fir Tree 01 (twigs 30%, 8%, 2.5%, grown 1.35×, 2.2×, 3.3×); the twig alpha map merged into the colour map's alpha and thickened (5 px) so the needles survive the mips; the stem uses Fir Tree 01's branch maps (the same scan) | 5.2 MB |
| Pine Sapling Small (`models/trees/pine/sapling_pine.*`) | Rob Tuytel, Rico Cilliers | https://polyhaven.com/a/pine_sapling_small | CC0 1.0 | young pines between the trees (foliage layer) | as Fir Sapling; the stem uses Pine Tree 01's branch maps | 5.9 MB |
| Forest Leaves 04 (`textures/forest_leaves_04_*`) | Rob Tuytel | https://polyhaven.com/a/forest_leaves_04 | CC0 1.0 | terrain: the woods' floor (needles and leaf litter) | 8-bit PNG; colour map at 2k, normal map at 1k | 12.0 MB |
| Forest Ground 01 (`textures/forrest_ground_01_*`) | Rob Tuytel | https://polyhaven.com/a/forrest_ground_01 | CC0 1.0 | terrain: the clearing, mossy patches and the grass on the rim hills | 8-bit PNG, colour and normal maps only | 4.7 MB |
| Mossy Rock (`textures/mossy_rock_*`) | Rob Tuytel | https://polyhaven.com/a/mossy_rock | CC0 1.0 | terrain: rock on the rim hills' steeper slopes | 8-bit PNG, colour and normal maps only | 4.3 MB |
| Kloofendal 28d Misty (`textures/kloofendal_28d_misty_2k.png`) | Greg Zaal, Jenelle van Heerden | https://polyhaven.com/a/kloofendal_28d_misty | CC0 1.0 | the sky (a panorama turned so its sun, 28.7° up, is the clock's sun at 8.25) | the 2k HDR tone-mapped to an 8-bit PNG (the dev path decodes no `.hdr`) | 1.77 MB |
| **Total third-party** | | | | | | **about 140 MB** |

**The bow animation.** No CC0 character pack we could find has a bow clip. The hunter raises the bow with Quaternius'
`Idle_Gun_Pointing` (the arm held out) and looses with `Gun_Shoot`; the bow model is held in the right hand
(`HeldItem` on `Wrist.R`). A proper draw clip is a later art task.

## Generated by the sample (CC0)

Made by `Wildwood.Client --build-world` (`WorldBuilder.cs`, `Generators.cs`) and committed:

- **The hoofprint decal** (`textures/hoofprint.png`).
- **The sounds** (`sounds/`, 0.62 MB): wind, three birds, the bow's release, an arrow landing, a hit, the stag's call
  and snort, all synthesized.
- **The terrain, the woods' scatter set, the level, prefabs and data assets** (`*.terrain`, `*.scatter`, `*.json`).

The rain shot's streak (`textures/rain-streak.png`, 64×64) is one soft vertical line drawn by a script, and the other
golden-shot content (`goldens/`) is built from the engine's primitives.

The grass clump in the clearing is built in code (`Look.cs`).

**Plant files.** The trees and plants are Poly Haven scans turned into plain glTF files by two offline scripts (Python
with NumPy, Pillow and fast-simplification, kept out of the repo): `tree.py` splits a tree by material into trunk,
branches and foliage, bakes texture transforms into the UVs, thins the leaves and twigs by whole connected pieces (a
twig keeps all its needles), merges an alpha map into the leaves' colour map (the saplings) and grows the survivors about the point nearest the trunk, decimates the wood, and writes
one mesh per part and level (`trunk.0` .. `foliage.2`); `plant.py` merges a plant's meshes into one. `Plants.cs` reads
them into meshes with materials, so the leaves take translucency and the trees sway in the wind.

**Total in the repo: 140.7 MB** (`samples/Wildwood/assets`).
