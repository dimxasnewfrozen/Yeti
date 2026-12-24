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
            a.Resources.Get<Textures>().DefaultFilter = TextureFilter.Trilinear; // photo textures, not pixel art
        });
        app.AddSystem(Phase.Update, new LookSystem(app.Resources.Get<DevState>().Look), SystemOrder.Late + 110); // after the time of day (Late + 100)
        app.AddSystem(Phase.Update, new DressingSystem(app.Resources.Get<HuntState>(), state, app.Resources.Get<DevState>().Look), SystemOrder.Default - 100);
        app.AddSystem(Phase.Update, new HeldItemSystem(app.Resources.Get<Animators>()), SystemOrder.Late + 10); // after the pose
    }
}

/// <summary>
/// Applies the level's <see cref="ForestLook"/> to the renderer each frame (so Inspector edits show at once), with the
/// developer panel's overrides when there are any.
/// </summary>
internal sealed class LookSystem(DevLook dev) : QuerySystem<ForestLook>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            if (chunk.Length > 0)
            {
                dev.Authored.Look = chunk.Span1[0];
                var look = dev.Air(chunk.Span1[0]);
                var lighting = Resources.Get<Lighting>();
                lighting.VolumetricFog = look.Mist;
                lighting.Fog = look.HazeEnd > 0f ? new Fog(look.HazeColor, look.HazeStart, look.HazeEnd) : null;
                lighting.Shadows = look.Shadows;
                lighting.ContactShadows = look.ContactShadows;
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
internal sealed class DressingSystem(HuntState hunt, ClientState state, DevLook dev) : GameSystem
{
    /// <summary>How far (meters) the woods cast shadows: a little past the sun's cascades, which end at 60 m.</summary>
    private const float ShadowReach = 75f;

    private readonly List<Entity> _made = [];
    private readonly Dictionary<string, PlantPart[]> _plants = [];
    private ForestDressing? _built;
    private int _generation = -1;
    private Mesh _grass;
    private bool _translucent = true, _gpu = true; // as built: the dressing's own

    protected override void OnUpdate()
    {
        Dress();
        if (dev[Feature.Translucency] != _translucent) SetTranslucency(_translucent = !_translucent);
        if (dev[Feature.GpuFoliage] != _gpu) SetPlacement(_gpu = !_gpu);
    }

    /// <summary>The developer panel's leaf translucency: the renderers read their prototypes every frame, so it applies live.</summary>
    private void SetTranslucency(bool on)
    {
        foreach (var e in _made)
        {
            if (!e.IsAlive) continue;
            if (e.Has<ScatterRenderer>())
                foreach (ref var p in e.Get<ScatterRenderer>().Prototypes.AsSpan()) Switch(ref p.Material, on);
            if (e.Has<FoliageLayer>())
                foreach (ref var p in e.Get<FoliageLayer>().Prototypes.AsSpan()) Switch(ref p.Prototype.Material, on);
        }

        // Off is a negative strength, which the renderer draws as none, so on again needs no copy of the dressing's.
        static void Switch(ref Material m, bool on) => m.Translucency = on ? MathF.Abs(m.Translucency) : -MathF.Abs(m.Translucency);
    }

    /// <summary>The developer panel's foliage placement: on the GPU where it can, or on the CPU.</summary>
    private void SetPlacement(bool gpu)
    {
        foreach (var e in _made)
            if (e.IsAlive && e.Has<FoliageLayer>()) e.Get<FoliageLayer>().Placement = gpu ? FoliagePlacement.Auto : FoliagePlacement.Cpu;
    }

    private void Dress()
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
        // By tag: after the editor's Stop, the last ones are back as new entities.
        _made.Clear();
        foreach (var chunk in World.Query<Transform3D>().WithTag<Drawn>().Chunks)
            foreach (var e in chunk.Entities) _made.Add(e);
        foreach (var e in _made) e.DeleteTree();
        _made.Clear();
        (_built, _generation, _translucent, _gpu) = (set, hunt.Generation, true, true);
        var models = Resources.Get<Models>();

        // The woods: rocks, stumps and logs as models in one scatter renderer; each tree is split into parts (trunk,
        // branches, foliage) drawn as meshes with materials, one scatter renderer per part over the same instances.
        var count = state.NoWoods ? 0 : set.Woods.Length;
        var prototypes = new ScatterPrototype[count];
        var parts = new Dictionary<string, ScatterPrototype[]>();
        for (var i = 0; i < count; i++)
        {
            var kind = set.Woods[i];
            if (kind.Model == null) continue;
            var name = Path.GetFileNameWithoutExtension(kind.Model);
            if (!kind.Plant)
            {
                // The model up close, its impostor beyond a third of the draw distance (the one-call LOD path).
                var model = ScatterPrototype.ForModel(models.Load(kind.Model), detailDistance: kind.DrawDistance * 0.35f, drawDistance: kind.DrawDistance,
                    shadowDistance: ShadowReach, name: name);
                prototypes[i] = model with { CastShadows = kind.CastShadows, FadeDistance = kind.FadeDistance };
                continue;
            }
            foreach (var part in LoadPlant(kind.Model))
            {
                if (!parts.TryGetValue(part.Group, out var list)) parts[part.Group] = list = new ScatterPrototype[count];
                var material = Leaves(part, kind.Translucency, kind.TranslucencyColor, kind.Thickness, kind.Wind);
                if (part.Group != "foliage") material.Wind.Flutter = 0f; // wood sways and bends; only leaves flutter
                var p = Distances(new ScatterPrototype { Name = $"{name} {part.Group}", Material = material, ShadowDistance = ShadowReach }, kind.DrawDistance, kind.FadeDistance, kind.CastShadows);
                // Branches are hidden in the crown far away: they stop at the middle distance; trunk and crown go on
                // to the lightest level, then billboards.
                var branches = part.Group == "branches";
                if (branches) (p.DrawDistance, p.FadeDistance) = (kind.MidDistance, 5f);
                p.Lod = new LodGroup
                {
                    Metric = LodMetric.Distance,
                    Level0 = new LodLevel(part.Levels[0], kind.DetailDistance),
                    Level1 = part.Levels.Length > 1 ? new LodLevel(part.Levels[1], kind.MidDistance) : default,
                    Level2 = part.Levels.Length > 2 && !branches ? new LodLevel(part.Levels[2], kind.FarDistance) : default,
                    Impostor = kind.Impostor && !branches,
                    ImpostorThreshold = kind.DrawDistance,
                    FadeBand = 0.1f,
                    Shadows = LodShadows.Coarsest, // the lightest level casts the shadows: most of a forest's shadow cost
                };
                list[i] = p;
            }
        }
        Add(woods, new ScatterRenderer(data, prototypes), "Woods (drawn)");
        foreach (var (group, list) in parts) Add(woods, new ScatterRenderer(data, list), $"Woods ({group})");

        var terrain = default(Entity);
        foreach (var chunk in World.Query<Terrain>().Chunks)
            if (chunk.Length > 0) terrain = chunk.Entities[0];
        if (!terrain.IsAlive || state.NoUndergrowth) return;
        foreach (var kind in set.Undergrowth)
        {
            if (kind.Model == null)
            {
                if (!_grass.IsValid) _grass = GrassClump(Resources.Get<Meshes>());
                AddLayer(terrain, kind, ScatterPrototype.ForMesh(_grass, new Material(kind.Tint)
                {
                    TwoSided = true, Roughness = 0.85f, Translucency = kind.Translucency, Thickness = kind.Thickness,
                }, kind.Name));
                continue;
            }
            // A plant with several parts (a sapling's stem and needles) is one layer per part over the same placement
            // (same rules and seed), with levels of detail when the plant file has them.
            foreach (var part in LoadPlant(kind.Model))
            {
                var prototype = ScatterPrototype.ForMesh(part.Levels[0], Leaves(part, kind.Translucency, Color.White, kind.Thickness, default), kind.Name);
                if (kind.DetailDistance > 0f && part.Levels.Length > 1)
                    prototype.Lod = new LodGroup
                    {
                        Metric = LodMetric.Distance,
                        Level0 = new LodLevel(part.Levels[0], kind.DetailDistance),
                        Level1 = new LodLevel(part.Levels[1], part.Levels.Length > 2 ? kind.MidDistance : kind.DrawDistance),
                        Level2 = part.Levels.Length > 2 ? new LodLevel(part.Levels[2], kind.DrawDistance) : default,
                        FadeBand = 0.1f,
                        Shadows = LodShadows.Coarsest,
                    };
                AddLayer(terrain, kind, prototype);
            }
        }
        App.Log.LogInformation("Wildwood: dressed the forest ({Woods} woods prototypes, {Parts} tree parts, {Layers} undergrowth layers)", count, parts.Count, set.Undergrowth.Length);
    }

    private void AddLayer(Entity terrain, in UndergrowthKind kind, ScatterPrototype prototype)
    {
        prototype.DrawDistance = kind.DrawDistance;
        prototype.FadeDistance = kind.FadeDistance;
        prototype.CastShadows = kind.CastShadows;
        prototype.ShadowDistance = kind.ShadowDistance;
        var foliage = new FoliagePrototype(prototype)
        {
            Stiffness = kind.Stiffness > 0f ? kind.Stiffness : 1f,
            BendHeight = kind.BendHeight, // one height for all of a plant's parts, so they bend together
            BladeWidth = kind.BladeWidth,
            RootOcclusion = kind.RootOcclusion,
            Wind = kind.Wind,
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
            DensityMap = kind.AreaSize.X > 0f && kind.AreaSize.Y > 0f ? Area(kind.AreaMin, kind.AreaSize) : null,
        }, new Name(kind.Name ?? "Undergrowth"));
        layer.AddTag<Drawn>();
        terrain.AddChild(layer); // a layer scatters on its parent's terrain
        _made.Add(layer);
    }

    /// <summary>A density map of 1 over the rectangle (and 0 outside it).</summary>
    private static FoliageDensityMap Area(Vector2 min, Vector2 size)
    {
        var map = new FoliageDensityMap(2, 2, min, size);
        map.Fill(static (_, _) => 1f);
        return map;
    }

    private void Add(Entity woods, ScatterRenderer renderer, string name)
    {
        var e = World.CreateEntity(new Transform3D(), renderer, new Name(name));
        e.AddTag<Drawn>();
        woods.AddChild(e);
        _made.Add(e);
    }

    private PlantPart[] LoadPlant(string path)
    {
        if (!_plants.TryGetValue(path, out var parts))
            _plants[path] = parts = Plants.Load(Resources.Get<AssetServer>(), Resources.Get<Meshes>(), Resources.Get<Textures>(), path);
        return parts;
    }

    private static ScatterPrototype Distances(ScatterPrototype p, float draw, float fade, bool shadows)
    {
        p.DrawDistance = draw;
        p.FadeDistance = fade;
        p.CastShadows = shadows;
        return p;
    }

    /// <summary>A plant part's material with the dressing's translucency (leaves only) and wind.</summary>
    private static Material Leaves(PlantPart part, float translucency, Color tint, float thickness, WindResponse wind)
    {
        var m = part.Material;
        if (part.Group == "foliage")
        {
            m.Translucency = translucency;
            m.TranslucencyColor = tint.A == 0 ? Color.White : tint;
            m.Thickness = thickness;
        }
        m.Wind = wind;
        return m;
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
