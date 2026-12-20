# Snapshots

`raylib-imports.txt` is what raylib itself produces for the default font, the `GenMesh*` primitives and `LoadModel` on
the sample models (M20 I1, D-074). The SDL3 importer tests (`Yeti.Backend.Sdl3.Tests`, CPU only, run on CI) compare the
C# ports against it.

**Refreshing it** needs raylib's GL context, so the writer is a GUI test in `Yeti.Backend.Raylib.Tests`
(`RaylibImportSnapshotTests`). It is skipped unless `YETI_GUI_TESTS=1`, so `YETI_UPDATE_SNAPSHOTS=1` alone does
nothing for this file. Run both, on a machine with a display and OpenGL 3.3:

```sh
YETI_GUI_TESTS=1 YETI_UPDATE_SNAPSHOTS=1 dotnet test --project tests/Yeti.Backend.Raylib.Tests --filter "FullyQualifiedName~RaylibImportSnapshotTests"
```

Then review the diff: a change means raylib (or Raylib-cs) changed, and the C# ports in `Yeti.Backend` and the SDL3
importers must follow it.

The command-stream snapshots in `tests/Yeti.Client.Tests/Snapshots` are different: they need no window and refresh with
`YETI_UPDATE_SNAPSHOTS=1` alone.
