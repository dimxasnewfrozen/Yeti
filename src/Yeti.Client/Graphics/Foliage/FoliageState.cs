using System.Numerics;
using Yeti.Backend;
using Yeti.Terrains;

namespace Yeti.Graphics;

/// <summary>One prototype of a foliage layer, resolved for the frame (M22 S7): bounds, levels, impostor, wind, GPU slots.</summary>
internal sealed class FoliageProto
{
    public bool Valid;
    public FoliagePrototype Source;
    /// <summary>Bounds and distances, the draw distance already scaled.</summary>
    public ScatterBounds Bounds;
    public int MeshLevels;
    public ImpostorAtlas? Atlas;
    /// <summary>Slot thresholds ("bigger is more detail"): mesh levels, then the impostor.</summary>
    public readonly float[] Thresholds = new float[LodMath.MaxSlots];
    public int SlotCount;
    public bool Casts;
    /// <summary>1 / stiffness (0: no wind).</summary>
    public float Response;
    public float BendHeight;
    /// <summary>The chance a placed instance is this prototype.</summary>
    public float Share;
    /// <summary>GPU: the first camera slot and the first shadow slot (-1: none).</summary>
    public int CameraSlot = -1, ShadowSlot = -1;

    public ref readonly ScatterPrototype Prototype => ref Source.Prototype;
}

/// <summary>One placed tile of the CPU path (M22 S7): its instances, kept while it stays in range.</summary>
internal sealed class FoliageTile
{
    public int X, Z;
    public Matrix4x4[] Worlds = new Matrix4x4[64];
    public float[] Scales = new float[64];
    public byte[] Prototypes = new byte[64];
    public int Count;
    public long Used;

    public void Add(in Matrix4x4 world, int prototype)
    {
        if (Count == Worlds.Length)
        {
            Array.Resize(ref Worlds, Count * 2);
            Array.Resize(ref Scales, Count * 2);
            Array.Resize(ref Prototypes, Count * 2);
        }
        Worlds[Count] = world;
        Scales[Count] = new Vector3(world.M11, world.M12, world.M13).Length();
        Prototypes[Count] = (byte)prototype;
        Count++;
    }
}

/// <summary>One <see cref="FoliageLayer"/> entity's state across frames (M22 S7): its rules and prototypes for this frame, the CPU tile cache, the GPU buffers.</summary>
internal sealed class FoliageLayerState
{
    public int Entity;
    public FoliageLayer Layer;
    public long Seen;
    public bool OnGpu;
    public TerrainData? Terrain;
    public readonly FoliagePlacementRules Rules = new();
    /// <summary>The ring radius (scaled).</summary>
    public float Ring;
    /// <summary>The density after the quality tier and settings.</summary>
    public float Density;
    public readonly FoliageProto[] Protos = [new(), new(), new(), new(), new(), new(), new(), new()];
    public int ProtoCount;
    public bool CastsShadows;
    public readonly Vector4[] Exclusions = new Vector4[FoliageSettings.MaxExclusions];
    public int ExclusionCount;
    /// <summary>The queue item's bounds (the terrain's).</summary>
    public Vector3 Center;
    public float Radius;

    // CPU tiles.
    public readonly Dictionary<(int X, int Z), FoliageTile> Tiles = [];
    public int Signature;

    // M23b B1: the whole layer placed on the CPU for the ray-tracing scene (sparse layers only), kept while the signature holds.
    public Matrix4x4[] RayWorlds = [];
    public byte[] RayPrototypes = [];
    public int RayCount;
    public int RaySignature = -1;

    // GPU: the terrain heights, the terrain layer's weights and the density map, as storage buffers.
    public GpuBuffer Heights, Splat, DensityBuffer;
    public int HeightsSize, SplatSize, DensitySize;
    public TerrainData? HeightsOf, SplatOf;
    public int HeightsRevision = -1, SplatRevision = -1, SplatLayer = -1, DensityRevision = -1;
    public FoliageDensityMap? DensityOf;

    public ReadOnlySpan<Vector4> ExclusionSpan => Exclusions.AsSpan(0, ExclusionCount);
}
