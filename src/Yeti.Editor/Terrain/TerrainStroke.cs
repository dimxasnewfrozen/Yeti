using Yeti.Assets;
using Yeti.Terrains;

namespace Yeti.Editor.TerrainTools;

/// <summary>A copy of one chunk's heights and splat texels, to put back on undo (or redo).</summary>
internal sealed class TerrainChunkState
{
    public int ChunkX, ChunkZ;
    public float[] Heights = [];
    public byte[] Splat = [];

    /// <summary>The chunk's sample rectangle (its edge samples included).</summary>
    public static TerrainRect SampleRect(TerrainData data, int cx, int cz)
    {
        var n = data.ChunkSize;
        return new TerrainRect(cx * n, cz * n, cx * n + n, cz * n + n);
    }

    /// <summary>The splat texels the chunk covers (neighbouring chunks share their edge texels).</summary>
    public static TerrainRect SplatRect(TerrainData data, int cx, int cz)
    {
        var n = data.ChunkSize;
        var sx = (data.SplatWidth - 1) / (float)(data.SamplesX - 1);
        var sz = (data.SplatDepth - 1) / (float)(data.SamplesZ - 1);
        return new TerrainRect(
            Math.Clamp((int)MathF.Floor(cx * n * sx), 0, data.SplatWidth - 1), Math.Clamp((int)MathF.Floor(cz * n * sz), 0, data.SplatDepth - 1),
            Math.Clamp((int)MathF.Ceiling((cx + 1) * n * sx), 0, data.SplatWidth - 1), Math.Clamp((int)MathF.Ceiling((cz + 1) * n * sz), 0, data.SplatDepth - 1));
    }

    public static TerrainChunkState Capture(TerrainData data, int cx, int cz)
    {
        var state = new TerrainChunkState { ChunkX = cx, ChunkZ = cz };
        var h = SampleRect(data, cx, cz);
        var w = h.MaxX - h.MinX + 1;
        state.Heights = new float[w * (h.MaxZ - h.MinZ + 1)];
        for (var z = h.MinZ; z <= h.MaxZ; z++)
            data.Heights.Slice(z * data.SamplesX + h.MinX, w).CopyTo(state.Heights.AsSpan((z - h.MinZ) * w, w));
        var s = SplatRect(data, cx, cz);
        var sw = (s.MaxX - s.MinX + 1) * 4;
        var rows = s.MaxZ - s.MinZ + 1;
        var plane = data.SplatWidth * data.SplatDepth * 4;
        state.Splat = new byte[2 * sw * rows];
        for (var p = 0; p < 2; p++)
            for (var z = s.MinZ; z <= s.MaxZ; z++)
                data.Splat.Slice(p * plane + (z * data.SplatWidth + s.MinX) * 4, sw).CopyTo(state.Splat.AsSpan((p * rows + z - s.MinZ) * sw, sw));
        return state;
    }

    /// <summary>Writes the copy back and marks the chunk changed.</summary>
    public void Apply(TerrainData data)
    {
        if (ChunkX >= data.ChunksX || ChunkZ >= data.ChunksZ) return; // the terrain was replaced by a different size
        var h = SampleRect(data, ChunkX, ChunkZ);
        var w = h.MaxX - h.MinX + 1;
        if (Heights.Length != w * (h.MaxZ - h.MinZ + 1)) return;
        for (var z = h.MinZ; z <= h.MaxZ; z++)
            Heights.AsSpan((z - h.MinZ) * w, w).CopyTo(data.Heights.Slice(z * data.SamplesX + h.MinX, w));
        data.MarkHeightsChanged(h);
        var s = SplatRect(data, ChunkX, ChunkZ);
        var sw = (s.MaxX - s.MinX + 1) * 4;
        var rows = s.MaxZ - s.MinZ + 1;
        if (Splat.Length != 2 * sw * rows) return;
        var plane = data.SplatWidth * data.SplatDepth * 4;
        for (var p = 0; p < 2; p++)
            for (var z = s.MinZ; z <= s.MaxZ; z++)
                Splat.AsSpan((p * rows + z - s.MinZ) * sw, sw).CopyTo(data.Splat.Slice(p * plane + (z * data.SplatWidth + s.MinX) * 4, sw));
        data.MarkSplatChanged(s);
    }
}

/// <summary>
/// Records a brush stroke on a terrain: copies of each chunk it touches, taken just before the first change to that
/// chunk, and at the end the same chunks after. <see cref="Finish"/> makes the one undo step.
/// </summary>
internal sealed class TerrainStroke(int assetId)
{
    private readonly List<TerrainChunkState> _before = [];
    private readonly HashSet<int> _seen = [];

    public int AssetId => assetId;

    public bool IsEmpty => _before.Count == 0;

    /// <summary>Copies the chunks under the local rectangle <paramref name="minX"/>..<paramref name="maxX"/> (meters) not copied yet.</summary>
    public void Touch(TerrainData data, float minX, float minZ, float maxX, float maxZ)
    {
        var size = data.ChunkWorldSize;
        int cx0 = Math.Clamp((int)MathF.Floor(minX / size.X), 0, data.ChunksX - 1), cx1 = Math.Clamp((int)MathF.Floor(maxX / size.X), 0, data.ChunksX - 1);
        int cz0 = Math.Clamp((int)MathF.Floor(minZ / size.Y), 0, data.ChunksZ - 1), cz1 = Math.Clamp((int)MathF.Floor(maxZ / size.Y), 0, data.ChunksZ - 1);
        for (var cz = cz0; cz <= cz1; cz++)
            for (var cx = cx0; cx <= cx1; cx++)
                if (_seen.Add(cz * data.ChunksX + cx)) _before.Add(TerrainChunkState.Capture(data, cx, cz));
    }

    /// <summary>Copies every chunk (for whole-terrain changes such as a heightmap import).</summary>
    public void TouchAll(TerrainData data) => Touch(data, 0, 0, data.Size.X, data.Size.Y);

    /// <summary>The finished stroke as an undoable command (the edit itself is already applied).</summary>
    public TerrainEditCommand Finish(AssetServer assets, TerrainData data, Action<int>? changed = null)
    {
        var after = new List<TerrainChunkState>(_before.Count);
        foreach (var b in _before) after.Add(TerrainChunkState.Capture(data, b.ChunkX, b.ChunkZ));
        return new TerrainEditCommand(assets, assetId, _before, after) { Changed = changed };
    }
}

/// <summary>
/// One undoable terrain edit (a stroke, an import). Applies to whatever data the asset id holds now, so it keeps working
/// after the terrain file is saved and hot-reloaded. An asset edit: recorded while playing too, and not part of the scene.
/// </summary>
internal sealed class TerrainEditCommand(AssetServer assets, int assetId, List<TerrainChunkState> before, List<TerrainChunkState> after) : EditorCommand
{
    private bool _first = true;

    public int AssetId => assetId;

    /// <summary>Raised after every do and undo with the asset id, so the editor marks the terrain unsaved.</summary>
    public Action<int>? Changed { get; init; }

    public override bool ChangesScene => false;

    public override bool RecordWhilePlaying => true;

    public override void Do(UndoStack stack)
    {
        if (_first)
        {
            _first = false; // the stroke already changed the data
            return;
        }
        if (!assets.TryGet<TerrainData>(assetId, out var data)) return;
        foreach (var s in after) s.Apply(data);
        Changed?.Invoke(assetId);
    }

    public override void Undo(UndoStack stack)
    {
        if (!assets.TryGet<TerrainData>(assetId, out var data)) return;
        // Newest first: chunks share edge texels, and the oldest copy of a shared texel is its value before the stroke.
        for (var i = before.Count - 1; i >= 0; i--) before[i].Apply(data);
        Changed?.Invoke(assetId);
    }
}

/// <summary>
/// One undoable change of a terrain's layers: their textures and settings, which there are, and how they blend. Like
/// <see cref="TerrainEditCommand"/>, an edit of the asset.
/// </summary>
internal sealed class TerrainLayersCommand(AssetServer assets, int assetId, (TerrainLayer[] Layers, float Sharpness) before, (TerrainLayer[] Layers, float Sharpness) after, object? mergeKey)
    : EditorCommand
{
    private (TerrainLayer[] Layers, float Sharpness) _after = after;

    /// <summary>Raised after every do and undo with the asset id, so the editor marks the terrain unsaved.</summary>
    public Action<int>? Changed { get; init; }

    public override object? MergeKey => mergeKey;

    public override bool ChangesScene => false;

    public override bool RecordWhilePlaying => true;

    public override void Do(UndoStack stack) => Apply(_after);

    public override void Undo(UndoStack stack) => Apply(before);

    public override bool TryMerge(EditorCommand next, UndoStack stack)
    {
        if (next is not TerrainLayersCommand other || !Equals(other.MergeKey, MergeKey)) return false;
        _after = other._after;
        return true;
    }

    private void Apply((TerrainLayer[] Layers, float Sharpness) value)
    {
        if (!assets.TryGet<TerrainData>(assetId, out var data)) return;
        data.BlendSharpness = value.Sharpness;
        data.Layers = [.. value.Layers]; // the panel edits the terrain's own array in place
        Changed?.Invoke(assetId);
    }
}
