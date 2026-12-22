# Showcase

The M22 advanced-visuals showcase (working title "Valley", `docs/design/advanced-visuals.md` D5): a procedural valley
with huts, lanterns, a campfire, a stream, trees and a row of material spheres, from night to morning. It grows with
each M22 step; every feature it shows has a toggle in the panel. It runs on the engine's default backend (native Vulkan
on Windows and Linux, SDL3 on macOS).

```sh
dotnet run --project samples/Showcase                         # SDL3 (Vulkan; Metal on macOS)
dotnet run --project samples/Showcase -- --backend raylib     # OpenGL 3.3
```

| Input | What |
|---|---|
| Right mouse button (hold) | Look around |
| W A S D, Q / E, Shift | Move, down / up, faster |
| Tab | Walk on the ground / fly |
| F1 (or the panel's Hide button, then its tab) | Hide or show the panel |

The panel, in two columns: the time of day (21:00 at the left, through the night and dawn, to 9:00), PBR lighting (off:
Classic), image-based lighting, its reflections, the reflection probe around the spheres (baked at start and again when
the time moves by more than a quarter of an hour), the post stack (M22 S3: auto-exposure, the tone mapper, GTAO / SSAO /
off, bloom, depth of field with auto focus); clustered lighting (M22 S5; off: each camera keeps its 8 strongest
point lights), the light clusters' heat map, the number of firefly lights (0..1000); temporal effects (M22 S4, SDL3 only: anti-aliasing TAA / off, and
screen-space reflections on the stream, the spheres and the roofs); GPU foliage (M22 S7; off: the same grass and trees
placed and culled on the CPU), its Hi-Z occlusion culling, the foliage density, and the quality tier (the M21 settings
menu's `graphics.quality` row, saved with the graphics settings). TAA needs the Medium tier or above, reflections High
or above (at full resolution on Ultra). The camera draws into the HDR post buffer, so the window's MSAA never applies to
it: the anti-aliasing comparison is TAA against none.

Flags: `--hour H` (default 7.5), `--view huts|valley|meadow|spheres`, `--classic`, `--dof`, `--cpu-foliage`, `--no-hiz`,
`--taa on|off`, `--ssr on|off`, `--pan R` (turn the camera at R radians per second, to look for ghosting), `--no-panel`,
`--smoke N` (saves `showcase-smoke.png` after N seconds), `--smoke-frames N` (at frame N with a fixed frame time, for
goldens), `--fireflies N` (default 600), `--no-clustered`, `--heatmap`, `--bench S` (v-sync off, logs the mean frame
time over S seconds after 3 s, then exits), `--frame-times N`, `--rain`, `--tour`, `--measure F`, `--golden night|dawn|rain`, `--backend raylib|sdl3`,
`--window WxH`, `--msaa N`.

## Tour, goldens and the cost probe (M22 S9)

- **Guided tour** (`--tour`, or the panel's Play button): a fixed 70-second camera path from 22:00 to 7:30 for the
  pitch video: high over the stream and its lanterns, down to the village and the campfire (GPU flames, embers and
  smoke), through the fireflies, a walk through the meadow (the grass bends away), the spheres and the stream
  (screen-space reflections) at first light, and up over the valley at dawn. It hides the panel while it plays and runs
  on the game clock, so `--tour --smoke-frames N` captures the frame at N/60 s every time.
- **Golden shots** (`--golden night|dawn|rain`, D-076 D5): each sets the hour, the view, the rain and the fireflies,
  hides the panel, and saves `showcase-<name>.png` at frame 120 with a fixed frame time. Night is the village at 23:00
  with 600 fireflies, dawn the village, the spheres and the stream in the morning mist at 6:45, rain the spheres and the stream at 8:00 in the rain.
- **Rain** (`--rain`, the panel's Rain row): GPU particle streaks in a box over the camera that die on the depth buffer,
  with thicker distance fog.
- **GPU time beside each toggle** (M23b B6, `Costs.cs`; native Vulkan's full tier): the panel's green cells show each
  feature's GPU time in milliseconds, refreshed twice a second from a rolling median of the render graph's pass timings
  (`GpuPassTimings`), and the line under the title the GPU frame (every timed pass) and the camera pass. Where a feature
  replaces a fallback the cell shows both, `feature | fallback`: the active one measured, the other its last measurement
  or `-` (RT occlusion against GTAO, RT reflections against SSR, RT shadows against shadow maps, meshlets against the
  classic path, GPU against CPU particles and foliage). Costs inside the camera pass can't be timed by pass: `in camera
  pass`, `cam` and `+cam` mark them (RT shadows, GI's lookups, VRS's savings, meshlet and grass draws), and the Measure
  row gives them. SSR and GTAO say `RT instead` while their ray-traced twins replace them. The numbers follow the GPU's
  clocks: with v-sync on, a laptop GPU may clock down and every pass reads slower than in a measurement (which turns
  v-sync off). On SDL3 and raylib there are no GPU timestamps; the cells stay empty and the line says so.
- **Measure** (`--measure F`, or the panel's Measure row: pick the feature, press Measure, hold still): the A/B probe
  (`FrameTimeProbe` in Yeti.Client, D-076 D4, D-077 D9). It turns v-sync off, lets 120 frames settle, then switches the
  feature off and on over six pairs of 60-frame windows (alternating which comes first, dropping 8 frames after each
  switch), and reports the median difference with its spread. On native Vulkan it is the **GPU time** of the feature's
  passes, its fallback's, and the camera pass where part of the feature's cost sits there; on SDL3 and raylib the
  **frame time delta**, the whole frame's cost. Features: `taa`, `ssr`, `ao`, `bloom`, `dof`, `exposure`, `ibl`, `probe`,
  `clustered`, `gpu-foliage`, `hiz`, `rain`, `pbr`, `fog`, `meshlets`, `rt-shadows`, `rt-ao`, `rt-reflections`, `rt-gi`,
  `vrs`, `gpu-particles`. `--measure` logs the result and exits.
- **Every toggle switches live**, the ray-traced effects, GI, VRS and meshlets included: meshlets are built at load
  even while off (`MeshletRendering.BuildWhileOff`), and turning ray tracing on builds the acceleration structures over
  the next frames.

The night lights (M22 S5, `Lights.cs`): 60 lanterns on posts along both banks of the stream, 40 embers rising from the
campfire and up to 1,000 fireflies over the valley floor, each a real point light, about 700 in all by default. On SDL3
every lit surface takes the lights of its own cluster (`Lighting.Clustered`); on OpenGL the panel's toggle logs one
warning and the uniform path stays.

The camera's post stack (`FlyCamera.Post`): temporal anti-aliasing and screen-space reflections (default settings),
GTAO, auto-exposure (centre-weighted, EV -2.5..4, so the night stays dark and dawn closes the exposure down slowly),
energy-conserving bloom with no threshold, and AgX. Depth of field is off
until the panel (or `--dof`) turns it on; the default quality tier, High, doesn't allow it (D-076 D6), so set the
quality row to Ultra to see it.

Assets (M22 S9): CC0 only, 20 MB in the repo: ambientCG textures for the terrain (grass, rock, dirt), the huts (bricks,
roof tiles, planks) and the tree bark, and Poly Haven models for the fire pit, the lanterns, the boulders by the stream
and the barrels. See [CREDITS.md](CREDITS.md). The terrain's shape, the grass, the trees' shapes and every particle
effect stay procedural. A published build (`dotnet publish samples/Showcase -c Release -r win-x64`) compresses the textures to BC7 KTX2 (15.7 MB of assets published)
through the M21 import pipeline.
