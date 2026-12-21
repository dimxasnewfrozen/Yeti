using System.Numerics;

namespace Yeti.Graphics;

/// <summary>
/// Simulates and draws the GPU particle emitters (M22 S6, <see cref="GpuParticles"/>): the simulation is recorded once
/// per frame when the 3D renderables are gathered (outside any pass), the alpha sort once per camera before its passes
/// (<see cref="PrepareView"/>), and each emitter draws as an item of the transparent pass, like
/// <see cref="ParticleKind3D"/>'s billboards: depth-tested, not writing depth, lit and fogged the same way.
/// </summary>
internal sealed class GpuParticleKind3D(ParticleRenderer renderer) : RenderableKind3D<GpuParticleKind3D.Item>
{
    internal struct Item
    {
        public ParticlePool Pool;
    }

    private Particles _particles = null!;
    private Lighting _lighting = null!;
    private LitShader _shader = null!;
    private bool _simulated;
    private readonly int[] _points = new int[GpuParticleSettings.MaxLightsPerEmitter], _spots = new int[GpuParticleSettings.MaxLightsPerEmitter];
    private readonly float[] _scores = new float[GpuParticleSettings.MaxLightsPerEmitter];

    /// <summary>The frame's gathered lights, for <see cref="ParticleLighting.Lit"/> emitters (set by the client plugin).</summary>
    public Renderer3D? Lights { get; set; }

    public override void Attach(App app, LitShader shader)
    {
        _shader = shader;
        _particles = app.Resources.Get<Particles>();
        _lighting = app.Resources.Get<Lighting>();
        renderer.Attach(app);
    }

    public override void Gather(RenderQueue3D queue)
    {
        ClearPayload();
        _simulated = false;
        if (_particles.GpuSim is not { } gpu || GpuInterop.Commands(gpu.DeviceSource()) is not { } cmd) return;
        _simulated = gpu.Simulate(cmd);
        if (!_simulated) return;
        foreach (var pool in _particles.Pools)
        {
            if (pool.GpuSlot < 0 || pool.Count == 0) continue;
            var center = (pool.Min + pool.Max) * 0.5f;
            var radius = (pool.Max - pool.Min).Length() * 0.5f;
            if (pool.Config.Space == ParticleSpace.Local)
            {
                radius *= RenderQueue3D.MaxScale(pool.Matrix);
                center = Vector3.Transform(center, pool.Matrix);
            }
            var payload = AddPayload(new Item { Pool = pool });
            queue.Add(Id, payload, pool.Order.Layer, 0, transparent: true, center, radius);
        }
    }

    public override void PrepareView(in CameraView view)
    {
        if (!_simulated || _particles.GpuSim is not { SortWanted: true } gpu || GpuInterop.Commands(gpu.DeviceSource()) is not { } cmd) return;
        gpu.Sort(cmd, view.Position, view.Forward);
    }

    /// <summary>Particles cast no shadows.</summary>
    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run) { }

    public override void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        // M23b B4: particles shade at their own rate (VariableRateShading.ParticleRate; nothing unless the camera runs VRS).
        var draws = _shader.MeshDraw;
        draws.SetDrawShadingRate(draws.ParticleShadingRate);
        try
        {
            DrawParticles(run);
        }
        finally
        {
            draws.ResetDrawShadingRate();
        }
    }

    private void DrawParticles(ReadOnlySpan<RenderItem3D> run)
    {
        var meshes = _shader.MeshDraw;
        if (!meshes.Active || _particles.GpuSim is not { } gpu || gpu.DeviceSource() is not { } device) return;
        // The camera's axes from its view (raylib order): rows are its right, up and back axes (see ParticleKind3D).
        var view = meshes.View.View;
        var right = new Vector3(view.M11, view.M12, view.M13);
        var up = new Vector3(view.M21, view.M22, view.M23);
        var eye = Matrix4x4.Invert(Matrix4x4.Transpose(view), out var inverse) ? inverse.Translation : Vector3.Zero;
        var drew = false;
        foreach (ref readonly var item in run)
        {
            var pool = Payload(item.Payload).Pool;
            var texture = renderer.TextureFor(pool.Config);
            if (!texture.IsValid) continue;
            var lighting = Prepare(pool, out var points, out var spots);
            drew |= gpu.Draw(meshes, pool, texture.Handle, right, up, eye, lighting, Lights, _points.AsSpan(0, points), _spots.AsSpan(0, spots));
        }
        if (drew) gpu.CaptureDepth(device, meshes);
    }

    /// <summary>The emitter's light and fog, as <see cref="ParticleLights.Prepare(ParticleLighting, Vector3, float, Renderer3D?, int)"/> picks them.</summary>
    private GpuParticles.DrawLighting Prepare(ParticlePool pool, out int points, out int spots)
    {
        points = spots = 0;
        var mode = pool.Config.Lighting;
        var result = new GpuParticles.DrawLighting
        {
            Lit = (mode & ParticleLighting.Lit) != 0,
            // M22 S8: the camera's volumetric fog (read in the shader), else the distance fog.
            Fogged = (mode & ParticleLighting.Fog) != 0 && (_lighting.Fog.HasValue || Lights is { ViewFogged: true }),
        };
        if (result.Fogged && _lighting.Fog.HasValue)
        {
            var fog = _lighting.Fog!.Value;
            result.FogColor = LitShader.ToVector(fog.Color, 1f);
            result.FogStart = fog.Start;
            result.FogEnd = fog.End;
        }
        if (!result.Lit) return result;
        result.Ambient = LitShader.ToVector(_lighting.Ambient.Color, _lighting.Ambient.Intensity);
        var max = Math.Min(_particles.MaxLightsPerEmitter, GpuParticleSettings.MaxLightsPerEmitter);
        if (Lights == null || max <= 0) return result;
        var center = (pool.Min + pool.Max) * 0.5f;
        var radius = (pool.Max - pool.Min).Length() * 0.5f;
        if (pool.Config.Space == ParticleSpace.Local)
        {
            radius *= RenderQueue3D.MaxScale(pool.Matrix);
            center = Vector3.Transform(center, pool.Matrix);
        }
        points = ParticleShading.Select(Lights.GatheredPointLights, center, radius, _points.AsSpan(0, max), _scores);
        spots = ParticleShading.Select(Lights.GatheredSpotLights, center, radius, _spots.AsSpan(0, max), _scores);
        return result;
    }
}
