using System.Numerics;
using Forest;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Interaction;
using Yeti.Physics3D;
using Yeti.Scatter;
using Yeti.Transforms;

/// <summary>
/// What the world looks like: lighting and fog, the forest's renderer (trees with three LODs, cutout leaves and an
/// impostor; rocks), trees near the player promoted to entities so they can fade, the campfire's flicker, the gear's
/// spin, the player's IK goals and fist trail, ragdolls for defeated enemies and sparks where hits land.
/// </summary>
static class Visuals
{
    public static void Add(App app, ClientState state)
    {
        app.OnStartup(a =>
        {
            var lighting = a.Resources.Get<Lighting>();
            lighting.UseDefaultLight = false; // the day cycle's sun goes dark at night; no stand-in light
            lighting.Fog = new Fog(Color.White, 70f, 330f); // its colour follows the sky's horizon (and the hour)
            lighting.GroundAmbient = new AmbientLight(new Color(90, 84, 70), 0.3f); // the day cycle drives both from here on
            lighting.Shadows = lighting.Shadows with { Distance = 70f, Cascades = 4, Resolution = 1024 };
            a.Resources.Get<Impostors>().Resolution = 256;
            // Full terrain detail out to 3 chunks (~190 m: the chunks are 64 m), so far trees sit on the hills as drawn.
            a.Resources.Get<TerrainRendering>().LodDistance = 3f;
        });
        var game = app.Resources.Get<ForestGame>();
        app.AddSystem(Phase.Update, new WoodsSystem(), SystemOrder.Default - 100);
        app.AddSystem(Phase.Update, new NearTreesSystem(game), SystemOrder.Default - 90);
        app.AddSystem(Phase.Update, new FlickerSystem());
        app.AddSystem(Phase.Update, new GearSpinSystem());
        app.AddSystem(Phase.Update, new PlayerAttachmentsSystem(game, state, app.Resources.Get<InteractionFinder>())); // before the animators pose (Late)
        app.AddSystem(Phase.FixedUpdate, new RagdollSystem(game));
        app.AddSystem(Phase.Update, new HitSparksSystem(app.Resources.Get<CombatFeed>()), SystemOrder.Late + 20);
    }
}

/// <summary>The forest's look: prototypes built procedurally (no art files), shared by the scatter renderer and the promoted trees.</summary>
sealed class ForestArt
{
    public ScatterPrototype Fir, Rock;
    public Material Bark;

    public static ForestArt Create(Meshes meshes, Textures textures)
    {
        var atlas = textures.Create(256, 128, TreeTexture());
        textures.SetFilter(atlas, TextureFilter.Bilinear);
        var bark = new Material(Color.White, atlas) { AlphaCutoff = 0.5f, TwoSided = true };
        return new ForestArt
        {
            Bark = bark,
            Fir = new ScatterPrototype
            {
                Name = "Fir",
                Material = bark,
                Lod = new LodGroup
                {
                    Level0 = new LodLevel(TreeMesh(meshes, 6, 14, 12, 4), 0.24f),
                    Level1 = new LodLevel(TreeMesh(meshes, 4, 8, 6, 1), 0.12f),
                    Level2 = new LodLevel(TreeMesh(meshes, 2, 3, 3, 1), 0.06f),
                    Impostor = true,
                    FadeBand = 0.15f,
                    Shadows = LodShadows.OneCoarser,
                },
            },
            Rock = new ScatterPrototype
            {
                Name = "Rock",
                Material = new Material(new Color(124, 120, 114)),
                DrawDistance = 180f,
                Lod = new LodGroup
                {
                    Level0 = new LodLevel(RockMesh(meshes, 14, 1), 0.06f),
                    Level1 = new LodLevel(RockMesh(meshes, 6, 1), 0.01f),
                    FadeBand = 0.25f,
                },
            },
        };
    }

    private static Color[] TreeTexture()
    {
        const int w = 256, h = 128;
        var pixels = new Color[w * h];
        var rng = new Random(7);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < 128; x++)
            {
                var v = (byte)(70 + 25 * MathF.Sin(x * 0.7f + MathF.Sin(y * 0.15f) * 2f) + rng.Next(18));
                pixels[y * w + x] = new Color(v, (byte)(v * 0.72f), (byte)(v * 0.5f));
            }
        for (var y = 0; y < h; y++)
            for (var x = 128; x < w; x++) pixels[y * w + x] = new Color(34, 80, 40, 0);
        for (var i = 0; i < 280; i++)
        {
            var cx = 128 + 8 + rng.Next(112);
            var cy = 6 + rng.Next(116);
            var rx = 3 + rng.Next(6);
            var ry = 2 + rng.Next(3);
            var shade = 0.65f + 0.5f * (float)rng.NextDouble();
            var leaf = new Color((byte)(28 * shade), (byte)(82 * shade), (byte)(42 * shade));
            for (var y = -ry; y <= ry; y++)
                for (var x = -rx; x <= rx; x++)
                {
                    if (x * x * ry * ry + y * y * rx * rx > rx * rx * ry * ry) continue;
                    int px = cx + x, py = cy + y;
                    if (px >= 128 && px < w && py >= 0 && py < h) pixels[py * w + px] = leaf;
                }
        }
        return pixels;
    }

    /// <summary>A fir: a tapered trunk and tiers of crossed leaf cards (the same construction as Sandbox3D's --forest).</summary>
    private static Mesh TreeMesh(Meshes meshes, int layers, int cards, int sides, int detail)
    {
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var indices = new List<int>();
        const float height = 9f;
        for (var i = 0; i <= sides; i++)
        {
            var a = MathF.Tau * i / sides;
            var dir = new Vector3(MathF.Cos(a), 0, MathF.Sin(a));
            positions.Add(dir * 0.28f);
            positions.Add(dir * 0.06f + new Vector3(0, height * 0.85f, 0));
            normals.Add(dir);
            normals.Add(dir);
            uvs.Add(new Vector2(0.5f * i / sides, 1f));
            uvs.Add(new Vector2(0.5f * i / sides, 0f));
            if (i == sides) continue;
            var b = i * 2;
            indices.AddRange([b, b + 1, b + 2, b + 1, b + 3, b + 2]);
        }
        for (var t = 0; t < layers; t++)
        {
            var bottom = 1.6f + t * (height - 2.4f) / layers;
            var top = Math.Min(height, bottom + (height - 1.2f) / layers * 1.9f);
            var half = 2.6f * (1f - (float)t / (layers + 0.5f));
            for (var c = 0; c < cards; c++)
            {
                var a = MathF.PI * c / cards + t * 0.4f;
                var across = new Vector3(MathF.Cos(a), 0, MathF.Sin(a)) * half;
                var first = positions.Count;
                for (var v = 0; v <= detail; v++)
                    for (var u = 0; u <= detail; u++)
                    {
                        float fu = (float)u / detail, fv = (float)v / detail;
                        var width = 1f - 0.85f * fv;
                        var along = across * ((fu * 2f - 1f) * width);
                        var droop = new Vector3(0, -0.35f * half * (fu - 0.5f) * (fu - 0.5f) * 4f * (1f - fv), 0);
                        var corner = along + new Vector3(0, bottom + (top - bottom) * fv, 0) + droop;
                        positions.Add(corner);
                        var outward = corner with { Y = 0 };
                        normals.Add(Vector3.Normalize(outward.LengthSquared() > 1e-4f ? outward + new Vector3(0, half * 0.8f, 0) : Vector3.UnitY));
                        uvs.Add(new Vector2(0.5f + 0.5f * fu, 1f - fv));
                    }
                for (var v = 0; v < detail; v++)
                    for (var u = 0; u < detail; u++)
                    {
                        int a0 = first + v * (detail + 1) + u, b0 = a0 + detail + 1;
                        indices.AddRange([a0, a0 + 1, b0 + 1, a0, b0 + 1, b0]);
                    }
            }
        }
        return meshes.Create(positions.ToArray(), normals.ToArray(), uvs.ToArray(), indices.ToArray());
    }

    private static Mesh RockMesh(Meshes meshes, int segments, float radius)
    {
        var rings = Math.Max(3, segments / 2);
        var positions = new List<Vector3>();
        var indices = new List<int>();
        for (var r = 0; r <= rings; r++)
        {
            var phi = MathF.PI * r / rings;
            for (var s = 0; s <= segments; s++)
            {
                var theta = MathF.Tau * (s % segments) / segments;
                var dir = new Vector3(MathF.Sin(phi) * MathF.Cos(theta), MathF.Cos(phi), MathF.Sin(phi) * MathF.Sin(theta));
                var bump = 1f + 0.18f * MathF.Sin(dir.X * 5f + 1f) * MathF.Cos(dir.Z * 4f) + 0.1f * MathF.Sin(dir.Y * 7f);
                positions.Add(dir * radius * bump * new Vector3(1.2f, 0.7f, 1f));
            }
        }
        for (var r = 0; r < rings; r++)
            for (var s = 0; s < segments; s++)
            {
                int a = r * (segments + 1) + s, b = a + segments + 1;
                indices.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        return meshes.Create(positions.ToArray(), [], [], indices.ToArray());
    }
}

/// <summary>
/// Gives the level's woods (the scene's <see cref="Woods"/> entity, which carries the colliders) a renderer: a separate
/// runtime entity, so the editor never saves the code-made meshes into the scene. Also follows a level reload.
/// </summary>
sealed class WoodsSystem : GameSystem
{
    private ForestArt? _art;
    private Entity _renderer;
    private ScatterAsset _drawn;

    protected override void OnUpdate()
    {
        var woods = default(Entity);
        foreach (var chunk in World.Query<Yeti.Physics3D.ScatterColliders>().WithTag<Woods>().Chunks)
            if (chunk.Length > 0) woods = chunk.Entities[0];
        if (!woods.IsAlive) return;
        var data = woods.Get<Yeti.Physics3D.ScatterColliders>().Data;
        if (_renderer.IsAlive && _drawn == data) return;
        _art ??= ForestArt.Create(Resources.Get<Meshes>(), Resources.Get<Textures>());
        Resources.Insert(_art);
        if (_renderer.IsAlive) _renderer.Delete();
        _drawn = data;
        _renderer = World.CreateEntity(new Transform3D(), new ScatterRenderer(data, _art.Fir, _art.Rock), new Name("Woods (drawn)"));
        _renderer.AddTag<Yeti.Scenes.Persistent>();
        if (data.TryGet(Resources.Get<AssetServer>(), out var set))
            App.Log.LogInformation("Forest: drawing {Count} trees and rocks in {Chunks} chunks", set.Count, set.Chunks.Count);
    }
}

/// <summary>
/// Scatter instances can't fade when they hide the player (the engine fades entities with a <see cref="CameraOccluder"/>
/// only). So the firs within <see cref="PromoteRadius"/> of the player are taken out of the scatter set and become
/// entities with the same LOD, a collider and an occluder; past <see cref="DemoteRadius"/> they go back. The scatter
/// set's chunks change, so its renderer and its colliders rebuild just those chunks. Client only: a server keeps every
/// tree in the set.
/// </summary>
sealed class NearTreesSystem(ForestGame game) : GameSystem
{
    public const float PromoteRadius = 22f, DemoteRadius = 30f;
    private readonly Dictionary<Entity, ScatterInstance> _promoted = [];
    private readonly List<ScatterInstance> _found = [];
    private readonly List<Entity> _gone = [];
    private float _timer;

    /// <summary>How many trees are entities now.</summary>
    public int Count => _promoted.Count;

    protected override void OnUpdate()
    {
        _timer -= Delta;
        if (_timer > 0f || !game.Player.IsAlive || !Resources.TryGet<ForestArt>(out var art)) return;
        _timer = 0.2f;
        var woods = default(Entity);
        foreach (var chunk in World.Query<Yeti.Physics3D.ScatterColliders>().WithTag<Woods>().Chunks)
            if (chunk.Length > 0) woods = chunk.Entities[0];
        if (!woods.IsAlive || !woods.Get<Yeti.Physics3D.ScatterColliders>().Data.TryGet(Resources.Get<AssetServer>(), out var data)) return;
        var at = game.Player.Get<Transform3D>().Position;

        _gone.Clear();
        foreach (var (entity, instance) in _promoted)
        {
            var d = instance.Position - at;
            if (d.X * d.X + d.Z * d.Z > DemoteRadius * DemoteRadius || !entity.IsAlive) _gone.Add(entity);
        }
        foreach (var entity in _gone)
        {
            data.Add(_promoted[entity]);
            if (entity.IsAlive) entity.Delete();
            _promoted.Remove(entity);
        }

        _found.Clear();
        foreach (var instance in data.Near(at, PromoteRadius))
            if (instance.Prototype == ForestScatter.Fir) _found.Add(instance);
        foreach (var instance in _found)
        {
            data.Remove(instance);
            var s = instance.Scale;
            var tree = World.CreateEntity(new Transform3D(instance.Position, instance.Rotation, new Vector3(s)),
                // Cut away entirely when in the way: a half-dithered crown right in front of the lens covers the screen in grain.
                new MeshRenderer(art.Fir.Lod.Level0.Mesh, art.Bark), art.Fir.Lod, new CameraOccluder { BlockingOpacity = 0f });
            tree.Add(RigidBody3D.Static);
            tree.Add(Collider3D.Capsule(0.3f * s, 7f * s, new Vector3(0, 3.5f * s, 0)) with { Category = ForestPlugin.TreeCategory });
            tree.AddTag<Yeti.Scenes.Persistent>();
            _promoted.Add(tree, instance);
        }
    }
}

/// <summary>The campfire's light flickers around its <see cref="Forest.Campfire.Intensity"/>.</summary>
sealed class FlickerSystem : QuerySystem<PointLight, Forest.Campfire>
{
    protected override void OnUpdate()
    {
        var t = (float)App.Time.Elapsed;
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var n = 0.5f * MathF.Sin(t * 13f) + 0.3f * MathF.Sin(t * 23f + 1.3f) + 0.2f * MathF.Sin(t * 41f + 0.4f);
                chunk.Span1[i].Intensity = chunk.Span2[i].Intensity * (0.86f + 0.12f * n);
            }
    }
}

/// <summary>The golden gear turns slowly and bobs.</summary>
sealed class GearSpinSystem : QuerySystem<Transform3D, GearPickup>
{
    protected override void OnUpdate()
    {
        var t = (float)App.Time.Elapsed;
        foreach (var chunk in Query.Chunks)
            foreach (ref var transform in chunk.Span1)
                transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, t * 1.4f);
    }
}

/// <summary>
/// The player's client-side extras, (re)made whenever the player entity changes (startup, a loaded save): the head
/// looks at the interactable in reach (<see cref="LookAtIK"/>), the feet stand on the terrain (<see cref="TwoBoneIK"/>
/// with foot placement, off in the air and while down), and the right fist leaves a trail while punching.
/// </summary>
sealed class PlayerAttachmentsSystem(ForestGame game, ClientState state, InteractionFinder finder) : GameSystem
{
    private Entity _look, _left, _right, _trail;

    protected override void OnUpdate()
    {
        var player = game.Player;
        if (player != state.AttachedPlayer)
        {
            foreach (var e in (ReadOnlySpan<Entity>)[_look, _left, _right, _trail])
                if (e.IsAlive) e.Delete();
            _look = _left = _right = _trail = default;
            state.AttachedPlayer = player;
            if (!player.IsAlive) return;
            _look = World.CreateEntity(new LookAtIK(player, "Head") { ChainLength = 2, MaxAngle = 55f, Weight = 0f });
            _left = World.CreateEntity(Foot(player, "L"));
            _right = World.CreateEntity(Foot(player, "R"));
        }
        if (!player.IsAlive) return;

        // Look at what E would use, eased.
        var ease = 1f - MathF.Exp(-8f * Delta);
        ref var look = ref _look.Get<LookAtIK>();
        if (game.Talk == null && finder.TryFind(player, out var target, out var interactable))
        {
            var point = Vector3.Transform(interactable.Offset, target.ComputeWorldMatrix());
            look.Target = look.Weight < 0.01f ? point : Vector3.Lerp(look.Target, point, ease);
            look.Weight += (1f - look.Weight) * ease;
        }
        else if (game.Talk != null && game.Npc.IsAlive)
        {
            var point = game.Npc.WorldPosition() + new Vector3(0, 1.4f, 0);
            look.Target = look.Weight < 0.01f ? point : Vector3.Lerp(look.Target, point, ease);
            look.Weight += (1f - look.Weight) * ease;
        }
        else look.Weight += (0f - look.Weight) * ease;

        // Feet on the ground only while standing on it.
        var grounded = player.TryGet<CharacterControllerState3D>(out var s) && s.IsGrounded && player.Get<Health>().Current > 0f;
        var footEase = 1f - MathF.Exp(-(grounded ? 10f : 30f) * Delta);
        foreach (var foot in (ReadOnlySpan<Entity>)[_left, _right])
        {
            ref var goal = ref foot.Get<TwoBoneIK>();
            goal.Weight += ((grounded ? 1f : 0f) - goal.Weight) * footEase;
        }

        // The fist's trail, made once the model is posed (its offset is in the bone's own, scaled space).
        if (!_trail.IsAlive && Resources.Get<Animators>().TryGetBoneLocalMatrix(player, "Palm2.R", out var bone))
        {
            var boneScale = MathF.Max(new Vector3(bone.M21, bone.M22, bone.M23).Length(), 1e-4f);
            _trail = World.CreateEntity(Trail.Blade(player, "Palm2.R", Vector3.Zero, new Vector3(0, 0.5f / boneScale, 0)) with
            {
                Lifetime = 0.25f,
                Blend = ParticleBlend.Additive,
                ColorOverLength = ColorGradient.Linear(new Color(150, 220, 255, 200), new Color(40, 90, 255, 0)),
                WidthOverLength = ParticleCurve.Linear(1f, 0.2f),
                Emitting = false,
            });
        }
        if (_trail.IsAlive) _trail.Get<Trail>().Emitting = player.Get<Forest.Player>().AttackLeft > 0.15f;
    }

    private static TwoBoneIK Foot(Entity player, string side) => new(player, "Foot." + side)
    {
        MidBone = "LowerLeg." + side, RootBone = "UpperLeg." + side, PlaceOnGround = true, KeepEndRotation = true, Weight = 0f,
    };
}

/// <summary>A defeated enemy falls as a ragdoll, pushed away from the player (a client effect; the server only knows it's defeated).</summary>
sealed class RagdollSystem(ForestGame game) : QuerySystem<Transform3D, Forest.Enemy>
{
    private readonly List<Entity> _new = [];
    private readonly HashSet<Entity> _done = [];

    /// <summary>The robot's bodies (its feet hang off the root bone, so they hang from the shins here).</summary>
    public static readonly RagdollProfile Profile = new()
    {
        TotalMass = 60f,
        Mask = ~(ForestPlugin.CharacterCategory | ForestPlugin.TreeCategory),
        FollowRoot = false,
        Bones =
        [
            new RagdollBone("Hips") { Tail = "Abdomen", Radius = 0.16f },
            new RagdollBone("Abdomen") { Tail = "Torso", Radius = 0.15f },
            new RagdollBone("Torso") { Tail = "Neck", Radius = 0.2f },
            new RagdollBone("Head") { Shape = RagdollShape.Sphere, Radius = 0.15f, Length = 0.3f, MaxSwing = 30f },
            new RagdollBone("UpperArm.L") { Radius = 0.07f },
            new RagdollBone("LowerArm.L") { Radius = 0.07f, MaxSwing = 60f, MinAngle = -10f, MaxAngle = 10f },
            new RagdollBone("UpperArm.R") { Radius = 0.07f },
            new RagdollBone("LowerArm.R") { Radius = 0.07f, MaxSwing = 60f, MinAngle = -10f, MaxAngle = 10f },
            new RagdollBone("UpperLeg.L") { Parent = "Hips", Radius = 0.09f },
            new RagdollBone("LowerLeg.L") { Tail = "Foot.L", Radius = 0.08f, MaxSwing = 60f, MinAngle = -10f, MaxAngle = 10f },
            new RagdollBone("Foot.L") { Parent = "LowerLeg.L", Shape = RagdollShape.Sphere, Radius = 0.08f, Length = 0.12f, MaxSwing = 20f },
            new RagdollBone("UpperLeg.R") { Parent = "Hips", Radius = 0.09f },
            new RagdollBone("LowerLeg.R") { Tail = "Foot.R", Radius = 0.08f, MaxSwing = 60f, MinAngle = -10f, MaxAngle = 10f },
            new RagdollBone("Foot.R") { Parent = "LowerLeg.R", Shape = RagdollShape.Sphere, Radius = 0.08f, Length = 0.12f, MaxSwing = 20f },
        ],
    };

    protected override void OnUpdate()
    {
        _new.Clear();
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var e = chunk.Entities[i];
                if (e.HasTag<Defeated>() && !_done.Contains(e)) _new.Add(e);
            }
        if (_new.Count == 0) return;
        var ragdolls = Resources.Get<Ragdolls>();
        var animators = Resources.Get<Animators>();
        foreach (var enemy in _new)
        {
            if (animators.BoneCount(enemy) == 0) continue; // not posed yet: try again next step
            _done.Add(enemy);
            var at = enemy.Get<Transform3D>().Position;
            var from = game.Player.IsAlive ? game.Player.Get<Transform3D>().Position : at - Vector3.UnitZ;
            var push = Vector3.Normalize((at - from) with { Y = 0 } + new Vector3(0, 0.001f, 0));
            var chest = at + new Vector3(0, 1.3f, 0);
            if (!ragdolls.Activate(enemy, push * 120f + new Vector3(0, 40f, 0), chest, Profile, blendIn: 0.05f))
                App.Log.LogWarning("Forest: no ragdoll for {Enemy}", enemy);
        }
        _done.RemoveWhere(e => !e.IsAlive);
    }
}

/// <summary>A burst of sparks where each hit lands (the combat feed, read once per frame).</summary>
sealed class HitSparksSystem(CombatFeed feed) : GameSystem
{
    private Entity _sparks;
    private long _seen;

    protected override void OnAttach()
    {
        _sparks = World.CreateEntity(new Transform3D(), new ParticleEmitter
        {
            PlayOnStart = false, Loop = false, Rate = 0, MaxParticles = 300, Shape = ParticleShape.Sphere, Radius = 0.08f,
            Speed = new ParticleRange(2f, 5f), Lifetime = new ParticleRange(0.2f, 0.45f), Size = new ParticleRange(0.05f, 0.12f),
            Gravity = new Vector3(0, -9f, 0), Drag = 1f,
            ColorOverLifetime = ColorGradient.Three(new Color(255, 250, 210), new Color(255, 170, 60), 0.4f, new Color(220, 60, 20, 0)),
            Look = ParticleLook.Soft, Blend = ParticleBlend.Additive,
        });
        _sparks.AddTag<Yeti.Scenes.Persistent>();
    }

    protected override void OnUpdate()
    {
        var particles = Resources.Get<Particles>();
        for (; _seen < feed.Count; _seen++)
            if (feed.TryGet(_seen, out var hit)) particles.Emit(_sparks, hit.Critical ? 40 : 18, hit.Point);
    }
}
