# Forest, built in the editor

The files of the guide [Build Forest, step by step](../../../docs/guides/build-forest/index.md). It rebuilds the Forest sample next to
this folder in YetiEditor, chapter by chapter. Whether it replaces the old one is still to be decided.

| Folder | What |
|---|---|
| `starter-assets/` | The art to import in chapter 1, and in `camp/`, `enemies/`, `quest/` and `menus/` what chapters 3 to 6 add. CC0, and one font under the OFL: see its `LICENSE.txt` |
| `chapter-1/` to `chapter-7/` | The finished state of each chapter: open the folder in YetiEditor, or `dotnet run --project chapter-2/Forest.Client` |
| `tools/make-assets.cs` | Makes the fir, the rock, the hut, the campfire, the log, the gear, the item pictures, the pickup sound and the height map: `dotnet run tools/make-assets.cs starter-assets` |

The chapter projects use the engine source of this repository (`YetiSource` in their `Directory.Build.props`). They aren't part of
`Yeti.slnx`; `tools/check-guide-projects.ps1` builds and loads each of them, and CI runs it.
