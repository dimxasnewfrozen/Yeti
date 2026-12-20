# Textures and import

Source assets (PNG textures, FBX models) are what you edit; **import products** are what a game ships: textures
block-compressed into KTX2 files, FBX models converted to glTF binary. `Yeti.Import` makes products at build time and
caches them, so the work is done once per change, never on the player's machine (D-075).

> **Status (M21):** the pipeline, the texture processor, the KTX2 writer and the cache are in `Yeti.Import`. The publish
> step that runs them for you (`YetiImportAssets` in `Yeti.Build`), the loader that reads KTX2 at run time, and
> `AssetConfig.UseImportProducts` for Debug runs are landing in the same milestone. Until then you can drive the pipeline
> from your own build tool, as below.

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
The processor reads PNG itself; pass `TextureProcessorOptions.Decoder` to import JPEG, TGA or BMP too. Without a
decoder those files ship as they are.

A product's name is its source's plus the product extension: `rock.png` becomes `rock.png.ktx2`. Scenes keep naming
`textures/rock.png`; the published redirect manifest points that key at the product.

## The cache

Products live in `<project>/.yeti/import-cache/`, named by a SHA-256 of the source bytes, the asset's settings, the
processor and its version. So:

- editing a texture or its sidecar re-imports it; renaming or moving it doesn't;
- a new encoder version re-imports everything, on purpose;
- the folder can be deleted at any time, shared between machines (a CI cache, a team drive), and is ignored by git.

Writes are atomic, so parallel imports and interrupted builds never leave half a product.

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

- API: [ImportPipeline](xref:Yeti.Import.ImportPipeline), [ImportCache](xref:Yeti.Import.ImportCache), [ImportSettings](xref:Yeti.Import.ImportSettings), [IAssetProcessor](xref:Yeti.Import.IAssetProcessor), [TextureProcessor](xref:Yeti.Import.TextureProcessor), [TextureProcessorOptions](xref:Yeti.Import.TextureProcessorOptions), [TextureCompression](xref:Yeti.Import.TextureCompression), [ITextureDecoder](xref:Yeti.Import.ITextureDecoder).
