# Game UI

Yeti's game UI is **retained and built on entities**: a `UiCanvas` entity is the root, and its children are UI elements with a `UiRect` and widget components. Because it's plain data, UI saves in scenes and is edited in the editor. `ClientPlugin` adds it (`ClientFeatures.UI`), so there is nothing to install.

This guide covers the basics, then **world-space UI** (nameplates and health bars), **floating text** (damage numbers), **rich text** (inline colors, icons and links), **slot grids** (inventories with drag and drop) and **tooltips**. Localized text has its own guide: [Localization](localization.md). For ready-made menus, see [Menus and saved games](menus.md).

The Sandbox3D sample shows all of it: run it with `--ui-demo` (`--locale de` starts in German).

## The basics

```csharp
using System.Numerics;
using Yeti;
using Yeti.UI;

var canvas = world.CreateEntity(new UiCanvas());                       // 1280x720 reference, scales with the window
var play = world.CreateEntity(UiRect.Center(new Vector2(240, 56)), new UiButton(), new UiText("Play", 28));
canvas.AddChild(play);

// In an Update system:
if (app.Resources.Get<UiEvents>().WasClicked(play)) { /* start the game */ }
```

In YetiEditor, **Create > UI** has these ready to place, a health bar, item slots, and whole [menus](menus.md). The canvases fill the part of the view that no panel covers. A canvas with the tag `UiHidden` shows while it, or something on it, is selected.

**The font.** Put a font file called `default-font.ttf` into your assets, and all text without a font of its own uses it (`WindowConfig.DefaultFont`, or `Fonts.Default` in code). Without one it is a small built-in pixel font.

| Piece | What it does |
|---|---|
| `UiCanvas` | A root: reference resolution, scale mode (**Fit** always shows all of it), `SortOrder` between canvases |
| `UiRect` | Anchors, offsets and pivot relative to the parent (presets: `Center`, `Stretch`, `TopLeft`, ...) |
| `UiStack`, `UiLayoutElement` | Lay children out in a row or column |
| `UiPanel`, `UiImage`, `UiText` | A color or 9-sliced texture, an image, text (`SizeToText` sizes the element to it) |
| `UiButton`, `UiToggle`, `UiSlider`, `UiTextField` | Widgets; `UiEvents` reports clicks, value changes and submits |
| `UiSlotGrid` | An N×M grid of slots with drag and drop (below) |
| `UiWorldAnchor` | Pins an element to a world position (below) |
| `UiTooltip` | A delayed tooltip on a widget |

Keys, gamepads and the mouse all work. Focus moves with `ui.navigate` (arrows, WASD, the left stick and the d-pad), `ui.submit` (Enter, Space, gamepad A) activates and `ui.cancel` (Escape, gamepad B) is reported as `UiEvents.Cancel`. Rebind them through `InputActions`.

## World-space UI: nameplates and health bars

Put a `UiWorldAnchor` on an element under a canvas, and it follows an entity (or a world point) on screen. Its `UiRect` is resolved against a zero-size rectangle at the projected point, so `UiRect.BottomCenter(Vector2.Zero, size)` stands the element on the point:

```csharp
var plates = world.CreateEntity(new UiCanvas());
var plate = world.CreateEntity(
    UiRect.BottomCenter(Vector2.Zero, new Vector2(120, 34)),
    new UiWorldAnchor(enemy, worldOffset: new Vector3(0, 2.1f, 0))
    {
        ReferenceDistance = 14, MinScale = 0.45f, MaxScale = 1.2f, // full size at 14 m, smaller further away
        FadeStart = 35, FadeEnd = 55,                               // fade out, then hide
    });
var name = world.CreateEntity(UiRect.StretchHorizontal(20), new UiText("Goblin", 18));
var back = world.CreateEntity(UiRect.StretchHorizontal(10, 22), new UiPanel(new Color(20, 20, 24, 220)));
var fill = world.CreateEntity(UiRect.Stretch(new Vector4(1)), new UiPanel(new Color(90, 220, 110)));
back.AddChild(fill);
plate.AddChild(name);
plate.AddChild(back);
plates.AddChild(plate);

// When the enemy takes damage, shrink the bar:
fill.Get<UiRect>().AnchorMax.X = health / maxHealth;
```

- **Camera.** Elements project through `UiWorldAnchor.Camera`, or the main camera: the main 3D camera when there is one, else the main 2D camera. Distance options measure from a 3D camera.
- **Depth.** Anchored siblings draw far to near (after their non-anchored siblings), so nearer plates cover farther ones.
- **Behind the camera and off-screen.** With `Edge = UiEdgeMode.Hide` (the default) an element hides behind the camera, and once its point is `UiWorldSpace.CullMargin` pixels (128) outside the screen. With `UiEdgeMode.Clamp` it stays on the screen edge, `EdgeMargin` pixels inside, on the side of the point: an off-screen indicator. Children with `UiAnchorPart(UiAnchorShow.OnScreen)` or `(UiAnchorShow.OffScreen)` show in only one of the two states.
- **Occlusion.** `Yeti.Client` doesn't reference physics, so hiding plates behind walls is a hook the game wires. Set `TestOcclusion` on the anchors that need it:

```csharp
var worldUi = app.Resources.Get<UiWorldSpace>();
worldUi.Occlusion = (from, to, target) =>
    physics.Raycast(from, to - from, Vector3.Distance(from, to) - 0.2f, out var hit) && hit.Entity != target;
worldUi.OcclusionInterval = 4; // test each anchor every 4th frame (staggered), keep the last answer in between
worldUi.OccludedAlpha = 0.3f;  // draw occluded plates faintly instead of hiding them
```

Each frame's result is in `UiWorldAnchorState` (visible, behind, clamped, occluded, distance, screen position, the direction toward the point): read it to rotate an arrow, for example. Layout is allocation-free, and 500 anchored plates with bars lay out without allocating.

## Floating text: damage numbers

`FloatingText` is a pooled resource of rising, fading text over world positions. It is a mechanism: the game decides when to show a number and in which style.

```csharp
var floating = app.Resources.Get<FloatingText>();
var damage = new FloatingTextStyle { Color = new Color(255, 230, 120), Size = 26 };
var critical = new FloatingTextStyle { Color = new Color(255, 80, 60), Size = 40, PopScale = 1.8f, Duration = 1.2f };
var heal = new FloatingTextStyle { Color = new Color(90, 230, 110), Prefix = "+" };

floating.Spawn(hitPoint, 17, damage);       // numbers format into the entry's own buffer: no allocation
floating.Spawn(hitPoint, 42, critical);
floating.Spawn(hitPoint, "Blocked!", damage);
floating.CanvasOrder = 1;                   // draw over canvases ordered below 1 (nameplates), under the rest
```

The pool holds `Capacity` entries (256); when it is full the oldest is reused. A style sets the font, size, color, drop shadow, duration, velocity, gravity, random spread, fade-out, a "pop" scale and an optional camera. Entries age on scaled time (`UseUnscaledTime` to change).

## Rich text

Set `UiText.Markup` (or `Text2D.Markup`), or draw with `Draw.Screen.RichText(...)`, and the text may contain tags:

| Tag | Effect |
|---|---|
| `<b>…</b>` | Bold: the font's bold variant, else faux bold |
| `<i>…</i>` | Italic: the italic variant, else faux italic (a skew) |
| `<color=#RGB>`, `#RRGGBB`, `#RRGGBBAA` or a name, then `</color>` | Color. Names: the `Color` presets (`red`, `gold`, `skyblue`, ...) and `RichText.SetColor` |
| `<size=N>` or `<size=N%>`, then `</size>` | Size in the text's own units (layout units in UI), or a percentage |
| `<icon=name>` | An inline icon from the registry, as tall as the text |
| `<link=id>…</link>` | A link; in UI text a click reports `UiEvents.LinkClicked` |
| `<<` | A literal `<` |

```csharp
var rich = app.Resources.Get<RichText>();
rich.SetIcon("gold", coinTexture);                                   // the whole texture
rich.SetIconGrid(iconAtlas, new Vector2(32, 32), columns: 8, "sword", "shield", "potion");
rich.SetFontVariants(regular, bold: boldFont, italic: italicFont);   // otherwise bold and italic are faked
rich.SetColor("rare", new Color(80, 140, 255));

var label = world.CreateEntity(UiRect.TopLeft(new Vector2(20, 20), new Vector2(400, 60)),
    new UiText("<b>Sword</b> of <color=rare>Embers</color>\nWorth 40 <icon=gold>  <link=shop>Buy</link>", 20)
    {
        Markup = true, Wrap = true, Align = TextAlign.TopLeft,
    });

// In an Update system:
foreach (var click in app.Resources.Get<UiEvents>().LinkClicked)
    if (click.Id == "shop") { /* open the shop */ }

var safe = RichText.Escape(playerName); // show text you don't control literally
```

A `<` that doesn't start a known, well-formed tag draws as written, but escape anything a player typed. A closing tag closes the most recent open tag of its kind (and anything opened after it). Lines wrap at spaces, `SizeToText` measures the markup as drawn, and a bigger item makes its line taller. Parsing works on the string directly and allocates nothing.

## Slot grids: inventories with drag and drop

A `UiSlotGrid` draws N×M slots. What each slot shows comes from the game through an `IUiSlotSource`; the ready-made `UiSlotGridData` is an array of `UiSlotContent` (icon, count, tooltip):

```csharp
var bagGrid = new UiSlotGrid(columns: 6, rows: 4, slotSize: 56, spacing: 6);
var bag = world.CreateEntity(UiRect.TopRight(new Vector2(-20, 80), bagGrid.Size), bagGrid);
canvas.AddChild(bag);

var bagData = new UiSlotGridData(bagGrid.SlotCount);
bagData.Set(0, new UiSlotContent(swordIcon, count: 1, tooltip: "<b>Iron sword</b>\nDamage <color=gold>12</color>"));
bagData.Set(1, new UiSlotContent(potionIcon, count: 7));
var grids = app.Resources.Get<UiSlotGrids>();
grids.SetSource(bag, bagData);
```

The grid reports; **the game decides what moves**. Read `UiSlotGrids.Events` in `Update`:

```csharp
foreach (var e in grids.Events)
{
    switch (e.Kind)
    {
        case UiSlotEventKind.Drop when e.TargetGrid == bag && e.Grid == bag:
            bagData.Swap(e.Slot, e.TargetSlot);   // or merge stacks, refuse, equip...
            break;
        case UiSlotEventKind.Drop when e.TargetGrid == default:
            /* dropped outside every grid: throw it on the ground? */
            break;
        case UiSlotEventKind.Clicked when e.Button == 1:
            /* right click: use the item */
            break;
    }
}
```

| Event | When |
|---|---|
| `DragStart` | A filled slot was dragged past `DragThreshold` (6 px), or picked up with `ui.submit` |
| `Drop` | Released over a slot (any grid; `TargetSlot` is where the item's top-left cell lands), or outside every grid (null `TargetGrid`, slot -1), or placed with `ui.submit` |
| `Cancel` | `ui.cancel`, the right mouse button while dragging, the source grid went away, or `CancelDrag()` |
| `Clicked` | A click without dragging (`Button` 0, or 1 for a right click), or `ui.submit` on an empty slot |

- **Gamepad and keys.** A grid takes focus like a widget. `ui.navigate` moves the selected slot and leaves the grid at its edges, into the nearest widget or grid (entering on its nearest slot); `ui.submit` picks up and places; `ui.cancel` cancels a carry instead of reporting `UiEvents.Cancel`.
- **Validity.** `IUiSlotSource.CanDrop` (or `UiSlotGridData.DropRule`) only colors the target slot green or red while dragging. Whether the drop does anything is up to your `Drop` handler.
- **Multi-cell items.** Set `UiSlotGrid.MultiCell` and give an item `Width`/`Height`: it is stored at its top-left slot and covers the cells to its right and below. Hovering any of them hovers the item, and navigation skips over it. Checking that a big item fits is game logic.
- **Looks.** Slot, hover, target and invalid colors, an optional 9-sliced slot texture, the count font and size, and the icon padding are fields of `UiSlotGrid`.

## Tooltips

Hovering a slot with a `Tooltip`, or a widget with a `UiTooltip`, shows the text after `UiTheme.TooltipDelay` (0.4 s). While navigating with keys or a gamepad, the focused widget's (or selected slot's) tooltip shows beside it. Tooltip text may use markup; its colors, size and wrap width are on `UiTheme`.

## Settings screens

A settings screen is ordinary UI. `SettingsMenuPlugin` binds one you lay out: it finds elements by `Name` (`graphics.mode`, `audio.Music`, `bindings.list`, `apply`, ...) and connects them to the graphics, audio and input settings, so the look stays yours. `SettingsMenuLayout.Create` gives a plain starting layout. See [Settings and rebinding](settings-and-rebinding.md#the-settings-menu).

## Limits

- Text is drawn left to right, one glyph per codepoint: right-to-left scripts and shaping are out of scope (see [Localization](localization.md)).
- Links are clicked with the pointer; for gamepad players, put actions on buttons.
- World-space elements are 2D overlays: they don't tilt with the world or get hidden by depth, only by the occlusion hook.

## See also

- How-to: [menus](how-to/menus.md) and [an item counter in the HUD](how-to/pick-up-items.md).
- [Localization](localization.md) and [Settings and rebinding](settings-and-rebinding.md).
- API: [UiCanvas](xref:Yeti.UI.UiCanvas), [UiRect](xref:Yeti.UI.UiRect), [UiEvents](xref:Yeti.UI.UiEvents), [UiTheme](xref:Yeti.UI.UiTheme).
