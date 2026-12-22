# Textures and import

Source assets (PNG textures, FBX models) are what you edit; **import products** are what a game ships: textures
block-compressed into KTX2 files, FBX models converted to glTF binary. `Yeti.Import` makes products at build time and
caches them, so the work is done once per change, never on the player's machine.

A publish does all of it for you: `Yeti.Build` runs the `yeti-import` tool over the published assets and packs the
products ([The publish step](#the-publish-step)). At run time the texture loader reads KTX2, decodes on the CPU where a
GPU lacks a format ([CPU fallback](#cpu-fallback)), and can stream mips by distance within a budget
([Streaming](#streaming)). Debug runs keep loading the PNGs, so iteration stays fast.

## Why compress textures

A 2048×2048 RGBA texture is 16 MB in video memory as PNG pixels, 4 MB as BC7, and its mips come from the file instead
of being generated at load. The GPU samples BC formats directly, so compressed textures also load and draw faster.

| Use | Format | Bytes per texel | Chosen when |
|---|---|---|---|
| Colour, with or without alpha | **BC7** | 1 | the default |
| Tangent-space normal maps | **BC5** (red, green) | 1 | `"usage": "normal"` (model processors mark normal maps) |
| Masks, heights, roughness | **BC4** (red) | 0.5 | `"usage": "mask"` |
| Opaque colour, low budget | **BC1** | 0.5 | only when a sidecar asks for `"bc1"` |
| Anything | uncompressed (the source file) | 4 | compression is off, the texture is small, or `"none"` |

Block compression smears hard pixel edges, so **2D projects keep it off** and 3D projects turn it on. With the publish
step, that is the MSBuild property `YetiTextureCompression` (`none` in the 2D template, `bc` in the 3D one); with the
API, `TextureProcessorOptions.Compress`.

## Choosing per texture

`TextureProcessor.Choose` decides, for each texture:

1. An explicit `compression` in the texture's sidecar wins.
2. Otherwise (`auto`), the texture stays uncompressed when the project's compression is off, or when either side is
   smaller than `TextureProcessorOptions.MinSize` (default 64 px, MSBuild `YetiTextureMinSize`).
3. Otherwise its `usage` picks BC7, BC5 or BC4.

An uncompressed texture has no product: the PNG ships as it is.

## Sidecar settings

Put a `<file>.import.json` next to any source asset to override the defaults. Every key is optional:

```json
{ "compression": "bc7", "mips": true, "srgb": false, "usage": "color", "quality": "balanced" }
```

| Key | Values | Default |
|---|---|---|
| `compression` | `auto`, `none`, `bc7`, `bc5`, `bc4`, `bc1` | `auto` |
| `mips` | full mip chain down to 1×1 | `true` |
| `srgb` | the colours are sRGB-encoded; recorded in the file (`BC7_SRGB`, `BC1_RGBA_SRGB`, `R8G8B8A8_SRGB`) for physically based shading; today's gamma-space shading treats both the same | `false` |
| `usage` | `color`, `normal`, `mask` | `color` |
| `quality` | `fast`, `balanced`, `best` (encoder effort) | `balanced` |
| `frameRate`, `scale` | models only, see [FBX](fbx.md) | the file's rate, 1 |

A typo never breaks a build: unknown keys and bad values become warnings and keep the default.

## Running the pipeline

```csharp
using Yeti.Import;

var pipeline = new ImportPipeline(ImportCache.ForProject(projectDir))
    .Add(new TextureProcessor(new TextureProcessorOptions { Compress = true, MinSize = 64 }));

var result = pipeline.Import("assets/textures/rock.png");
// result.ProductPath: the cached product (.yeti/import-cache/<sha256>.ktx2), or null when the PNG ships as it is.
// result.FromCache, result.Note ("BC7, 1024x1024, 11 mip level(s)"), result.Warnings
```

Reference `Yeti.Import` with `PrivateAssets="all"`: it is a build-time package and never reaches a published game.
The processor reads PNG itself; pass `TextureProcessorOptions.Decoder` for other formats. Without a decoder those files
ship as they are. Most games never call the API: the publish step below does.

A product's name is its source's plus the product extension: `rock.png` becomes `rock.png.ktx2`. Scenes keep naming
`textures/rock.png`; the published redirect manifest points that key at the product.

## Models: meshlets

`MeshletProcessor` adds a meshlet stream to `.glb` models (`tree.glb` becomes `tree.glb.glb`): meshoptimizer v1.3
reorders each primitive's triangles for the vertex cache, cuts them into meshlets of up to 64 vertices and 124 triangles
and computes their bounding spheres and normal cones, stored as the `YETI_meshlets` extension (listed as used, not
required, so every glTF reader still loads the file). The native Vulkan backend draws them with mesh shaders
([Large scenes](large-scenes.md#gpu-driven-meshlets-native-vulkan)); other backends ignore them. `yeti-import` runs it
by default (`--no-meshlets` turns it off), and the FBX processor adds the stream to the GLB it writes. Primitives under
`MeshletOptions.MinTriangles` (64) get none, and a model with none ships as it is. The renderer draws meshlets of at
most 64 vertices and 124 triangles; a stream built with larger limits is replaced at load by the simpler builder.

```csharp
var pipeline = new ImportPipeline(ImportCache.ForProject(projectDir))
    .Add(new MeshletProcessor(new MeshletOptions { MaxVertices = 64, MaxTriangles = 124, ConeWeight = 0.25f }));
```

The native library (`yeti_meshopt`, meshoptimizer's MIT sources plus Yeti's wrapper) is built from source like the FBX
one (`native/meshoptimizer/build.ps1` or `build.sh`) and ships only in the `Yeti.Import` package and its tool, never in a
game. Without it, `.glb` models ship as they are (the build says so) and the renderer builds meshlets at load.

## The publish step

`dotnet publish` (and `YetiPublish`, `publish.ps1`, the editor's Publish) runs `Yeti.Build`'s `YetiImportAssets` target
after the files are copied and **before** the asset pack is written:

1. `yeti-import` imports every source in the published `assets/` folder: textures to KTX2, `.fbx` models to `.glb`
   (with the `yeti_fbx` native under the tool's `runtimes/` folder), and `.glb` models to `.glb` with a
   [meshlet stream](#models-meshlets) (`yeti_meshopt`, also under `runtimes/`). Every backend but native Vulkan ignores
   the stream; `--no-meshlets` leaves `.glb` models as they are when you run the tool by hand.
2. Each product replaces its source in the output: `textures/rock.png` becomes `textures/rock.png.ktx2`. A texture
   that stays uncompressed keeps its PNG. Sidecars (`*.import.json`) are build input and are removed.
3. `assets/.yeti/imports.json` maps each source to its product, so the asset key stays the source's path:

   ```json
   { "version": 1, "redirects": { "textures/rock.png": "textures/rock.png.ktx2" } }
   ```

4. With `-p:YetiAssetPack=zip` the folder is then packed; `.ktx2` files are stored uncompressed (they are compressed
   already, and streaming reads mip ranges straight from the pack).

At startup the log says `Loading N assets from their import products (.yeti/imports.json)`.

| MSBuild property | Default | |
|---|---|---|
| `YetiTextureCompression` | `none` (2D and net templates), `bc` (3D template) | `bc` compresses textures whose settings say `auto` |
| `YetiTextureMinSize` | `64` | under `bc`, `auto` textures smaller than this on a side stay uncompressed |
| `YetiImportAssets` | `true`, `false` for headless servers | `false` publishes the assets as they are |
| `YetiImportFbx` | `true` | `false` ships `.fbx` files as they are |
| `YetiImportCacheDir` | `.yeti/import-cache` next to `yeti.project.json` | the same cache as the editor and the API |

Per texture, an MSBuild item works like a sidecar for many files at once (a sidecar still wins):

```xml
<ItemGroup>
  <YetiTexture Include="../assets/ui/**/*.png" Compression="none" />
  <YetiTexture Include="../assets/terrain/*_n.png" Compression="bc" Usage="normal" />
</ItemGroup>
```

`Compression` takes `none`, `bc` (compressed, the format picked by `Usage`: BC7, BC5 or BC4), `bc7`, `bc5`, `bc4`,
`bc1` or `auto`; `Srgb`, `Mips`, `Usage` and `Quality` are the sidecar's keys.

**The tool.** `yeti-import` ships in the `Yeti.Import` package's `tools/` folder. The templates reference the package
for that alone (`PrivateAssets="all" IncludeAssets="build"`), so nothing of it reaches the game. With engine source
(`YetiSource`), the target builds it from `src/Yeti.Import.Tool`. You can also run it by hand:
`dotnet exec yeti-import.dll <published assets folder> --compression bc --cache .yeti/import-cache --verbose`.
Problems are reported in MSBuild's format, so a broken texture fails the publish and names the file.

**Formats.** Textures can be PNG, JPG, BMP, GIF or QOI, on every backend, also inside glTF models. The importer compresses
PNG, JPG and BMP; the others ship as they are. JPG suits photos such as ground and bark. It has no transparency, and its
compression damages normal maps, so use PNG for those. A JPG's EXIF rotation is ignored.
**TGA, HDR and PSD files aren't supported:** loading one fails with a message that says so, the editor doesn't offer them
as textures, and the importer warns about TGA (`YI004`). Save them as PNG or JPG.

## The cache

Products live in `<project>/.yeti/import-cache/`, named by a SHA-256 of the source bytes, the asset's settings, the
processor and its version. So:

- editing a texture or its sidecar re-imports it; renaming or moving it doesn't;
- a new encoder version re-imports everything, on purpose;
- the folder can be deleted at any time, shared between machines (a CI cache, a team drive), and is ignored by git.

Writes are atomic, so parallel imports and interrupted builds never leave half a product.

## CPU fallback

Every format is checked against the GPU (`SupportsFormat`) when the texture loads. On native Vulkan and SDL3 the device answers for
itself; on raylib, BC4 and BC5 are core, BC7 needs `GL_ARB_texture_compression_bptc` or GL 4.2, and BC1 needs S3TC.
When a format is missing (old Mesa drivers, macOS's GL 4.1 has no BC7), the loader decodes the blocks to RGBA8 on the
asset worker with a C# port of bcdec, byte for byte the same as the reference decoder. The texture looks the same and
takes 4× (BC7, BC5) or 8× (BC4, BC1) the memory. The log says so once per format:
`This GPU can't sample Bc7 textures: they are decoded on the CPU ...`.

## Streaming

`TextureStreaming` (a client resource) keeps only the mips each texture needs on the GPU, within a memory budget. It is
**off by default**. Turn it on before textures load, and give it a budget or leave that to the quality tier:

```csharp
var streaming = app.Resources.Get<TextureStreaming>();
streaming.Enabled = true;
streaming.BudgetBytes = 256L << 20;   // optional: null follows the quality tier
```

### What streams

| | Native Vulkan | SDL3, raylib |
|---|---|---|
| KTX2 textures with mips | yes | yes |
| PNG and other images loaded with `TextureFilter.Trilinear` | yes | load whole |
| Terrain layers | yes | KTX2 only |
| glTF models' material maps | yes (not images in data URIs) | load whole |
| OBJ textures, fonts, render targets, created textures, anything without mips | load whole | load whole |

- A streamed texture starts with its smallest mips that fit in `StartResidentBytes`, so something always draws.
- Every frame the 3D renderers report the textures they draw: how large each mesh is on screen, and how finely its UVs
  repeat the texture. The streamer reads the missing mips on worker threads, uploads at most `MaxUploadBytesPerFrame`, and
  swaps the texture in under the same handle. On native Vulkan the new mips fade in.
- **When the budget is too small**, every texture in view gives up the same number of mips, so the picture gets evenly
  softer. Mips nothing needs go first. The starting mips always stay, even if they don't fit the budget.
- **A texture no 3D renderer uses** (UI, a sky, your own drawing) is loaded in full where the budget has room after what the 3D renderers want, so it never blurs what is in view. If your own
  renderer draws a texture that Yeti's do too, call `streaming.Report(texture, sizeInPixels)` when you draw it.
- `streaming.Filter = path => !path.Contains("/data/")` loads the files it refuses whole.

**PNG or KTX2?** A KTX2 file's mips are read one by one. A PNG holds a single image, so the whole file is read and
decoded again whenever its texture gains mips: streaming PNGs **saves GPU memory, not disk reads or decoding**, and a KTX2
texture is a quarter of the size to begin with. Ship KTX2 where you can ([the publish step](#the-publish-step)).

### Settings

| `TextureStreaming` | Default | |
|---|---|---|
| `Enabled` | the quality tier's (`false`) | live on native Vulkan; elsewhere it applies to textures loaded later |
| `BudgetBytes` | `null`: the quality tier's | the memory streamed textures may use; a value here wins over the tier |
| `StartResidentBytes` | 64 KB | how much of each texture loads at first and always stays |
| `MaxUploadBytesPerFrame` | 8 MB | mip data uploaded per frame |
| `MaxConcurrentReads` | 4 | textures read and decoded at once |
| `TexelDensity` | 1 | above 1 asks for sharper textures, below 1 for blurrier |
| `EvictAfterSeconds` | 10 s | how long unneeded mips stay while the budget has room |
| `Hysteresis`, `CooldownSeconds` | 1 mip, 1 s | keep textures from thrashing |
| `FadeSeconds` | 0.25 s | how long new mips fade in (native Vulkan) |
| `Synchronous` | `false` | finish every change within its frame |
| `Filter` | none | which files may stream |

**Tiers and players.** `QualityTier.TextureStreaming` (false in every default tier) and `QualityTier.TextureBudgetBytes` (Low
256 MiB, Medium 512 MiB, High 1 GiB, Ultra 2 GiB) apply until the game sets `Enabled` or `BudgetBytes`; the player's
`GraphicsSettings.TextureStreaming` and `TextureBudgetMegabytes` win over both. Without tiers (no `GraphicsSettingsPlugin`)
the budget is `TextureStreaming.DefaultBudgetBytes`, 512 MiB. `EffectiveBudgetBytes` is what is in force. See
[Settings and rebinding](settings-and-rebinding.md).

**Stats.** `streaming.Stats` has the resident, wanted, full and budget bytes, the pending changes and `Bias`, the mips taken
off everything in view. A bias that stays above 0 means the budget is too small for the scene.

**Screenshots and tests.** Files arrive when the disk delivers them, so two runs differ for a moment. Set
`Synchronous = true` for captures: frame N then always shows the same textures. Or wait until `Settled` is true.

**Reflection probes and impostors** draw the scene once and keep the result, so with streaming on they are drawn a second
time when the mips they showed have arrived.

To try streaming on a game without changing it, set `YETI_DEBUG_TEXTURE_STREAMING` to a list of `on`, `off`, a budget in
MiB, `sync` and `log` (stats every second), for example `on,128,log`.

## Anisotropic filtering

A texture seen at a grazing angle (terrain stretching to the horizon, a floor, a road) covers many texels along one
screen axis and few along the other. Plain trilinear filtering picks the mip for the long axis, so the surface turns to
mush a few metres out. Anisotropic filtering takes extra samples along the long axis instead, keeping it sharp.

It is on by default, at **8×** on the High tier (`QualityTier.Anisotropy`: 2 Low, 4 Medium, 8 High, 16 Ultra; 8 with
no tiers), and applies live when the tier or the player's `GraphicsSettings.Anisotropy` changes:

```csharp
app.Resources.Get<RenderQuality>().Anisotropy = 16; // or 1 to turn it off; clamped to 1..16 and to the GPU's limit
```

It applies only where it helps: colour textures that have mipmaps, linear filtering and repeating (or mirrored)
wrapping. That covers terrain layers (always), loaded textures with `TextureFilter.Trilinear`, loaded textures with
mips and `TextureFilter.Bilinear` (KTX2 import products), and imported models' material textures on the native Vulkan
and SDL3 backends. Point-filtered textures, textures without mips, clamped lookups (UI,
fonts, atlases, LUTs, post-processing) and shadow maps are left alone. The same textures take temporal
anti-aliasing's mip bias (`TemporalAntiAliasing.MipBias`) while a camera resolves with it. The native Vulkan and SDL3 backends honour it;
raylib ignores it. Its cost is small on desktop GPUs; lower it on a tier for very weak ones.

### Mipmaps for loaded images and models

A PNG loaded at run time has one level unless you ask for more. **`TextureFilter.Trilinear`** generates
a full mip chain on the GPU as the image loads, and samples it trilinear, so a tiling photo texture stays calm in the
distance and anisotropic filtering and the TAA mip bias reach it. It costs a third more memory. Set it per texture or
for every texture that loads:

```csharp
var textures = app.Resources.Get<Textures>();
textures.DefaultFilter = TextureFilter.Trilinear;           // photo textures for 3D
textures.SetFilter(textures.Load("ui/icons.png"), TextureFilter.Point); // keep exact pixels where you need them
```

`SetFilter(texture, TextureFilter.Trilinear)` on a texture that is already loaded adds the levels to it. A KTX2 import
product brings its own levels, and `Trilinear` blends between them instead of picking the nearest.

**Imported models** (glTF, GLB and OBJ on the native Vulkan and SDL3 backends) get a mip chain and trilinear sampling
for their colour, normal and metal/roughness/occlusion textures, generated at load, with the anisotropy and
the TAA mip bias. A glTF texture whose sampler asks for `NEAREST` magnification keeps one level and point sampling
(pixel-art models). The raylib backend keeps raylib's single level.

## Writing your own processor

Implement `IAssetProcessor`: the extensions it takes, its product extension, a `CacheKey` that changes whenever its
output would, and `Process`, which returns `ProcessResult.Made(bytes)` or `ProcessResult.UseSource(reason)`. Register
it with `pipeline.Add`; a later processor for the same extension wins.

## The KTX2 files

Yeti writes standard [KTX 2.0](https://registry.khronos.org/KTX/specs/2.0/ktxspec.v2.html) files, so any KTX tool can
inspect them, with these choices fixed for the loader:

- 2D textures: one layer, one face, `pixelDepth` 0, `layerCount` 0, no supercompression and no supercompression data.
- `vkFormat` is one of `BC7_UNORM` (145), `BC7_SRGB` (146), `BC5_UNORM` (141), `BC4_UNORM` (139), `BC1_RGBA_UNORM`
  (133), `BC1_RGBA_SRGB` (134), and `typeSize` is 1.
- `levelCount` is the real number of levels, never 0. The level index lists level 0 (full size) first, as the spec
  says; the level **data** is stored **smallest mip first**, each level aligned to 16 bytes for BC7 and BC5 and 8 for
  BC4 and BC1. `uncompressedByteLength` equals `byteLength`. Partial blocks at the edges are padded to whole 4×4
  blocks.
- A basic data format descriptor (KDF 1.3): the format's BC colour model, BT.709 primaries, transfer function sRGB
  for the `_SRGB` formats and linear otherwise, straight alpha.
- Key/values, sorted: `KTXorientation` = `rd`, `KTXwriter`, and `YetiUsage` = `color`, `normal` or `mask`.

Storing small mips first lets the texture streamer read just the start of a file to show a low-resolution version.

## See also

- [Publishing](../PUBLISHING.md), [FBX](fbx.md) and [Large scenes](large-scenes.md).
- API: [TextureStreaming](xref:Yeti.Graphics.TextureStreaming), [QualityTier](xref:Yeti.Graphics.QualityTier), [ImportPipeline](xref:Yeti.Import.ImportPipeline), [ImportCache](xref:Yeti.Import.ImportCache), [ImportSettings](xref:Yeti.Import.ImportSettings), [IAssetProcessor](xref:Yeti.Import.IAssetProcessor), [TextureProcessor](xref:Yeti.Import.TextureProcessor), [TextureProcessorOptions](xref:Yeti.Import.TextureProcessorOptions), [TextureCompression](xref:Yeti.Import.TextureCompression), [ITextureDecoder](xref:Yeti.Import.ITextureDecoder).
