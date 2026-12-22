# Texture streaming (M24 A7)

Keeps only the mips each texture needs on the GPU, within a memory budget. It extends the KTX2 streaming of M21
([shipping essentials](shipping-essentials.md) 3.6) to the textures a 3D game is really made of, and makes it invisible.

## Before this step
| Path | Mips | Streamed since M21? |
|---|---|---|
| KTX2 texture assets | from the file | yes, when `TextureStreaming.Enabled` (re-created from the file for every change) |
| PNG texture assets, `Trilinear` | generated on the GPU at load | no |
| PNG texture assets, `Point`/`Bilinear` | none | no (nothing to stream) |
| glTF material maps (SDL3 and native importers) | generated on the GPU at load; one RGBA8 texture per map, so an ARM image costs three | no |
| Terrain layers | texture assets that get mips on first use | KTX2 only |

Renderers named a texture through its handle and resolved it at every draw, so a new device texture can replace an old
one between frames; hot reload already relied on it. The bindless heap frees a slot, and the device an image, only once
no frame in flight can use them. M21's planner only knew the base colour of `MeshRenderer`s, sized textures by the mesh's
bounding sphere, dropped mips as soon as they were surplus, and swapped with a visible pop.

**Memory today** (uncompressed RGBA8, full chains): Wildwood's glTF files name 334.7 MiB of maps, the Showcase's 26.7 MiB
plus its texture assets. The measured totals are in the D-078 addendum.

## Design
- **Residency.** A streamed texture is a device texture holding file mips `top`..last. A change creates a new one, uploads
  only the mips that are new, copies the rest from the old one on the GPU (`IGpuDevice2.UploadMips`), and swaps it in
  under the same handle in `First`, before anything is recorded. The old one is destroyed with the device's usual
  deferral. Dropping mips therefore reads no file. No sparse images: they need more device support and buy little here.
- **Sources.** KTX2: only the byte ranges of the new mips. PNG: the file has one image, so the worker reads and decodes all
  of it and box-filters the chain; **streaming a PNG saves GPU memory and uploads, not disk reads or decoding**. glTF maps
  remember where their image is (a file, or a byte range of the `.glb`/`.bin`); maps in data URIs, and OBJ's, load whole.
- **Need.** For each drawn mesh, `mip = log2(texels per unit / pixels per unit) + mip bias`. Texels per unit come from
  the mesh's UVs (2nd percentile of the least dense direction by area, so stretched triangles stay sharp), pixels per unit from the nearest
  point of the instance's bounds. The renderers already have both on the CPU, so there is no GPU feedback pass. GPU-placed
  foliage uses the camera's height over the ground.
- **What stays whole.** UI, fonts, LUTs, render targets and data textures never enter (no mips, or not a file). A
  mipmapped texture that no 3D surface ever claims (a sky, a decal) goes to full detail
  where the budget has room after the claimed ones; it never raises their bias.
- **Budget.** When the wanted mips don't fit, one global bias, the smallest that fits, is added to every want: everything
  gets slightly blurrier instead of a few textures collapsing. What that leaves of the budget goes back to single textures,
  those already holding the mip first, so the budget is used and a wavering total changes one texture, not all. Mips nobody wants stay cached until the memory is needed or
  `EvictAfterSeconds` pass. The starting mips (64 KB a texture) are a floor, so an impossible budget is exceeded, not
  thrashed.
- **Uploads.** At most `MaxUploadBytesPerFrame`, split into rows, so one 2k mip can't take a frame. At most
  `MaxConcurrentReads` decodes run at once, which also bounds the CPU memory in flight.
- **No pop.** The new texture starts with its sampler's `MinLod` at the old top and slides to 0 in quarter-mip steps over
  `FadeSeconds`; a visible demotion slides out first. `MinLod` clamps after the hardware's LOD, so TAA's bias and
  anisotropy are untouched.
- **Impostors and reflection probes** draw the scene once and keep it: a bake made while mips are missing is made once more
  when they have arrived. A want lasts a second without being repeated, so a view drawn once gets its mips.
- **Determinism.** `Synchronous` finishes every change in the frame that asks for it, without a cap or fades, on a clock
  that counts frames. Captures use it.
- **Backends.** Native Vulkan's full tier. SDL3 and OpenGL keep M21's KTX2 streaming when a game enables it and otherwise
  load whole.
- **Default: off** (`QualityTier.TextureStreaming`); the player's setting wins over the game's, the game's over the tier's.
