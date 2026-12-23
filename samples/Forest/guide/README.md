# Forest, built in the editor

The files of the guide [Build Forest, step by step](../../../docs/guides/build-forest/index.md). It rebuilds the Forest sample next to
this folder in YetiEditor, chapter by chapter. When its last chapter is done, this Forest replaces the old one.

| Folder | What |
|---|---|
| `starter-assets/` | The art to import in chapter 1, and in `camp/` and `enemies/` what chapters 3 and 4 add. Everything is CC0: see its `LICENSE.txt` |
| `chapter-1/` to `chapter-4/` | The finished state of each chapter: open the folder in YetiEditor, or `dotnet run --project chapter-2/Forest.Client` |
| `tools/make-assets.cs` | Makes the fir, the rock, the hut, the campfire, the log and the height map: `dotnet run tools/make-assets.cs starter-assets` |

The chapter projects use the engine source of this repository (`YetiSource` in their `Directory.Build.props`). They aren't part of
`Yeti.slnx`; `tools/check-guide-projects.ps1` builds and loads each of them, and CI runs it.
