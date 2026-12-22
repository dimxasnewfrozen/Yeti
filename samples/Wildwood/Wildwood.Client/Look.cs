using System.Numerics;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Physics3D;
using Yeti.Scatter;
using Yeti.Terrains;
using Yeti.Transforms;

namespace Wildwood.Client;

/// <summary>What the forest looks like: the level's <see cref="ForestLook"/>, its <see cref="Dressing"/> and held items.</summary>
internal static class Look
{
    public static void Add(App app, ClientState state)
    {
        app.OnStartup(a =>
        {
            var lighting = a.Resources.Get<Lighting>();
            lighting.UseDefaultLight = false; // the level's sun (and its time of day) light the forest
            a.Resources.Get<Textures>().DefaultFilter = TextureFilter.Bilinear; // photo textures, not pixel art
        });
        app.AddSystem(Phase.Update, new LookSystem(state), SystemOrder.Late + 110); // after the time of day (Late + 100)
        app.AddSystem(Phase.Update, new DressingSystem(app.Resources.Get<HuntState>(), state), SystemOrder.Default - 100);
        app.AddSystem(Phase.Update, new HeldItemSystem(app.Resources.Get<Animators>()), SystemOrder.Late + 10); // after the pose
    }
}

/// <summary>Applies the level's <see cref="ForestLook"/> to the renderer each frame (so Inspector edits show at once).</summary>
internal sealed class LookSystem(ClientState state) : QuerySystem<ForestLook>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            if (chunk.Length > 0)
            {
                ref var look = ref chunk.Span1[0];
                var lighting = Resources.Get<Lighting>();
                lighting.VolumetricFog = state.NoMist ? look.Mist with { Mode = VolumetricFogMode.Off } : look.Mist;
                lighting.Fog = new Fog(look.HazeColor, look.HazeStart, look.HazeEnd);
                lighting.Shadows = look.Shadows;
                Resources.Get<TerrainRendering>().LodDistance = look.TerrainLodDistance;
                return;
            }
    }
}

/// <summary>
/// Draws the forest from the level's <see cref="Dressing"/>: a scatter renderer over the woods' scatter set (one model
/// per prototype) and the undergrowth's foliage layers on the terrain. Rebuilt when the level is spawned again or the
/// dressing asset changes (hot reload).
/// </summary>
internal sealed class DressingSystem(HuntState hunt, ClientState state) : GameSystem
{
    private readonly List<Entity> _made = [];
    private ForestDressing? _built;
    private int _generation = -1;
    private Mesh _grass;

    protected override void OnUpdate()
    {
        var woods = default(Entity);
        foreach (var chunk in World.Query<Dressing, ScatterColliders>().Chunks)
            if (chunk.Length > 0) woods = chunk.Entities[0];
        if (!woods.IsAlive || !Resources.Get<DataAssets>().TryGet(woods.Get<Dressing>().Set, out var set)) return;
        if (ReferenceEquals(set, _built) && _generation == hunt.Generation && _made.TrueForAll(e => e.IsAlive)) return;
        Build(woods, woods.Get<ScatterColliders>().Data, set); // outside the query: it adds entities
    }

    private void Build(Entity woods, ScatterAsset data, ForestDressing set)
    {
        foreach (var e in _made)
            if (e.IsAlive) e.DeleteTree();
        _made.Clear();
        (_built, _generation) = (set, hunt.Generation);
        var models = Resources.Get<Models>();

        var prototypes = new ScatterPrototype[state.NoWoods ? 0 : set.Woods.Length];
        for (var i = 0; i < prototypes.Length; i++)
        {
            var kind = set.Woods[i];
            if (kind.Model == null) continue;
            var p = ScatterPrototype.ForModel(models.Load(kind.Model), Path.GetFileNameWithoutExtension(kind.Model));
            p.DrawDistance = kind.DrawDistance;
            p.FadeDistance = kind.FadeDistance;
            p.CastShadows = kind.CastShadows;
            prototypes[i] = p;
        }
        var renderer = World.CreateEntity(new Transform3D(), new ScatterRenderer(data, prototypes), new Name("Woods (drawn)"));
        woods.AddChild(renderer);
        _made.Add(renderer);

        var terrain = default(Entity);
        foreach (var chunk in World.Query<Terrain>().Chunks)
            if (chunk.Length > 0) terrain = chunk.Entities[0];
        if (!terrain.IsAlive || state.NoUndergrowth) return;
        foreach (var kind in set.Undergrowth)
        {
            ScatterPrototype prototype;
            if (kind.Model != null) prototype = ScatterPrototype.ForModel(models.Load(kind.Model), kind.Name);
            else
            {
                if (!_grass.IsValid) _grass = GrassClump(Resources.Get<Meshes>());
                prototype = ScatterPrototype.ForMesh(_grass, new Material(kind.Tint) { TwoSided = true, Roughness = 0.85f }, kind.Name);
            }
            prototype.DrawDistance = kind.DrawDistance;
            prototype.FadeDistance = kind.FadeDistance;
            prototype.CastShadows = kind.CastShadows;
            var foliage = new FoliagePrototype(prototype)
            {
                Stiffness = kind.Stiffness > 0f ? kind.Stiffness : 1f,
                BladeWidth = kind.BladeWidth,
                RootOcclusion = kind.RootOcclusion,
            };
            var layer = World.CreateEntity(new Transform3D(), new FoliageLayer(kind.Rules, foliage)
            {
                Seed = kind.Seed,
                TileSize = kind.TileSize > 0f ? kind.TileSize : 8f,
                TerrainLayer = kind.TerrainLayer,
                ExclusionGroup = kind.ExclusionGroup,
                CastShadows = kind.CastShadows,
                Distance = kind.DrawDistance,
                Placement = FoliagePlacement.Auto,
            }, new Name(kind.Name ?? "Undergrowth"));
            terrain.AddChild(layer); // a layer scatters on its parent's terrain
            _made.Add(layer);
        }
        App.Log.LogInformation("Wildwood: dressed the forest ({Woods} woods prototypes, {Layers} undergrowth layers)", prototypes.Length, set.Undergrowth.Length);
    }

    /// <summary>A clump of five tapered blades (about 0.45 m), leaning outwards, four segments each so they bend smoothly.</summary>
    private static Mesh GrassClump(Meshes meshes)
    {
        const int blades = 5, segments = 4;
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<int>();
        for (var b = 0; b < blades; b++)
        {
            var yaw = b * MathF.Tau / blades + 0.4f * b;
            var across = new Vector3(MathF.Cos(yaw), 0, MathF.Sin(yaw));
            var lean = new Vector3(-across.Z, 0, across.X) * (0.12f + 0.04f * (b % 3));
            var height = 0.32f + 0.05f * ((b * 7) % 5);
            var first = positions.Count;
            for (var s = 0; s <= segments; s++)
            {
                var t = (float)s / segments;
                var width = 0.022f * (1f - t * 0.92f);
                var center = lean * (t * t) + new Vector3(0, height * t, 0) + lean * 0.3f;
                positions.Add(center - across * width);
                positions.Add(center + across * width);
                var n = Vector3.Normalize(Vector3.Normalize(lean) * 0.5f + Vector3.UnitY);
                normals.Add(n);
                normals.Add(n);
                uvs.Add(new Vector2(0, 1 - t));
                uvs.Add(new Vector2(1, 1 - t));
            }
            for (var s = 0; s < segments; s++)
            {
                var i = first + s * 2;
                indices.AddRange([i, i + 1, i + 2, i + 1, i + 3, i + 2]);
            }
        }
        return meshes.Create([.. positions], [.. normals], [.. uvs], [.. indices]);
    }
}

/// <summary>Keeps each <see cref="HeldItem"/> on its bone of the parent's posed model.</summary>
internal sealed class HeldItemSystem(Animators animators) : QuerySystem<HeldItem, Transform3D>
{
    private readonly Dictionary<Entity, int> _bones = [];

    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var item = chunk.Entities[i];
                var holder = item.Parent;
                ref var held = ref chunk.Span1[i];
                if (!holder.IsAlive || held.Bone == null || animators.BoneCount(holder) == 0) continue;
                if (!_bones.TryGetValue(item, out var bone)) _bones[item] = bone = animators.FindBone(holder, held.Bone);
                if (bone < 0 || !animators.TryGetBoneLocalMatrix(holder, bone, out var m) || !Matrix4x4.Decompose(m, out _, out var rotation, out var position)) continue;
                const float k = MathF.PI / 180f;
                var turn = Quaternion.CreateFromYawPitchRoll(held.Rotation.X * k, held.Rotation.Y * k, held.Rotation.Z * k);
                ref var t = ref chunk.Span2[i];
                t.Position = position + Vector3.Transform(held.Offset, rotation);
                t.Rotation = Quaternion.Normalize(Quaternion.Concatenate(turn, rotation));
            }
    }
}
