using System.Numerics;
using Yeti.Assets;
using Yeti.Editor;
using Yeti.Gameplay;
using Yeti.Graphics;
using Yeti.Physics3D;

namespace Yeti.EditorApp;

/// <summary>
/// Makes things to bump into from what they look like: <b>Edit &gt; Make Solid</b> for the selected objects, and the Scatter panel's
/// <b>Make Solid</b> for a set of trees and rocks. Needs the 3D physics package.
/// </summary>
internal static class SolidShapes
{
    public static void Register(App app, EditorExtensions extensions)
    {
        extensions.AddMenuItem("Edit/Make Solid", MakeSolid, enabled: static c => c.Viewport.Is3D && c.State.Selected.IsAlive && HasPhysics(c.App),
            tooltip: "Gives the selected objects and what is under them a collider like their mesh or model, so that characters stand on them and bump into them. Needs the 3D physics package.");
        app.OnStartup(a => // the project's packages are in by then
        {
            if (HasPhysics(a)) extensions.MakeScatterSolid = MakeSolid;
        });
    }

    private static bool HasPhysics(App app) => app.Resources.TryGet<PhysicsWorld3D>(out _);

    /// <summary>Colliders for every mesh and model of the selection that has none, as one undo step.</summary>
    internal static void MakeSolid(EditorContext context)
    {
        var made = 0;
        context.AsOneStep(() =>
        {
            foreach (var entity in context.State.Selection.ToArray()) Add(entity);
        });
        context.SetStatus(made switch { 0 => "Nothing to make solid: it needs a mesh or a model, and no collider yet", 1 => "Made it solid", _ => $"Made {made} objects solid" });

        void Add(Entity entity)
        {
            if (context.IsReadOnly(entity) || entity.Has<CharacterController3D>()) return; // a character's body is its controller
            if (!entity.Has<Collider3D>() && StartingPoints.ColliderOf(context.App, entity) is { } collider)
            {
                context.SetComponent(entity, collider);
                if (!entity.Has<RigidBody3D>()) context.SetComponent(entity, RigidBody3D.Static);
                made++;
            }
            foreach (var child in entity.Children.ToArray()) Add(child);
        }
    }

    /// <summary>Colliders for a scatter set, one for each of its models, near the players.</summary>
    internal static void MakeSolid(EditorContext context, Entity field)
    {
        var renderer = field.Get<ScatterRenderer>();
        var assets = context.App.Resources.Get<AssetServer>();
        var shapes = new List<Collider3D>();
        var said = new List<string>();
        foreach (var prototype in renderer.Prototypes ?? [])
        {
            var shape = PathOf(assets, prototype) is { } path && Load(assets, path) is { } mesh ? Fit(mesh.Vertices, mesh.Indices) : default;
            shapes.Add(shape);
            said.Add($"{prototype.Name}: {Describe(shape)}");
        }
        context.AsOneStep(() =>
        {
            var colliders = field.TryGet<ScatterColliders>(out var now) ? now : new ScatterColliders();
            context.SetComponent(field, colliders with { Data = renderer.Data, Prototypes = [.. shapes] });
            foreach (var player in StartingPoints.Find<PlayerControl>(context.App.World))
                if (!player.HasTag<ScatterFocus>() && !context.IsReadOnly(player)) context.UndoStack.Execute(new AddComponentCommand(player, ComponentInfo.For(typeof(ScatterFocus))!, null));
        });
        context.SetStatus("Solid now. " + string.Join(", ", said));
    }

    private static string Describe(in Collider3D shape) => shape.Shape switch
    {
        Shape3D.Capsule => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"a post {shape.Radius * 2f:0.0} m thick"),
        Shape3D.Sphere when shape.Radius > 0f => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"a ball of {shape.Radius * 2f:0.0} m"),
        Shape3D.Box when shape.Size != Vector3.Zero => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"a box of {shape.Size.X:0.0} x {shape.Size.Y:0.0} x {shape.Size.Z:0.0} m"),
        _ => "nothing (no model file)",
    };

    private static string? PathOf(AssetServer assets, in ScatterPrototype prototype)
    {
        var level = prototype.Lod.Level0;
        var path = level.Model.IsValid ? assets.GetPath(level.Model.Id) : null;
        return path is null || path.StartsWith("yeti:", StringComparison.Ordinal) ? null : path;
    }

    private static CollisionMeshData? Load(AssetServer assets, string path)
    {
        try
        {
            var mesh = CollisionMesh.LoadNow(assets, path);
            var found = assets.TryGet<CollisionMeshData>(mesh.Id, out var data) ? data : null;
            assets.Release(mesh.Id);
            return found;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// A simple shape for a model that stands on the ground: for something tall that is thin at its foot, a post as thick as that
    /// (a tree's trunk); for something about as wide as high, a ball; else a box.
    /// </summary>
    internal static Collider3D Fit(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices)
    {
        if (vertices.Length == 0) return default;
        var (min, max) = (new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));
        foreach (var v in vertices) (min, max) = (Vector3.Min(min, v), Vector3.Max(max, v));
        var size = max - min;
        var middle = (min + max) * 0.5f;
        var half = MathF.Max(size.X, size.Z) * 0.5f;
        if (size.Y > half * 1.6f)
        {
            // How thick it is just above the ground. A ball is already half as wide as its middle there.
            var (low, high) = (new Vector2(float.PositiveInfinity), new Vector2(float.NegativeInfinity));
            foreach (var share in (ReadOnlySpan<float>)[0.05f, 0.07f]) Slice(vertices, indices, min.Y + size.Y * share, ref low, ref high);
            var thick = MathF.Max(high.X - low.X, high.Y - low.Y) * 0.5f;
            if (thick > 0f && thick < half * 0.35f)
            {
                var height = size.Y * 0.8f; // the top bends away
                var foot = (low + high) * 0.5f;
                return Collider3D.Capsule(Round(thick), Round(height), new Vector3(Round(foot.X), Round(min.Y + height * 0.5f), Round(foot.Y)));
            }
        }
        if (MathF.Max(size.X, MathF.Max(size.Y, size.Z)) < 2.2f * MathF.Min(size.X, MathF.Min(size.Y, size.Z)))
            return Collider3D.Sphere(Round((size.X + size.Y + size.Z) / 6f), new Vector3(Round(middle.X), Round(middle.Y), Round(middle.Z)));
        return Collider3D.Box(new Vector3(Round(size.X), Round(size.Y), Round(size.Z)), new Vector3(Round(middle.X), Round(middle.Y), Round(middle.Z)));
    }

    /// <summary>Widens a rectangle (X and Z) by where triangles cross a height.</summary>
    private static void Slice(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices, float y, ref Vector2 low, ref Vector2 high)
    {
        for (var i = 0; i + 2 < indices.Length; i += 3)
            for (var side = 0; side < 3; side++)
            {
                var (a, b) = (vertices[indices[i + side]], vertices[indices[i + (side + 1) % 3]]);
                if ((a.Y < y) == (b.Y < y)) continue;
                var at = Vector3.Lerp(a, b, (y - a.Y) / (b.Y - a.Y));
                (low, high) = (Vector2.Min(low, new Vector2(at.X, at.Z)), Vector2.Max(high, new Vector2(at.X, at.Z)));
            }
    }

    private static float Round(float value) => MathF.Round(value, 2) + 0f;
}
