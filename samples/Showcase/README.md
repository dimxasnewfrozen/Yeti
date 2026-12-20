# Showcase

The M22 advanced-visuals showcase (working title "Valley", `docs/design/advanced-visuals.md` D5): a procedural valley
with huts, lanterns, a campfire, a stream, trees and a row of material spheres, from night to morning. It grows with
each M22 step; every feature it shows has a toggle in the panel. It runs on the SDL3 backend by default.

```sh
dotnet run --project samples/Showcase                         # SDL3 (Vulkan; Metal on macOS)
dotnet run --project samples/Showcase -- --backend raylib     # OpenGL 3.3
```

| Input | What |
|---|---|
| Right mouse button (hold) | Look around |
| W A S D, Q / E, Shift | Move, down / up, faster |
| Tab | Walk on the ground / fly |
| F1 | Hide or show the panel |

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
time over S seconds after 3 s, then exits), `--frame-times N`, `--backend raylib|sdl3`, `--window WxH`, `--msaa N`.

The night lights (M22 S5, `Lights.cs`): 60 lanterns on posts along both banks of the stream, 40 embers rising from the
campfire and up to 1,000 fireflies over the valley floor, each a real point light, about 700 in all by default. On SDL3
every lit surface takes the lights of its own cluster (`Lighting.Clustered`); on OpenGL the panel's toggle logs one
warning and the uniform path stays.

The camera's post stack (`FlyCamera.Post`): temporal anti-aliasing and screen-space reflections (default settings),
GTAO, auto-exposure (centre-weighted, EV -2.5..4, so the night stays dark and dawn closes the exposure down slowly),
energy-conserving bloom with no threshold, and AgX. Depth of field is off
until the panel (or `--dof`) turns it on; the default quality tier, High, doesn't allow it (D-076 D6), so set the
quality row to Ultra to see it.

Assets: none downloaded yet, see [CREDITS.md](CREDITS.md).
