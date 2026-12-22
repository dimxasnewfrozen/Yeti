using System.Numerics;
using Yeti.Graphics;

namespace Yeti.UI;

/// <summary>
/// The link rectangles drawn this frame in UI text with markup, for the next frame's pointer test. Filled by
/// <see cref="UiRenderSystem"/> through <see cref="RichText.ILinkSink"/>. Allocation-free once grown.
/// </summary>
internal sealed class UiLinkHits : RichText.ILinkSink
{
    /// <summary>Where one piece of a link was drawn (a wrapped link has several), and the text that names it.</summary>
    internal struct Hit
    {
        public Rect Rect;
        public Rect Clip;
        public Entity Entity;
        public int Node;
        public string? Source;
        public int Start, Length;
    }

    private Hit[] _hits = new Hit[8];
    private Entity _entity;
    private int _node;
    private Rect _clip = UiFrame.NoClip;
    private string? _source;

    public int Count { get; private set; }

    /// <summary>The hit under the pointer this frame, or -1 (set by the pointer system).</summary>
    public int Hovered { get; set; } = -1;

    public void Clear()
    {
        Array.Clear(_hits, 0, Count);
        Count = 0;
        Hovered = -1;
        _source = null;
    }

    /// <summary>Sets the node the next links belong to.</summary>
    public void Begin(Entity entity, int node, Rect clip)
    {
        _entity = entity;
        _node = node;
        _clip = clip;
        _source = null;
    }

    /// <summary>Sets the text the next links' ids index into.</summary>
    public void SetSource(string text) => _source = text;

    public void Add(Rect rect, int idStart, int idLength)
    {
        if (Count == _hits.Length) Array.Resize(ref _hits, _hits.Length * 2);
        _hits[Count++] = new Hit { Rect = rect, Clip = _clip, Entity = _entity, Node = _node, Source = _source, Start = idStart, Length = idLength };
    }

    /// <summary>The topmost link at <paramref name="p"/> in a node drawn at or above node <paramref name="top"/>, or -1.</summary>
    public int HitTest(Vector2 p, int top)
    {
        for (var i = Count - 1; i >= 0; i--)
        {
            ref readonly var h = ref _hits[i];
            if (h.Node < top || !h.Entity.IsAlive || !h.Rect.Contains(p)) continue;
            if (h.Clip.Width >= 0 && !h.Clip.Contains(p)) continue;
            return i;
        }
        return -1;
    }

    public bool TryGetHovered(out Hit hit)
    {
        if (Hovered >= 0 && Hovered < Count)
        {
            hit = _hits[Hovered];
            return true;
        }
        hit = default;
        return false;
    }
}

/// <summary>The tooltip chosen by the interaction system and drawn by the render system.</summary>
internal sealed class UiTooltipState
{
    public string? Text;
    public Entity Owner;
    public int Slot = -1;
    public float Timer;
    public bool Visible;
    public bool AtPointer;
    public Rect Anchor;
    public Vector2 Pointer;
    public float Scale = 1f;

    public void Clear()
    {
        Text = null;
        Owner = default;
        Slot = -1;
        Timer = 0;
        Visible = false;
    }
}
