using System.Numerics;
using Yeti.Graphics;

namespace Yeti.UI;

/// <summary>
/// A grid of N×M slots (an inventory, a hotbar, a stash) drawn over the element's rectangle from its top-left corner.
/// What each slot shows comes from the game through an <see cref="IUiSlotSource"/> bound with
/// <see cref="UiSlotGrids.SetSource"/>; the grid never stores or moves items itself.
/// </summary>
/// <remarks>
/// <para><b>Mouse:</b> hovering shows the slot's tooltip; a click reports <see cref="UiSlotEventKind.Clicked"/>
/// (right click: button 1); dragging a filled slot past <see cref="UiSlotGrids.DragThreshold"/> reports
/// <see cref="UiSlotEventKind.DragStart"/>, and releasing it reports <see cref="UiSlotEventKind.Drop"/> on the slot under
/// the pointer (any grid), or with a null target grid outside every grid.</para>
/// <para><b>Gamepad and keys</b> (the UI actions): the grid takes focus like a widget; <c>ui.navigate</c> moves the
/// selected slot and leaves the grid at its edges, <c>ui.submit</c> picks up a filled slot (DragStart) and places it on
/// the selected slot, possibly in another grid (Drop), and <c>ui.cancel</c> reports <see cref="UiSlotEventKind.Cancel"/>.</para>
/// <para>The game decides what is valid and what moves: on <see cref="UiSlotEventKind.Drop"/> it updates its data (or
/// not). <see cref="IUiSlotSource.CanDrop"/> only colors the target slot while dragging.</para>
/// <para>Use the constructor; <c>default(UiSlotGrid)</c> has no slots.</para>
/// </remarks>
public struct UiSlotGrid : IComponent
{
    /// <summary>Slots per row.</summary>
    public int Columns;

    /// <summary>Rows of slots.</summary>
    public int Rows;

    /// <summary>The size of one slot, in layout units.</summary>
    public Vector2 SlotSize;

    /// <summary>The gap between slots, in layout units.</summary>
    public float Spacing;

    /// <summary>A slot's background color (or the tint of <see cref="SlotTexture"/>).</summary>
    public Color SlotColor;

    /// <summary>The background of the hovered or selected slot.</summary>
    public Color HoverColor;

    /// <summary>The background of the slot a dragged item would land on, when the source allows it.</summary>
    public Color TargetColor;

    /// <summary>The background of the slot a dragged item would land on, when <see cref="IUiSlotSource.CanDrop"/> refuses.</summary>
    public Color InvalidColor;

    /// <summary>An optional slot background texture, 9-sliced by <see cref="NineSlice"/> like <see cref="UiPanel"/>.</summary>
    public Texture SlotTexture;

    /// <summary>9-slice borders of <see cref="SlotTexture"/> in texture pixels (left, top, right, bottom).</summary>
    public Vector4 NineSlice;

    /// <summary>The font of the count text.</summary>
    public Font Font;

    /// <summary>The count text's size in layout units; it sits in the slot's bottom-right corner.</summary>
    public float CountSize;

    /// <summary>The count text's color.</summary>
    public Color CountColor;

    /// <summary>Inner padding of the icon inside its slot, in layout units.</summary>
    public float IconPadding;

    /// <summary>Whether filled slots can be dragged (and picked up with a gamepad).</summary>
    public bool DragEnabled;

    /// <summary>
    /// Honor <see cref="UiSlotContent.Width"/>/<see cref="UiSlotContent.Height"/>: an item stored at its top-left slot
    /// covers that many cells. Off by default (every item is one cell).
    /// </summary>
    public bool MultiCell;

    /// <summary>Creates a grid with the default dark theme colors and dragging on.</summary>
    public UiSlotGrid(int columns, int rows, float slotSize = 64f, float spacing = 4f)
    {
        Columns = columns;
        Rows = rows;
        SlotSize = new Vector2(slotSize);
        Spacing = spacing;
        SlotColor = new Color(30, 33, 42, 230);
        HoverColor = new Color(62, 70, 90, 240);
        TargetColor = new Color(60, 120, 70, 240);
        InvalidColor = new Color(130, 50, 50, 240);
        CountSize = 18f;
        CountColor = Color.OffWhite;
        IconPadding = 4f;
        DragEnabled = true;
    }

    /// <summary>The number of slots, <see cref="Columns"/> × <see cref="Rows"/>.</summary>
    public readonly int SlotCount => Math.Max(0, Columns) * Math.Max(0, Rows);

    /// <summary>The layout size that fits every slot exactly: use it for the element's <see cref="UiRect"/>.</summary>
    public readonly Vector2 Size => new(
        Math.Max(0, Columns) * SlotSize.X + Math.Max(0, Columns - 1) * Spacing,
        Math.Max(0, Rows) * SlotSize.Y + Math.Max(0, Rows - 1) * Spacing);
}

/// <summary>What a slot shows: an icon, a count and a tooltip. Use the constructor (it sets a white tint and a 1×1 size).</summary>
public struct UiSlotContent
{
    /// <summary>The icon texture.</summary>
    public Texture Icon;

    /// <summary>The part of <see cref="Icon"/> to draw, in texture pixels; empty draws all of it.</summary>
    public Rect Source;

    /// <summary>The icon's tint.</summary>
    public Color Tint;

    /// <summary>The stack count, drawn in the corner when it is above 1 (or <see cref="ShowCount"/> is set).</summary>
    public int Count;

    /// <summary>Draw <see cref="Count"/> even when it is 0 or 1.</summary>
    public bool ShowCount;

    /// <summary>Tooltip text, with inline markup (see <see cref="RichText"/>); null shows none.</summary>
    public string? Tooltip;

    /// <summary>Cells covered to the right, with <see cref="UiSlotGrid.MultiCell"/> (1 or more).</summary>
    public int Width;

    /// <summary>Cells covered downward, with <see cref="UiSlotGrid.MultiCell"/> (1 or more).</summary>
    public int Height;

    /// <summary>Creates content with an icon, a count and an optional tooltip.</summary>
    public UiSlotContent(Texture icon, int count = 0, string? tooltip = null)
    {
        Icon = icon;
        Count = count;
        Tooltip = tooltip;
        Tint = Color.White;
        Width = Height = 1;
    }
}

/// <summary>Supplies slot contents to a <see cref="UiSlotGrid"/>; the game implements it over its own inventory data.</summary>
/// <remarks>Called while laying out, interacting and drawing (a few times per slot per frame): keep it cheap and allocation-free.</remarks>
public interface IUiSlotSource
{
    /// <summary>The content of <paramref name="slot"/> of <paramref name="grid"/>; false for an empty slot.</summary>
    bool TryGetSlot(Entity grid, int slot, out UiSlotContent content);

    /// <summary>
    /// Whether dropping the item from <paramref name="fromGrid"/>/<paramref name="fromSlot"/> onto
    /// <paramref name="toGrid"/>/<paramref name="toSlot"/> would be accepted: only colors the target while dragging. The
    /// default accepts everything.
    /// </summary>
    bool CanDrop(Entity fromGrid, int fromSlot, Entity toGrid, int toSlot) => true;
}

/// <summary>
/// A ready-made <see cref="IUiSlotSource"/>: an array of slot contents the game fills. Moving items is still the game's
/// call (<see cref="Swap(int, int)"/> on <see cref="UiSlotEventKind.Drop"/>, for example).
/// </summary>
public sealed class UiSlotGridData : IUiSlotSource
{
    private readonly UiSlotContent[] _slots;
    private readonly bool[] _filled;

    /// <summary>Creates <paramref name="slotCount"/> empty slots.</summary>
    public UiSlotGridData(int slotCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slotCount);
        _slots = new UiSlotContent[slotCount];
        _filled = new bool[slotCount];
    }

    /// <summary>The number of slots.</summary>
    public int SlotCount => _slots.Length;

    /// <summary>
    /// Optional drop rule used for highlighting (<see cref="IUiSlotSource.CanDrop"/>); null accepts everything. Set it
    /// once, not per frame.
    /// </summary>
    public Func<Entity, int, Entity, int, bool>? DropRule { get; set; }

    /// <summary>Whether <paramref name="slot"/> holds something.</summary>
    public bool IsFilled(int slot) => (uint)slot < (uint)_filled.Length && _filled[slot];

    /// <summary>The content of a filled slot (default for an empty one).</summary>
    public UiSlotContent Get(int slot) => IsFilled(slot) ? _slots[slot] : default;

    /// <summary>Fills a slot.</summary>
    public void Set(int slot, UiSlotContent content)
    {
        _slots[slot] = content;
        _filled[slot] = true;
    }

    /// <summary>Empties a slot.</summary>
    public void Clear(int slot)
    {
        _slots[slot] = default;
        _filled[slot] = false;
    }

    /// <summary>Swaps two slots of this data (either may be empty).</summary>
    public void Swap(int a, int b) => Swap(this, a, this, b);

    /// <summary>Swaps a slot of <paramref name="from"/> with a slot of <paramref name="to"/> (either may be empty).</summary>
    public static void Swap(UiSlotGridData from, int a, UiSlotGridData to, int b)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        (from._slots[a], to._slots[b]) = (to._slots[b], from._slots[a]);
        (from._filled[a], to._filled[b]) = (to._filled[b], from._filled[a]);
    }

    /// <inheritdoc />
    public bool TryGetSlot(Entity grid, int slot, out UiSlotContent content)
    {
        if (IsFilled(slot))
        {
            content = _slots[slot];
            return true;
        }
        content = default;
        return false;
    }

    /// <inheritdoc />
    public bool CanDrop(Entity fromGrid, int fromSlot, Entity toGrid, int toSlot) => DropRule?.Invoke(fromGrid, fromSlot, toGrid, toSlot) ?? true;
}

/// <summary>What happened in a slot grid.</summary>
public enum UiSlotEventKind
{
    /// <summary>A slot was clicked (released where pressed without dragging), or submitted with nothing to pick up.</summary>
    Clicked,

    /// <summary>A drag (or gamepad pick-up) started from <see cref="UiSlotEvent.Grid"/>/<see cref="UiSlotEvent.Slot"/>.</summary>
    DragStart,

    /// <summary>
    /// The dragged item was released on <see cref="UiSlotEvent.TargetGrid"/>/<see cref="UiSlotEvent.TargetSlot"/>
    /// (the slot its top-left cell would land on). Outside every grid the target grid is the null entity and the slot -1.
    /// </summary>
    Drop,

    /// <summary>The drag was cancelled (<c>ui.cancel</c>, the right mouse button, its grid went away, or <see cref="UiSlotGrids.CancelDrag"/>).</summary>
    Cancel,
}

/// <summary>A slot grid event; <see cref="UiSlotGrids.Events"/> holds this frame's.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Grid">The grid the drag started from (or the clicked grid).</param>
/// <param name="Slot">The slot the drag started from (or the clicked slot).</param>
/// <param name="TargetGrid">For <see cref="UiSlotEventKind.Drop"/>: the grid dropped on, or the null entity.</param>
/// <param name="TargetSlot">For <see cref="UiSlotEventKind.Drop"/>: the slot dropped on, or -1.</param>
/// <param name="Button">For <see cref="UiSlotEventKind.Clicked"/>: 0 primary (left click, submit), 1 secondary (right click).</param>
/// <param name="FromGamepad">Whether it came from the UI actions rather than the mouse.</param>
public readonly record struct UiSlotEvent(UiSlotEventKind Kind, Entity Grid, int Slot, Entity TargetGrid, int TargetSlot, int Button, bool FromGamepad);

/// <summary>
/// Slot grid sources, selection, drag state and this frame's <see cref="Events"/>. A resource added by
/// <see cref="UiPlugin"/>; events are filled in <see cref="Phase.PreUpdate"/>, read them in <see cref="Phase.Update"/>.
/// </summary>
public sealed class UiSlotGrids
{
    /// <summary>A grid's source and selection; <c>Cover</c> maps each cell to the item that covers it.</summary>
    private sealed class GridState
    {
        public IUiSlotSource? Source;
        public int Selected;
        public int[] Cover = [];
    }

    private readonly Dictionary<Entity, GridState> _grids = [];
    private UiSlotEvent[] _events = new UiSlotEvent[8];
    private int _eventCount;

    // pointer press, before it turns into a drag
    private Entity _pressGrid;
    private int _pressSlot = -1;
    private Vector2 _pressPosition;
    private Vector2 _grabOffset; // the grabbed cell relative to the item's top-left cell, (column, row)
    private int _hoverCell = -1;

    /// <summary>This frame's events.</summary>
    public ReadOnlySpan<UiSlotEvent> Events => _events.AsSpan(0, _eventCount);

    /// <summary>Whether an item is being dragged (or carried with a gamepad).</summary>
    public bool IsDragging { get; private set; }

    /// <summary>Whether the current drag is a gamepad carry.</summary>
    public bool DragFromGamepad { get; private set; }

    /// <summary>The grid the dragged item came from.</summary>
    public Entity DragGrid { get; private set; }

    /// <summary>The slot the dragged item came from.</summary>
    public int DragSlot { get; private set; } = -1;

    /// <summary>The dragged item's content when the drag started (drawn under the pointer).</summary>
    public UiSlotContent DragContent { get; private set; }

    /// <summary>The grid under the pointer, or the null entity.</summary>
    public Entity HoveredGrid { get; private set; }

    /// <summary>The slot under the pointer (the item's top-left slot for a multi-cell item), or -1.</summary>
    public int HoveredSlot { get; private set; } = -1;

    /// <summary>Pixels the pointer moves with the button held before a press becomes a drag. Defaults to 6.</summary>
    public float DragThreshold { get; set; } = 6f;

    /// <summary>The opacity of the item drawn under the pointer while dragging. Defaults to 0.85.</summary>
    public float DragAlpha { get; set; } = 0.85f;

    /// <summary>Binds <paramref name="source"/> to <paramref name="grid"/> (replacing any other).</summary>
    public void SetSource(Entity grid, IUiSlotSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        State(grid).Source = source;
    }

    /// <summary>Unbinds a grid's source; its slots show empty.</summary>
    public bool RemoveSource(Entity grid) => _grids.Remove(grid);

    /// <summary>The source bound to <paramref name="grid"/>.</summary>
    public bool TryGetSource(Entity grid, out IUiSlotSource source)
    {
        source = null!;
        return _grids.TryGetValue(grid, out var s) && (source = s.Source!) != null;
    }

    /// <summary>The selected (gamepad) slot of a grid; 0 until something selects another.</summary>
    public int GetSelected(Entity grid) => _grids.TryGetValue(grid, out var s) ? s.Selected : 0;

    /// <summary>Selects a slot of a grid (the gamepad cursor; also the slot the mouse last pressed).</summary>
    public void Select(Entity grid, int slot) => State(grid).Selected = Math.Max(0, slot);

    /// <summary>Cancels the current drag, reporting <see cref="UiSlotEventKind.Cancel"/>.</summary>
    public void CancelDrag()
    {
        if (!IsDragging) return;
        Push(new UiSlotEvent(UiSlotEventKind.Cancel, DragGrid, DragSlot, default, -1, 0, DragFromGamepad));
        EndDrag();
    }

    /// <summary>Whether <paramref name="grid"/> reported <paramref name="kind"/> this frame (as the source grid).</summary>
    public bool Has(UiSlotEventKind kind, Entity grid)
    {
        foreach (var e in Events)
            if (e.Kind == kind && e.Grid == grid) return true;
        return false;
    }

    // ---------------------------------------------------------------- engine side

    private GridState State(Entity grid)
    {
        if (!_grids.TryGetValue(grid, out var s)) _grids[grid] = s = new GridState();
        return s;
    }

    internal void BeginFrame() => _eventCount = 0;

    private void Push(in UiSlotEvent e)
    {
        if (_eventCount == _events.Length) Array.Resize(ref _events, _events.Length * 2);
        _events[_eventCount++] = e;
    }

    private void EndDrag()
    {
        IsDragging = false;
        DragFromGamepad = false;
        DragGrid = default;
        DragSlot = -1;
        DragContent = default;
        _pressSlot = -1;
    }

    /// <summary>The content of a slot through the grid's source.</summary>
    internal bool TryGetContent(Entity grid, int slot, out UiSlotContent content)
    {
        content = default;
        return _grids.TryGetValue(grid, out var s) && s.Source != null && s.Source.TryGetSlot(grid, slot, out content);
    }

    /// <summary>Whether the grid's source accepts the current drag onto <paramref name="slot"/>.</summary>
    internal bool CanDropOn(Entity grid, int slot)
    {
        if (!IsDragging) return false;
        if (!_grids.TryGetValue(DragGrid, out var from) || from.Source == null) return true;
        return from.Source.CanDrop(DragGrid, DragSlot, grid, slot)
            && (!_grids.TryGetValue(grid, out var to) || to.Source == null || ReferenceEquals(to.Source, from.Source)
                || to.Source.CanDrop(DragGrid, DragSlot, grid, slot));
    }

    /// <summary>Rebuilds the cell → item map of a grid (each cell holds the slot of the item covering it, or -1).</summary>
    internal int[] Refresh(Entity grid, in UiSlotGrid g)
    {
        var s = State(grid);
        var n = g.SlotCount;
        if (s.Cover.Length != n) s.Cover = new int[n];
        var cover = s.Cover;
        Array.Fill(cover, -1);
        if (s.Source == null) return cover;
        for (var i = 0; i < n; i++)
        {
            if (!s.Source.TryGetSlot(grid, i, out var c)) continue;
            if (cover[i] < 0) cover[i] = i;
            if (!g.MultiCell || c.Width <= 1 && c.Height <= 1) continue;
            int col = i % g.Columns, row = i / g.Columns;
            for (var y = row; y < Math.Min(g.Rows, row + Math.Max(1, c.Height)); y++)
                for (var x = col; x < Math.Min(g.Columns, col + Math.Max(1, c.Width)); x++)
                    if (cover[y * g.Columns + x] < 0) cover[y * g.Columns + x] = i;
        }
        if (s.Selected >= n) s.Selected = Math.Max(0, n - 1);
        return cover;
    }

    /// <summary>The cell (not the item) under <paramref name="point"/> in a grid laid out at <paramref name="rect"/>, or -1.</summary>
    internal static int CellAt(in UiSlotGrid g, Rect rect, float scale, Vector2 point)
    {
        var local = (point - rect.Position) / MathF.Max(scale, 1e-6f);
        var pitch = g.SlotSize + new Vector2(g.Spacing);
        if (local.X < 0 || local.Y < 0 || pitch.X <= 0 || pitch.Y <= 0) return -1;
        var col = (int)(local.X / pitch.X);
        var row = (int)(local.Y / pitch.Y);
        if (col >= g.Columns || row >= g.Rows) return -1;
        if (local.X - col * pitch.X > g.SlotSize.X || local.Y - row * pitch.Y > g.SlotSize.Y) return -1; // in a gap
        return row * g.Columns + col;
    }

    /// <summary>The pixel rectangle of <paramref name="slot"/>, spanning <paramref name="w"/>×<paramref name="h"/> cells.</summary>
    internal static Rect SlotRect(in UiSlotGrid g, Rect rect, float scale, int slot, int w = 1, int h = 1)
    {
        var cols = Math.Max(1, g.Columns);
        var col = slot % cols;
        var row = slot / cols;
        w = Math.Clamp(w, 1, Math.Max(1, g.Columns - col));
        h = Math.Clamp(h, 1, Math.Max(1, g.Rows - row));
        var pitch = (g.SlotSize + new Vector2(g.Spacing)) * scale;
        var size = new Vector2(w * g.SlotSize.X + (w - 1) * g.Spacing, h * g.SlotSize.Y + (h - 1) * g.Spacing) * scale;
        return new Rect(rect.X + col * pitch.X, rect.Y + row * pitch.Y, size.X, size.Y);
    }

    private int ItemAt(Entity grid, int cell) =>
        cell >= 0 && _grids.TryGetValue(grid, out var s) && cell < s.Cover.Length ? s.Cover[cell] : -1;

    /// <summary>The item's size in cells, honoring <see cref="UiSlotGrid.MultiCell"/>.</summary>
    internal (int W, int H) ItemSize(Entity grid, in UiSlotGrid g, int slot)
    {
        if (!g.MultiCell || !TryGetContent(grid, slot, out var c)) return (1, 1);
        return (Math.Max(1, c.Width), Math.Max(1, c.Height));
    }

    /// <summary>Mouse handling, once a frame from the interaction system (after hover and focus are known).</summary>
    internal void Pointer(UiFrame frame, Entity hovered, Vector2 mouse, bool pressed, bool down, bool released, bool rightPressed)
    {
        HoveredGrid = default;
        HoveredSlot = -1;
        _hoverCell = -1;
        if (hovered.IsAlive && hovered.TryGet<UiSlotGrid>(out var g))
        {
            var i = frame.IndexOf(hovered);
            if (i >= 0)
            {
                ref readonly var n = ref frame.Nodes[i];
                Refresh(hovered, in g);
                _hoverCell = CellAt(in g, n.Rect, n.Scale, mouse);
                if (_hoverCell >= 0)
                {
                    HoveredGrid = hovered;
                    var item = ItemAt(hovered, _hoverCell);
                    HoveredSlot = item >= 0 ? item : _hoverCell;
                }
            }
        }

        if (rightPressed)
        {
            if (IsDragging && !DragFromGamepad) CancelDrag();
            else if (HoveredSlot >= 0) Push(new UiSlotEvent(UiSlotEventKind.Clicked, HoveredGrid, HoveredSlot, default, -1, 1, false));
        }

        if (pressed && HoveredSlot >= 0 && !IsDragging)
        {
            _pressGrid = HoveredGrid;
            _pressSlot = HoveredSlot;
            _pressPosition = mouse;
            var cols = Math.Max(1, HoveredGrid.Get<UiSlotGrid>().Columns);
            _grabOffset = new Vector2(_hoverCell % cols - HoveredSlot % cols, _hoverCell / cols - HoveredSlot / cols);
            Select(HoveredGrid, HoveredSlot);
        }

        if (down && _pressSlot >= 0 && !IsDragging && _pressGrid.IsAlive && Vector2.Distance(mouse, _pressPosition) > DragThreshold
            && _pressGrid.TryGet<UiSlotGrid>(out var pg) && pg.DragEnabled && TryGetContent(_pressGrid, _pressSlot, out var content))
        {
            StartDrag(_pressGrid, _pressSlot, content, gamepad: false);
        }

        if (released)
        {
            if (IsDragging && !DragFromGamepad)
            {
                if (HoveredGrid.IsAlive)
                {
                    var target = DropSlot(HoveredGrid, _hoverCell);
                    Push(new UiSlotEvent(UiSlotEventKind.Drop, DragGrid, DragSlot, HoveredGrid, target, 0, false));
                }
                else Push(new UiSlotEvent(UiSlotEventKind.Drop, DragGrid, DragSlot, default, -1, 0, false));
                EndDrag();
            }
            else if (_pressSlot >= 0 && HoveredGrid == _pressGrid && HoveredSlot == _pressSlot)
                Push(new UiSlotEvent(UiSlotEventKind.Clicked, _pressGrid, _pressSlot, default, -1, 0, false));
            _pressSlot = -1;
        }
        if (!down && !released && !IsDragging) _pressSlot = -1;
        if (IsDragging && !DragGrid.IsAlive) CancelDrag();
    }

    /// <summary>The slot a mouse drop on <paramref name="cell"/> targets: the item's top-left lands where its grabbed cell would go.</summary>
    private int DropSlot(Entity grid, int cell)
    {
        if (cell < 0 || !grid.TryGet<UiSlotGrid>(out var g)) return -1;
        var cols = Math.Max(1, g.Columns);
        var col = Math.Clamp(cell % cols - (int)_grabOffset.X, 0, cols - 1);
        var row = Math.Clamp(cell / cols - (int)_grabOffset.Y, 0, Math.Max(0, g.Rows - 1));
        return row * cols + col;
    }

    /// <summary>The target slot shown while dragging, for drawing: the drop slot under the pointer, or the selected slot of the focused grid for a gamepad carry.</summary>
    internal bool TryGetDropTarget(Entity focused, out Entity grid, out int slot)
    {
        grid = default;
        slot = -1;
        if (!IsDragging) return false;
        if (DragFromGamepad)
        {
            if (!focused.IsAlive || !focused.Has<UiSlotGrid>()) return false;
            grid = focused;
            slot = GetSelected(focused);
            return true;
        }
        if (!HoveredGrid.IsAlive) return false;
        grid = HoveredGrid;
        slot = DropSlot(HoveredGrid, _hoverCell);
        return slot >= 0;
    }

    private void StartDrag(Entity grid, int slot, in UiSlotContent content, bool gamepad)
    {
        IsDragging = true;
        DragFromGamepad = gamepad;
        DragGrid = grid;
        DragSlot = slot;
        DragContent = content;
        if (gamepad) _grabOffset = Vector2.Zero;
        Push(new UiSlotEvent(UiSlotEventKind.DragStart, grid, slot, default, -1, 0, gamepad));
    }

    /// <summary>Moves a focused grid's selection one step; false when it would leave the grid (focus moves on).</summary>
    internal bool Navigate(Entity grid, Vector2 dir)
    {
        if (!grid.TryGet<UiSlotGrid>(out var g) || g.SlotCount == 0) return false;
        var cover = Refresh(grid, in g);
        var s = State(grid);
        var current = Math.Clamp(s.Selected, 0, g.SlotCount - 1);
        var item = cover[current] >= 0 ? cover[current] : current;
        int dx = Math.Sign((int)dir.X), dy = Math.Sign((int)dir.Y);
        var col = current % g.Columns;
        var row = current / g.Columns;
        while (true)
        {
            col += dx;
            row += dy;
            if (col < 0 || row < 0 || col >= g.Columns || row >= g.Rows) return false;
            var cell = row * g.Columns + col;
            var at = cover[cell] >= 0 ? cover[cell] : cell;
            if (at == item) continue; // still inside the same multi-cell item
            s.Selected = IsDragging && DragFromGamepad ? cell : at;
            return true;
        }
    }

    /// <summary>Focus entered a grid by navigation from <paramref name="from"/>: select the slot nearest to it.</summary>
    internal void Enter(Entity grid, in UiNode node, Vector2 from)
    {
        if (!grid.TryGet<UiSlotGrid>(out var g) || g.SlotCount == 0) return;
        var best = 0;
        var bestDistance = float.MaxValue;
        for (var i = 0; i < g.SlotCount; i++)
        {
            var d = Vector2.DistanceSquared(SlotRect(in g, node.Rect, node.Scale, i).Center, from);
            if (d < bestDistance)
            {
                bestDistance = d;
                best = i;
            }
        }
        var cover = Refresh(grid, in g);
        State(grid).Selected = cover[best] >= 0 && !(IsDragging && DragFromGamepad) ? cover[best] : best;
    }

    /// <summary>The point navigation leaves a focused grid from: its selected slot's center.</summary>
    internal Vector2 FocusPoint(Entity grid, in UiNode node)
    {
        if (!grid.TryGet<UiSlotGrid>(out var g) || g.SlotCount == 0) return node.Rect.Center;
        var slot = Math.Clamp(GetSelected(grid), 0, g.SlotCount - 1);
        var (w, h) = ItemSize(grid, in g, slot);
        return SlotRect(in g, node.Rect, node.Scale, slot, w, h).Center;
    }

    /// <summary><c>ui.submit</c> on a focused grid: place a carried item, pick up the selected one, or click.</summary>
    internal void Submit(Entity grid)
    {
        if (!grid.TryGet<UiSlotGrid>(out var g) || g.SlotCount == 0) return;
        var slot = Math.Clamp(GetSelected(grid), 0, g.SlotCount - 1);
        if (IsDragging)
        {
            Push(new UiSlotEvent(UiSlotEventKind.Drop, DragGrid, DragSlot, grid, slot, 0, true));
            EndDrag();
            return;
        }
        if (g.DragEnabled && TryGetContent(grid, slot, out var content))
            StartDrag(grid, slot, content, gamepad: true);
        else
            Push(new UiSlotEvent(UiSlotEventKind.Clicked, grid, slot, default, -1, 0, true));
    }

    /// <summary><c>ui.cancel</c>: cancels a drag; false when there was none (the cancel goes to <see cref="UiEvents.Cancel"/>).</summary>
    internal bool Cancel()
    {
        if (!IsDragging) return false;
        CancelDrag();
        return true;
    }

    /// <summary>Forgets grids that were deleted.</summary>
    internal void Prune()
    {
        foreach (var grid in _grids.Keys)
            if (!grid.IsAlive) _grids.Remove(grid);
    }
}
