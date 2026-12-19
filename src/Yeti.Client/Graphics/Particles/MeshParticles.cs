using System.Numerics;
using Raylib_cs;
using RlMaterial = Raylib_cs.Material;

namespace Yeti.Graphics;

/// <summary>
/// Draws 3D <see cref="ParticleEmitter"/>s that have a <see cref="ParticleEmitter.Mesh"/>: every live particle becomes one
/// instance of the mesh (scaled, spun around its axis, tinted), drawn with the lit shader in one instanced draw per
/// emitter (D-054), in the opaque pass (or the transparent pass for a see-through material), optionally casting shadows.
/// </summary>
internal sealed unsafe class MeshParticleKind3D : RenderableKind3D<MeshParticleKind3D.Item>
{
    internal struct Item
    {
        public ParticlePool Pool;
    }

    private Particles _particles = null!;
    private Meshes _meshes = null!;
    private Textures _textures = null!;
    private LitShader _shader = null!;
    private InstanceData[] _instances = new InstanceData[256];

    public override void Attach(App app, LitShader shader)
    {
        _particles = app.Resources.Get<Particles>();
        _meshes = app.Resources.Get<Meshes>();
        _textures = app.Resources.Get<Textures>();
        _shader = shader;
    }

    public override void Gather(RenderQueue3D queue)
    {
        ClearPayload();
        foreach (var pool in _particles.Pools)
        {
            ref readonly var config = ref pool.Config;
            if (!pool.Is3D || pool.Count == 0 || !config.Mesh.IsValid || config.MeshMaterial.Albedo.A == 0) continue;
            if (!_meshes.TryGet(config.Mesh.Id, out _, out var bounds)) continue;
            var (center, radius) = Bounds(pool, bounds.Radius + bounds.Center.Length());
            var payload = AddPayload(new Item { Pool = pool });
            var batch = ((ulong)((uint)config.MeshMaterial.Shader.Id & 0xFF) << 48) | ((ulong)((uint)config.MeshMaterial.Texture.Id & 0xFFF) << 36)
                        | ((ulong)((uint)config.Mesh.Id & 0xFFFFF) << 16);
            queue.Add(Id, payload, pool.Order.Layer, batch, config.MeshMaterial.IsTransparent, center, radius, config.MeshCastShadows);
        }
    }

    /// <summary>The emitter's bounding sphere with every particle's mesh in it: the particle bounds grown by the mesh's reach.</summary>
    internal static (Vector3 Center, float Radius) Bounds(ParticlePool pool, float meshReach)
    {
        var center = (pool.Min + pool.Max) * 0.5f;
        // Pool bounds hold each particle's half size; a mesh reaches meshReach × its size from the particle.
        var half = (pool.Max - pool.Min).Length() * 0.5f;
        var radius = half * MathF.Max(1f, meshReach * 2f);
        if (pool.Config.Space == ParticleSpace.Local)
        {
            radius *= RenderQueue3D.MaxScale(pool.Matrix);
            center = Vector3.Transform(center, pool.Matrix);
        }
        return (center, radius);
    }

    /// <summary>
    /// Fills <paramref name="output"/> with one instance per live particle of <paramref name="pool"/> (world matrix: size,
    /// spin around its axis, position, then the emitter's matrix for local space; color: material albedo × tint × color
    /// and alpha over lifetime). Returns the count written. Allocates nothing.
    /// </summary>
#pragma warning disable CA1517 // false positive: the loop writes output[n]'s fields
    internal static int BuildInstances(ParticlePool pool, Span<InstanceData> output)
#pragma warning restore CA1517
    {
        ref readonly var config = ref pool.Config;
        var local = config.Space == ParticleSpace.Local;
        var albedo = config.MeshMaterial.Albedo;
        var tint = new Vector4(config.Tint.R * albedo.R, config.Tint.G * albedo.G, config.Tint.B * albedo.B, config.Tint.A * albedo.A) * (1f / (255f * 255f));
        var n = 0;
        for (var i = 0; i < pool.Count && n < output.Length; i++)
        {
            ref readonly var p = ref pool.Items[i];
            var t = p.Age / p.Life;
            var size = p.Size * config.SizeOverLifetime.Evaluate(t);
            if (!(size > 0f)) continue;
            var color = tint * config.ColorOverLifetime.Evaluate(t);
            color.W *= config.AlphaOverLifetime.Evaluate(t);
            var world = Matrix4x4.CreateFromAxisAngle(p.Axis, p.Rotation);
            world.M11 *= size; world.M12 *= size; world.M13 *= size;
            world.M21 *= size; world.M22 *= size; world.M23 *= size;
            world.M31 *= size; world.M32 *= size; world.M33 *= size;
            world.Translation = p.Position;
            if (local) world *= pool.Matrix;
            output[n].World = world;
            output[n].Color = InstanceData.Pack(new Color(ToByte(color.X), ToByte(color.Y), ToByte(color.Z), ToByte(color.W)));
            output[n].BoneOffset = 0;
            n++;
        }
        return n;
    }

    private static byte ToByte(float v) => (byte)(Math.Clamp(v, 0f, 1f) * 255f + 0.5f);

    private int Build(ParticlePool pool)
    {
        if (_instances.Length < pool.Count) _instances = new InstanceData[Math.Max(pool.Count, _instances.Length * 2)];
        return BuildInstances(pool, _instances);
    }

    /// <inheritdoc />
    public override bool UsesDevice => true; // M19 S7d: instanced through MeshDraw, lit and in shadow atlases

    public override void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        foreach (ref readonly var item in run)
        {
            var pool = Payload(item.Payload).Pool;
            ref readonly var config = ref pool.Config;
            if (!_meshes.TryGet(config.Mesh.Id, out var mesh, out _)) continue;
            var n = Build(pool);
            if (n == 0) continue;
            ref readonly var m = ref config.MeshMaterial;
            var texture = m.Texture.IsValid ? _textures.Resolve(m.Texture.Id) : default;
            var program = _shader.Resolve(m.Shader);
            program.SetSurface(m.Emissive, m.Unlit, true, m.AlphaCutoff);
            var cull = m.TwoSided && !_shader.MeshDraw.Active; // on the device it is the pipeline's culling (M19 S7d)
            if (cull) Renderer3D.SetTwoSided(true);
            var material = _shader.Material(program, Raylib_cs.Color.White, texture);
            var bound = _shader.ApplyUniforms(program, m.Uniforms, ref material);
            Instanced(mesh, material, program.Program, program.CanInstance, n, m.TwoSided);
            if (bound != 0) _shader.ClearUniformTextures(bound);
            if (cull) Renderer3D.SetTwoSided(false);
        }
    }

    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run, RlMaterial depth)
    {
        foreach (ref readonly var item in run)
        {
            var pool = Payload(item.Payload).Pool;
            ref readonly var config = ref pool.Config;
            if (!_meshes.TryGet(config.Mesh.Id, out var mesh, out _)) continue;
            var n = Build(pool);
            if (n == 0) continue;
            ref readonly var m = ref config.MeshMaterial;
            var program = _shader.Depth.Resolve(m.Shader);
            var material = _shader.Depth.Material(program, m.Uniforms);
            if (m.AlphaCutoff > 0)
            {
                var texture = m.Texture.IsValid ? _textures.Resolve(m.Texture.Id) : default;
                material = _shader.Depth.CutoutMaterial(ref program, m.AlphaCutoff, texture, m.Albedo.A);
            }
            var cull = m.TwoSided && !_shader.MeshDraw.Active; // in an atlas on the device it is the pipeline's culling (M19 S7d)
            if (cull) Renderer3D.SetTwoSided(true);
            Instanced(mesh, material, program.Program, program.CanInstance, n, m.TwoSided);
            if (cull) Renderer3D.SetTwoSided(false);
        }
    }

    private void Instanced(in Raylib_cs.Mesh mesh, RlMaterial material, GpuProgram program, bool canInstance, int count, bool twoSided)
    {
        var items = _instances.AsSpan(0, count);
        var draws = _shader.MeshDraw;
        if (draws.Active && GpuInterop.TryGet(mesh.VaoId, out var gpu))
        {
            // M19 S7d: on the device, as LodDraw.Instanced, but every particle draws (no crossfade) with its full tint.
            Span<Yeti.Backend.TextureBinding> textures = stackalloc Yeti.Backend.TextureBinding[MeshDraw.MaterialMaps];
            var original = material.Maps[(int)MaterialMapIndex.Albedo].Color;
            var n = MeshDraw.MaterialBindings(material, canInstance ? MeshDraw.InstancedMaps : MeshDraw.MaterialMaps, textures);
            if (n >= 0)
            {
                if (canInstance)
                {
                    _shader.Stats.InstancedDraws += draws.DrawInstanced(gpu, program, new Color(original.R, original.G, original.B, original.A), textures[..n],
                        twoSided, items, _shader.Instancing.MaxInstancesPerDraw);
                    _shader.Stats.Instances += count;
                    return;
                }
                foreach (ref readonly var item in items)
                {
                    var c = item.Color;
                    var tint = ModelRendererKind.Multiply(original, new Color((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24)));
                    draws.Draw(gpu, program, Matrix4x4.Transpose(item.World), new Color(tint.R, tint.G, tint.B, tint.A), textures[..n], twoSided);
                    _shader.Stats.MeshDraws++;
                }
                return;
            }
            if (twoSided) Renderer3D.SetTwoSided(true); // a texture the device doesn't know: raylib draws it
            InstancedRaylib(mesh, material, program, canInstance, items);
            if (twoSided) Renderer3D.SetTwoSided(false);
            return;
        }
        InstancedRaylib(mesh, material, program, canInstance, items);
    }

    private void InstancedRaylib(in Raylib_cs.Mesh mesh, RlMaterial material, GpuProgram program, bool canInstance, Span<InstanceData> items)
    {
        MeshDraw.ToRaylib();
        var count = items.Length;
        if (canInstance)
        {
            var max = _shader.Instancing.MaxInstancesPerDraw;
            for (var start = 0; start < count; start += max)
            {
                var slice = items.Slice(start, Math.Min(max, count - start));
                _shader.Instancer.Draw(mesh, material, program, slice);
                _shader.Stats.InstancedDraws++;
                _shader.Stats.Instances += slice.Length;
            }
            return;
        }
        // A custom shader without the instancing attributes: one draw per particle.
        ref var map = ref material.Maps[(int)MaterialMapIndex.Albedo];
        var original = map.Color;
        foreach (ref readonly var item in items)
        {
            var c = item.Color;
            map.Color = ModelRendererKind.Multiply(original, new Color((byte)c, (byte)(c >> 8), (byte)(c >> 16), (byte)(c >> 24)));
            Raylib.DrawMesh(mesh, material, Matrix4x4.Transpose(item.World));
            _shader.Stats.MeshDraws++;
        }
        map.Color = original;
    }
}
