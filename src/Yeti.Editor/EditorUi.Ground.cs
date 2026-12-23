using System.Numerics;
using Yeti.Graphics;
using Yeti.Transforms;

namespace Yeti.Editor;

internal sealed partial class EditorUi
{
    /// <summary>How far above an object its ground is looked for first: a little, so that a roof over it doesn't count.</summary>
    private const float StepUp = 0.5f, Reach = 2000f;

    /// <summary>
    /// Puts every selected 3D object on the surface under it, each by its own foot: the lowest point of its mesh or model, else
    /// its origin. One that has nothing under it, being below the ground, comes up to it. One undo step.
    /// </summary>
    internal void DropToGround()
    {
        _state.RootMost(_rootMost, _labels);
        var moved = 0;
        _undo.AsOne(() =>
        {
            foreach (var entity in _rootMost)
            {
                if (!entity.Has<Transform3D>()) continue;
                var world = entity.ComputeWorldMatrix();
                var at = world.Translation;
                var foot = Foot(entity, world);
                if (!_picking.Surface(at with { Y = foot + StepUp }, -Vector3.UnitY, Reach, entity, out var ground)
                    && !_picking.Surface(at with { Y = foot + Reach }, -Vector3.UnitY, Reach * 2f, entity, out ground)) continue;
                var to = at + new Vector3(0, ground.Y - foot, 0);
                if (entity.Parent.IsAlive)
                {
                    if (!Matrix4x4.Invert(entity.Parent.ComputeWorldMatrix(), out var inverse)) continue;
                    to = Vector3.Transform(to, inverse);
                }
                _context.SetComponent(entity, entity.Get<Transform3D>() with { Position = to });
                moved++;
            }
        });
        _context.Status = moved == 0 ? "There is no ground under it" : moved == 1 ? "Dropped to the ground" : $"Dropped {moved} to the ground";
    }

    /// <summary>How high the lowest point of an object's own mesh or model is. A model that reaches a little below its origin stands on that.</summary>
    private float Foot(Entity entity, in Matrix4x4 world)
    {
        var origin = world.Translation.Y;
        if (entity.TryGet<ModelRenderer>(out var model)) return origin - _placement.LiftOf(model.Model) * new Vector3(world.M21, world.M22, world.M23).Length();
        if (!entity.TryGet<MeshRenderer>(out var mesh) || !_app.Resources.Get<Meshes>().TryGet(mesh.Mesh.Id, out var data, out _) || data.Vertices is not { Length: > 0 } vertices) return origin;
        var lowest = float.PositiveInfinity;
        for (var i = 0; i + 2 < vertices.Length; i += 3) lowest = MathF.Min(lowest, Vector3.Transform(new Vector3(vertices[i], vertices[i + 1], vertices[i + 2]), world).Y);
        return lowest;
    }
}
