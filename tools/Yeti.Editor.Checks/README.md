# Yeti.Editor.Checks

The editor's self-checks, kept out of the shipped `Yeti.Editor` package. It lives in `tools/` (not `tests/`) because the samples reference it, and it is never packed (`IsPackable` is false). They assert what they log, and `tests/Yeti.Editor.Tests` runs them (see Automated runs).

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
dotnet run -- --editor-m17test       # 3D: Animation Graph panel on the animated character (edit/undo, live state, bone tree), then
                                     #   Bake + Use this navmesh; editor-m17-graph.png and editor-m17-navmesh.png
dotnet run -- --editor-m25test       # 3D: the scene's look (create, apply, Play/Stop, undo), several lights in the inspector;
                                     #   editor-m25-lighting.png, editor-m25-fields.png and editor-m25-mixed.png
dotnet run -- --editor-prefabtest    # 3D: overrides on a linked prefab instance, a material file (create, drop, edit, uses);
                                     #   editor-prefab-part.png, editor-prefab-instance.png and editor-prefab-material.png
```

Each run ends by itself. Every assertion logs a line `<Check> check <what>: PASS` (or `FAIL`, with what it saw), and the
last line is `<Check> done: PASS (0 failed)` or `... FAIL (n failed)`, with `<Check>` one of `Playtest`, `Undotest`,
`Leveltest`, `M8test`, `M17test`, `M25test`, `Prefabtest` or `Reftest`. **A failure sets the exit code to 1.** A check that hasn't finished after
`--editor-check-timeout <seconds>` (default 120) fails too. Steps a sample can't exercise are logged as `skipped` and
don't fail: Platformer has no 3D pick or physics body at its menu, Sandbox3D has no UI button, so the automated runs use both.

What each one asserts:
- **playtest:** after Stop, edit mode is back, and the entity count, the selection's position and the pause state match the ones before Play.
- **undotest:** the five-step drag is one undo step; undo, redo, delete and undo of the delete each leave the entity where expected; undoing the move applies to the restored entity.
- **leveltest:** placement is one undo step; three entities get selected; the drag is one undo step, moves all of them by the same grid-snapped delta; align is one undo step and aligning again moves nothing; copy/paste, undo and redo change the entity count as expected; plain text isn't pasted.
- **m8test:** scene settings create/undo/redo; the UI handle resize (one undo step, min corner kept), Shift-resize keeps the aspect, two undos restore it; the triangle pick finds the box and its surface point; a raycast right after Stop hits the restored body.
- **m17test:** the character's graph opens in the Animation Graph panel and runs (`TryGetLayerState`); an edit is one undo step that doesn't mark the scene unsaved, and undoes and redoes; the mask bone tree covers the skeleton; `PlayState` works; every inspector draws. With navigation: Bake writes `<scene>.navmesh`, Use this navmesh loads it, and the view draws triangles. Skipped without an `Animator` (Platformer).
- **m25test:** a scene look created in the editor applies to the renderer, a change made while playing is gone after Stop, and undoing its creation gives the renderer its own values back; pasting a component onto several objects is one undo step.
- **prefabtest:** edits of a part of a linked prefab are listed on the instance; one goes into the prefab file, the rest reverts and undo brings it back, and the selection follows the reload; an edit of a material file reaches its user.
- **reftest:** references between roots across paste, multi-delete and duplicate, the default camera across delete and undo, and pasted scene settings stripped.

## Automated runs

`tests/Yeti.Editor.Tests` (`EditorCheckTests`) starts the Debug build of `Platformer.Client` and `Sandbox3D.Client`
with each flag, from the sample's folder, and asserts exit code 0 and the `done: PASS` line; on a timeout it kills the
process tree. They open a window, so they only run when `YETI_GUI_TESTS=1` (CI sets it in its `editor` job, under
`xvfb-run` with Mesa's software OpenGL); otherwise they are skipped.
