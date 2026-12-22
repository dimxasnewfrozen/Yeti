# FBX

Yeti loads glTF natively. FBX files are **converted to glTF binary at import time**: `hero.fbx` becomes
`hero.fbx.glb`, which the same glTF importer loads on every backend. A published game ships glTF only, with no FBX code
and no native library, unless it opts into runtime FBX.

The converter is [ufbx](https://github.com/ufbx/ufbx) v0.23.2 (MIT or Unlicense), vendored in `native/ufbx`, behind
Yeti's own small C wrapper and built from source by Yeti's CI.

## Importing FBX

Add the FBX processor to the [import pipeline](textures-and-import.md):

```csharp
using Yeti.Import;
using Yeti.Import.Fbx;

var pipeline = new ImportPipeline(ImportCache.ForProject(projectDir))
    .Add(new TextureProcessor())
    .Add(new FbxProcessor());

var result = pipeline.Import("assets/models/hero.fbx");   // result.ProductPath: the cached .glb
```

Reference `Yeti.Import.Fbx` with `PrivateAssets="all"`, like `Yeti.Import`. Or convert directly:
`FbxConverter.ConvertToGlb(bytes, settings, options, warnings)`.

## What converts

| FBX | glTF |
|---|---|
| Axes and units | right-handed, Y up, metres; pivots and geometry transforms are baked into the geometry |
| Meshes | triangulated, one primitive per material, identical corners welded; positions, normals, UV0/UV1, colours, tangents |
| Skinning | the 4 strongest weights per vertex, renormalized (Yeti's GPU skinning limit); inverse bind matrices from the skin clusters |
| Animation stacks | one glTF animation each, sampled at the frame rate, linear; channels that never leave the rest pose are dropped |
| Lambert, Phong and PBR materials | metallic-roughness: base colour, metallic, roughness, emissive, normal map, alpha mode |
| Textures | external files by relative path (absolute paths and `..` are reduced to the file name, with a warning); embedded PNG or JPEG are copied into the GLB (Yeti can't decode JPEG: use PNG) |
| Blend shapes | dropped with a warning (Yeti has no morph targets yet) |
| Cameras, lights | ignored |

The frame rate is the sidecar's `frameRate`, else the file's own, else 30. A sidecar `scale` wraps the scene in one
extra node, `FbxImportScale`:

```json
{ "frameRate": 60, "scale": 0.01 }
```

UVs are flipped to glTF's top-left origin, so textures map the same as in your DCC tool.

## Untrusted files

FBX files can come from anywhere (a mod, a store asset), so the converter treats them as hostile:

- ufbx reads from memory only: no external file is ever opened, and only FBX is accepted (no OBJ sniffing).
- Every ufbx allocator has a memory and allocation limit, and the node hierarchy a depth limit.
- The wrapper checks every index against its list, and every size for overflow, before using it; NaNs and infinities
  become safe values.
- `FbxImportOptions` caps the file size (256 MB), nodes (65,536), triangle corners (24 million) and keys per animation
  channel (1 million). A file over a limit fails with `InvalidDataException` naming the limit.
- Names and texture paths are bounded, and texture URIs can't leave the model's folder.

A bad file fails its own import (or its own load at run time) with a readable message; it never crashes the process.

## Runtime FBX (opt-in)

For games that load FBX at run time (mods, user content), wrap the asset file provider:

```csharp
new AppConfig { Assets = new AssetConfig { Files = new FbxRuntimeFiles(DiskFileProvider.Instance) } };
var hero = models.Load("mods/hero.fbx.glb");   // converted from mods/hero.fbx on first read
```

`FbxRuntimeFiles` serves `<name>.fbx.glb` by converting `<name>.fbx`, caches the result in memory, and reports the
`.glb` as changed when the FBX changes, so hot reload works. Only such a game references `Yeti.Import.Fbx` normally (not
`PrivateAssets="all"`), and so ships the converter and its native library, `yeti_fbx` (ufbx and Yeti's wrapper, both
MIT).

## Platforms and the native library

`yeti_fbx` is built for win-x64 (MSVC) and linux-x64 (gcc on Ubuntu 22.04) by `native/ufbx/build.ps1` and `build.sh`,
locally or by CI (`build-natives.yml`). macOS builds with `build.sh` but isn't built by CI yet. The binaries aren't
committed yet (`src/Yeti.Import.Fbx/NATIVE-VERSIONS.md`): on a machine without them, `FbxConverter.IsAvailable` is false
and building them takes one command if a C compiler is installed.

## See also

- [Import a model with animations](how-to/animated-model.md), [Animation](animation.md) and [Textures and import](textures-and-import.md).
- API: [FbxProcessor](xref:Yeti.Import.Fbx.FbxProcessor), [FbxConverter](xref:Yeti.Import.Fbx.FbxConverter), [FbxImportOptions](xref:Yeti.Import.Fbx.FbxImportOptions), [FbxRuntimeFiles](xref:Yeti.Import.Fbx.FbxRuntimeFiles).
