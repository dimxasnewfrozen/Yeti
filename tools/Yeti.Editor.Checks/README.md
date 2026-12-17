# Yeti.Editor.Checks

The editor's self-checks, kept out of the shipped `Yeti.Editor` package. It lives in `tools/` (not `tests/`) because the samples reference it, and it is never packed (`IsPackable` is false). Until M11 they were hidden `--editor-*` flags inside the engine. M14 will turn them into automated tests.

Each check starts the editor in edit mode, drives the editor's tools from an `EditorExtensions.AddUpdate` hook (one step per frame), logs what happened, and exits. The checks call the editor's internal tools (gizmo, placement, clipboard, undo stack) directly, so this project is listed in `Yeti.Editor`'s `InternalsVisibleTo`.

## How it is wired

Debug builds of `Sandbox3D.Client` (3D) and `Platformer.Client` (2D) reference this project and add `EditorChecksPlugin` after `EditorPlugin`. The plugin does nothing unless it sees a check flag. Release builds don't reference it.

## Running

Run these from the sample's folder, so its `assets/` resolve and screenshots land there:

```sh
cd samples/Sandbox3D.Client          # or samples/Platformer.Client
dotnet run -- --editor-playtest 2    # Play, wait 2 s, Stop: logs entity counts and the selected entity before/after
dotnet run -- --editor-undotest      # merged 5-step move, undo, redo, delete + undo, undo of the move on the restored entity
dotnet run -- --editor-leveltest     # place a prefab, select 3, snapped move, align X min, copy/paste/undo/redo; editor-leveltest.png
dotnet run -- --editor-m8test        # scene settings create/undo, UI resize/undo, triangle picking (3D), physics right after Stop;
                                     #   editor-m8-ui.png and editor-m8-settings.png
dotnet run -- --editor-reftest       # references between roots across paste, multi-delete, duplicate; DefaultCamera undo. Logs PASS/FAIL
```

Each run ends by itself. Read the log lines prefixed `Playtest`, `Undotest`, `Leveltest`, `M8test` or `Reftest`:

- **reftest** prints `PASS` or `FAIL` for every step and a final `Reftest done: PASS (0 failed)`.
- **The others** log values to compare by eye: positions after undo match the ones before the edit, entity counts return to their earlier values, and the pick reports `the box: OK`.
