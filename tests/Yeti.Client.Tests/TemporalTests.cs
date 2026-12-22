using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Client.Tests;

/// <summary>
/// M22 S4 (D-076): temporal anti-aliasing, motion vectors and screen-space reflections. The Halton jitter and the
/// projection it shifts, the motion maths (a static point writes no motion whatever the camera does, a moved one its
/// offset; the camera reprojection), the entity history (last matrices, teleports, jumps), the settings' documented
/// defaults and the quality tiers; then, on a <see cref="RecordingDevice"/>, a camera's G-buffer pass (three colour
/// targets, the extra two cleared to zero, the motion data on unit 9 and <c>yetiMotion</c> per draw), the post stack's
/// order with TAA and SSR on SDL3-like caps, the history resets, and the GL path (no passes, no G-buffer).
/// </summary>
[Collection(GpuInteropCollection.Name)]
public class TemporalTests
{
    private const int W = 64, H = 32;

    private static readonly GpuCaps Sdl3Like = new(8192, 4, TimestampQueries: false, SamplerObjects: true, FramesInFlight: 2, DebugGroups: true,
        Compute: true, StorageBuffers: true, IndirectDraws: true, Textures3D: true);

    private static readonly GpuCaps GlLike = new(8192, 4, TimestampQueries: true, SamplerObjects: true, FramesInFlight: 1, DebugGroups: true);

    // ------------------------------------------------------------------ jitter

    [Fact]
    public void Halton_is_the_radical_inverse()
    {
        Assert.Equal(0.5f, TemporalMath.Halton(1, 2));
        Assert.Equal(0.25f, TemporalMath.Halton(2, 2));
        Assert.Equal(0.75f, TemporalMath.Halton(3, 2));
        Assert.Equal(0.125f, TemporalMath.Halton(4, 2));
        Assert.Equal(1f / 3f, TemporalMath.Halton(1, 3), 6);
        Assert.Equal(2f / 3f, TemporalMath.Halton(2, 3), 6);
        Assert.Equal(1f / 9f, TemporalMath.Halton(3, 3), 6);
        Assert.Equal(0f, TemporalMath.Halton(0, 2));
    }

    [Fact]
    public void The_jitter_cycles_through_halton_2_3_inside_a_pixel()
    {
        var seen = new HashSet<Vector2>();
        for (var frame = 0; frame < 8; frame++)
        {
            var j = TemporalMath.Jitter(frame, 8, 1f);
            Assert.InRange(j.X, -0.5f, 0.5f);
            Assert.InRange(j.Y, -0.5f, 0.5f);
            Assert.True(seen.Add(j), $"frame {frame} repeats");
            Assert.Equal(j, TemporalMath.Jitter(frame + 8, 8, 1f)); // the cycle
        }
        // Index 1 (frame 0): (1/2, 1/3), centred.
        Assert.Equal(new Vector2(0f, 1f / 3f - 0.5f), TemporalMath.Jitter(0, 8, 1f));
        Assert.Equal(Vector2.Zero, TemporalMath.Jitter(5, 8, 0f)); // scale 0: none
        Assert.Equal(TemporalMath.Jitter(0, 1, 1f), TemporalMath.Jitter(7, 1, 1f)); // one sample: always the same
        Assert.Equal(TemporalMath.Jitter(3, 8, 1f) * 0.5f, TemporalMath.Jitter(3, 8, 0.5f));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_jittered_projection_moves_every_point_by_the_same_pixels(bool orthographic)
    {
        var projection = orthographic
            ? Matrix4x4.CreateOrthographic(20f, 10f, 0.1f, 100f)
            : Matrix4x4.CreatePerspectiveFieldOfView(1f, 2f, 0.1f, 100f);
        var shifted = TemporalMath.Jittered(projection, new Vector2(0.25f, -0.5f), 200, 100);
        foreach (var p in new[] { new Vector3(0, 0, -5), new Vector3(3, -1, -40), new Vector3(-2, 2, -1) })
        {
            var a = Vector4.Transform(new Vector4(p, 1f), projection);
            var b = Vector4.Transform(new Vector4(p, 1f), shifted);
            // NDC x per pixel: 2 / 200; y: 2 / 100.
            Assert.Equal(0.25f * 2f / 200f, b.X / b.W - a.X / a.W, 5);
            Assert.Equal(-0.5f * 2f / 100f, b.Y / b.W - a.Y / a.W, 5);
            Assert.Equal(a.Z / a.W, b.Z / b.W, 6); // depth untouched
        }
    }

    // ------------------------------------------------------------------ motion maths

    private static Matrix4x4 ViewProjection(Vector3 eye) =>
        Matrix4x4.CreateLookAt(eye, eye + new Vector3(0, -0.2f, -1), Vector3.UnitY) * Matrix4x4.CreatePerspectiveFieldOfView(1f, 2f, 0.1f, 200f);

    [Fact]
    public void A_static_surface_writes_no_motion_whatever_the_camera_does()
    {
        var last = ViewProjection(new Vector3(3, 2, 10));
        foreach (var p in new[] { Vector3.Zero, new Vector3(4, 1, -20), new Vector3(-6, 0.5f, 2) })
            Assert.Equal(Vector2.Zero, TemporalMath.Velocity(p, p, last));
    }

    [Fact]
    public void A_moved_surface_writes_where_it_was_relative_to_the_camera_motion()
    {
        var last = ViewProjection(new Vector3(0, 2, 10));
        var now = new Vector3(1, 0, 0);
        var before = new Vector3(0, 0, 0); // moved 1 m along +X since last frame
        var v = TemporalMath.Velocity(before, now, last);
        Assert.True(TemporalMath.ToUv(before, last, out var a));
        Assert.True(TemporalMath.ToUv(now, last, out var b));
        Assert.Equal(a - b, v);
        Assert.True(v.X < 0f && MathF.Abs(v.Y) < 1e-5f); // it was further left; the same height
        // From a model matrix, as the lit shader gets it: last frame's matrix applied to the same object point.
        var model = Matrix4x4.CreateTranslation(1, 0, 0);
        var previousModel = Matrix4x4.Identity;
        var point = new Vector3(0.2f, 0.5f, -0.3f);
        Assert.Equal(TemporalMath.Velocity(Vector3.Transform(point, previousModel), Vector3.Transform(point, model), last),
            TemporalMath.Velocity(point, point + Vector3.UnitX, last));
    }

    [Fact]
    public void The_camera_reprojection_maps_a_pixel_to_where_its_point_was()
    {
        var now = ViewProjection(new Vector3(0, 2, 10));
        var last = ViewProjection(new Vector3(-0.5f, 2, 10.5f));
        var reprojection = TemporalMath.Reprojection(now, last);
        var world = new Vector3(2, 0.5f, -3);
        var clip = Vector4.Transform(new Vector4(world, 1f), now);
        var ndc = new Vector4(clip.X / clip.W, clip.Y / clip.W, clip.Z / clip.W, 1f);
        var previous = Vector4.Transform(ndc, reprojection);
        Assert.True(TemporalMath.ToUv(world, last, out var expected));
        Assert.Equal(expected.X, previous.X / previous.W * 0.5f + 0.5f, 4);
        Assert.Equal(expected.Y, previous.Y / previous.W * 0.5f + 0.5f, 4);
        // A static camera: the identity.
        var same = TemporalMath.Reprojection(now, now);
        var back = Vector4.Transform(ndc, same);
        Assert.Equal(ndc.X, back.X / back.W, 4);
        Assert.Equal(ndc.Y, back.Y / back.W, 4);
    }

    [Fact]
    public void A_cut_is_a_jump_or_a_turn_past_the_settings()
    {
        var forward = -Vector3.UnitZ;
        Assert.False(TemporalMath.IsCut(Vector3.Zero, forward, new Vector3(0, 0, 9), forward, 10f, 45f));
        Assert.True(TemporalMath.IsCut(Vector3.Zero, forward, new Vector3(0, 0, 11), forward, 10f, 45f));
        var turned = Vector3.Normalize(new Vector3(1, 0, -1)); // 45°
        Assert.False(TemporalMath.IsCut(Vector3.Zero, forward, Vector3.Zero, Vector3.Normalize(new Vector3(0.9f, 0, -1)), 10f, 45f));
        Assert.True(TemporalMath.IsCut(Vector3.Zero, forward, Vector3.Zero, Vector3.Normalize(turned + new Vector3(0.1f, 0, 0)), 10f, 45f));
        Assert.False(TemporalMath.IsCut(Vector3.Zero, forward, new Vector3(0, 0, 500), -forward, 0f, 0f)); // 0: never
    }

    // ------------------------------------------------------------------ the entity history

    [Fact]
    public void An_entity_has_motion_from_its_second_frame_and_none_after_a_teleport_or_a_jump()
    {
        var motion = new MotionVectors();
        var at = (float x) => Matrix4x4.CreateTranslation(x, 0, 0);

        motion.BeginFrame(true);
        Assert.Equal(-1, motion.Track(7, at(0), -1, out _)); // first seen: no history
        motion.BeginFrame(true);
        Assert.Equal(-1, motion.Track(7, at(0), -1, out _)); // didn't move
        motion.BeginFrame(true);
        var slot = motion.Track(7, at(0.5f), -1, out _);
        Assert.True(slot >= 0);
        Assert.Equal(at(0), motion.MatrixAt(slot)); // last frame's matrix, in this frame's data
        Assert.Equal(MotionVectors.ModelTexels, motion.Data.Length - slot);

        // A teleport reported this frame: no motion of its own next frame, then motion again.
        motion.Teleported(new App(new AppConfig()).World.CreateEntity()); // another entity: unaffected
        motion.BeginFrame(true);
        Assert.True(motion.Track(7, at(1f), -1, out _) >= 0);
        motion.BeginFrame(true);
        Assert.True(motion.Track(7, at(1.5f), -1, out _) >= 0);
        // A jump further than TeleportDistance is not motion.
        motion.BeginFrame(true);
        Assert.Equal(-1, motion.Track(7, at(50f), -1, out _));
        motion.TeleportDistance = 100f;
        motion.BeginFrame(true);
        Assert.True(motion.Track(7, at(90f), -1, out _) >= 0);
        // Not drawn for a frame: no history.
        motion.BeginFrame(true);
        motion.BeginFrame(true);
        Assert.Equal(-1, motion.Track(7, at(91f), -1, out _));
    }

    [Fact]
    public void Teleported_entities_and_bones_follow_the_frames()
    {
        var app = new App(new AppConfig());
        var e = app.World.CreateEntity();
        var motion = new MotionVectors();
        motion.BeginFrame(true);
        motion.Track(e.Id, Matrix4x4.Identity, 12, out var bones);
        Assert.Equal(-1, bones);
        motion.BeginFrame(true);
        Assert.Equal(-1, motion.Track(e.Id, Matrix4x4.Identity, 40, out bones)); // the transform didn't move...
        Assert.Equal(12, bones);                                                // ...but last frame's bones are there
        motion.Teleported(e);
        motion.BeginFrame(true);
        Assert.Equal(-1, motion.Track(e.Id, Matrix4x4.CreateTranslation(1, 0, 0), 41, out bones));
        Assert.Equal(-1, bones); // teleported: no history at all
        motion.BeginFrame(true);
        Assert.True(motion.Track(e.Id, Matrix4x4.CreateTranslation(2, 0, 0), 42, out bones) >= 0);
        Assert.Equal(41, bones);
    }

    [Fact]
    public void A_view_and_a_model_go_into_the_motion_data_as_glsl_columns()
    {
        var motion = new MotionVectors();
        motion.BeginFrame(true);
        var vp = ViewProjection(new Vector3(1, 2, 3));
        var view = motion.AddView(vp, new Vector2(1f, 0.8f), new Vector4(0, 0, 0.5f, 0.5f));
        Assert.Equal(0, view);
        Assert.Equal(MotionVectors.ViewTexels, motion.Data.Length);
        // GLSL's mat4(t0, t1, t2, t3) * v equals v * vp: texel c is row c.
        Assert.Equal(vp, motion.MatrixAt(view));
        Assert.Equal(new Vector4(1f, 0.8f, 0f, 0f), motion.Data[view + 4]);
        Assert.Equal(new Vector4(0, 0, 0.5f, 0.5f), motion.Data[view + 5]);
        var columns = new[] { motion.Data[0], motion.Data[1], motion.Data[2], motion.Data[3] };
        var v = new Vector4(0.3f, -2f, 5f, 1f);
        var glsl = columns[0] * v.X + columns[1] * v.Y + columns[2] * v.Z + columns[3] * v.W;
        var expected = Vector4.Transform(v, vp);
        Assert.Equal(expected.X, glsl.X, 4);
        Assert.Equal(expected.W, glsl.W, 4);
    }

    [Fact]
    public void The_dither_phase_spreads_its_thresholds_over_any_few_frames()
    {
        // M24 A6b: a pixel's threshold is its noise plus the phase, modulo 1; the history averages about 8 to 20 frames, so
        // any 8 in a row must leave no gap much larger than an even spread's 1/8.
        Assert.Equal(0, TemporalMath.DitherPhase(0));
        foreach (var first in new long[] { 0, 1, 777, 123_456_789 })
        {
            var phases = Enumerable.Range(0, 8).Select(i => TemporalMath.DitherPhase(first + i)).Order().ToArray();
            Assert.All(phases, p => Assert.InRange(p, 0, (1 << 24) - 1));
            Assert.All(phases, p => Assert.Equal(p, (int)(float)p)); // exact in the draw record's float
            var gaps = phases.Zip(phases.Skip(1).Append(phases[0] + (1 << 24)), (a, b) => (b - a) / (float)(1 << 24));
            Assert.InRange(gaps.Max(), 0.125f, 0.25f);
        }
        // Both sides of a crossfade (lit.frag's meshes, impostor.frag) shift by the same phase, so they still complement.
        foreach (var shader in new[] { "lit.frag", "impostor.frag" })
            Assert.Contains("uint phase = uint(yetiDraw.yetiFragCoordFlip.z);", LitShader.ReadResourceRaw(shader));
    }

    // ------------------------------------------------------------------ settings and tiers

    [Fact]
    public void The_settings_have_their_documented_defaults()
    {
        var t = new TemporalAntiAliasing();
        Assert.False(t.Enabled);
        Assert.Equal((1f, 8, 0.82f, 0.95f, 1f, 16f, 0.75f, -1f, 10f, 45f),
            (t.JitterScale, t.JitterSamples, t.FeedbackMin, t.FeedbackMax, t.VarianceClip, t.MotionRejection, t.Sharpness, t.MipBias, t.CutDistance, t.CutAngle));
        var r = new ScreenSpaceReflections();
        Assert.False(r.Enabled);
        Assert.Equal((SsrResolution.Auto, 60f, 64, 0.5f, 0.6f, 0.1f, 1f, 7, 0.35f, 4f),
            (r.Resolution, r.MaxDistance, r.MaxSteps, r.Thickness, r.MaxRoughness, r.EdgeFade, r.Intensity, r.HiZLevels, r.Scatter, r.MaxBrightness));
        var p = new PostProcess();
        Assert.Equal(t, p.TemporalAntiAliasing);
        Assert.Equal(r, p.ScreenSpaceReflections);
        Assert.Equal(4f, new MotionVectors().TeleportDistance);
    }

    [Theory]
    [InlineData(-1f, 1280, 1280, -1f)] // native resolution: the setting as it is
    [InlineData(0f, 1280, 1280, 0f)] // off
    [InlineData(-1f, 640, 1280, -2f)] // half the width (temporal upscaling): one level finer still
    [InlineData(-3f, 320, 1280, -4f)] // clamped to 4 levels
    [InlineData(-1f, 670, 1000, -1.625f)] // -1.578 to the nearest 1/8 level: few samplers
    [InlineData(0.5f, 1280, 1280, 0f)] // never positive (no blurrier than without TAA)
    [InlineData(float.NaN, 1280, 1280, TemporalAntiAliasing.DefaultMipBias)] // not finite: the default
    public void The_mip_bias_adds_the_render_scale_and_is_clamped(float bias, int render, int output, float expected) =>
        Assert.Equal(expected, TemporalMath.MipBias(bias, render, output), 4);

    [Fact]
    public void The_tiers_allow_taa_from_medium_and_ssr_from_high_at_full_resolution_on_ultra()
    {
        var quality = new RenderQuality();
        var expected = new Dictionary<string, (bool, bool, bool)>
        {
            ["Low"] = (false, false, false),
            ["Medium"] = (true, false, false),
            ["High"] = (true, true, false),
            ["Ultra"] = (true, true, true),
        };
        foreach (var tier in QualityTiers.Defaults)
        {
            quality.Apply(tier);
            Assert.Equal(expected[tier.Name], (quality.Taa, quality.Ssr, quality.SsrFullResolution));
        }
        quality.Reset();
        Assert.True(quality.Taa && quality.Ssr && !quality.SsrFullResolution);
        var custom = new QualityTier("Custom");
        Assert.True(custom.Taa && custom.Ssr && !custom.SsrFullResolution);
    }

    // ------------------------------------------------------------------ the G-buffer pass

    private const string MotionVertex = """
        #version 330
        in vec3 vertexPosition;
        in mat4 instanceTransform;
        in vec4 instanceColor;
        uniform mat4 mvp;
        uniform mat4 matModel;
        uniform mat4 matView;
        uniform mat4 matProjection;
        uniform int instancing;
        uniform ivec4 yetiMotion;
        uniform sampler2D yetiMotionData;
        void main() { gl_Position = mvp * vec4(vertexPosition, 1.0) + texelFetch(yetiMotionData, ivec2(yetiMotion.x, 0), 0); }
        """;

    private const string MotionFragment = """
        #version 330
        uniform vec4 colDiffuse;
        out vec4 finalColor;
        void main() { finalColor = colDiffuse; }
        """;

    [Fact]
    public void A_gbuffer_camera_attaches_motion_and_surface_cleared_to_zero_and_pushes_each_draws_motion()
    {
        using var device = new RecordingDevice { Caps = Sdl3Like };
        GpuInterop.Attach(device);
        try
        {
            var program = GpuProgram.Compile(device, MotionVertex, MotionFragment, "", "motion", out var log) ?? throw new InvalidOperationException(log);
            var mesh = new MeshGpu { VertexCount = 3 };
            mesh.Streams[0] = device.CreateBuffer(new BufferDesc(36, BufferUsage.Vertex));
            var color = device.CreateTexture(new TextureDesc(W, H, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "scene"));
            var depth = device.CreateTexture(new TextureDesc(W, H, TextureFormat.Depth24, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "depth"));
            var velocity = device.CreateTexture(new TextureDesc(W, H, TextureFormat.Rg16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "motion vectors"));
            var surface = device.CreateTexture(new TextureDesc(W, H, TextureFormat.Rgba16F, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "surface"));
            var motion = new MotionVectors();
            var draws = new MeshDraw();
            var target = new RectI(0, 0, W, H);
            var state = ViewState.Create(Matrix4x4.CreateLookAt(new Vector3(0, 0, 5), Vector3.Zero, Vector3.UnitY),
                Matrix4x4.CreatePerspectiveFieldOfView(1f, 2f, 0.1f, 100f), offscreen: true, device.Conventions, target, null);

            var cmd = device.BeginFrame(W, H)!;
            motion.BeginFrame(true);
            var view = motion.AddView(Matrix4x4.Identity, Vector2.Zero, Vector4.Zero);
            motion.Track(3, Matrix4x4.Identity, -1, out _);
            motion.Upload(cmd, device);
            Assert.True(draws.BeginCamera(device, color, depth, target, state, fullTarget: true, null, targetClear: Color.Black,
                new GBufferTargets(velocity, surface, view, motion.Texture)));
            Assert.True(draws.GBuffer);
            draws.Draw(mesh, program, Matrix4x4.Identity, Color.White, [], twoSided: false);
            draws.BeginMotion(previousSlot: 8, previousBoneOffset: 5);
            draws.Draw(mesh, program, Matrix4x4.Identity, Color.White, [], twoSided: false);
            draws.EndMotion();
            draws.EndCamera();
            device.EndFrame(cmd);
            Assert.Empty(device.Validate());

            // Three colour targets: the scene, the motion vectors and the surface; the first section clears all of them,
            // the extra two to zero.
            var pass = device.Commands.Single(c => c.Kind == RecordedKind.BeginPass).Pass;
            Assert.Equal(3, pass.ColorCount);
            Assert.Equal((color, velocity, surface), (pass.Color0.Texture, pass.Color1.Texture, pass.Color2.Texture));
            Assert.Equal((LoadOp.Clear, LoadOp.Clear, LoadOp.Clear), (pass.Color0.Load, pass.Color1.Load, pass.Color2.Load));
            Assert.Equal((default(Color), default(Color)), (pass.Color1.ClearColor, pass.Color2.ClearColor));
            // The pipelines render into all three.
            var pipeline = device.Describe(new GpuPipeline(device.Commands.First(c => c.Kind == RecordedKind.BindPipeline).Handle));
            Assert.Equal(new TargetFormats(TextureFormat.Rgba16F, TextureFormat.Rg16F, TextureFormat.Rgba16F, Depth: TextureFormat.Depth24), pipeline.Targets);
            // The motion data on unit 9, and each draw's yetiMotion: the camera's view, then the pending motion.
            Assert.Contains(device.Commands.Where(c => c.Kind == RecordedKind.BindTextures).SelectMany(c => c.Textures),
                t => t.Unit == TextureUnits.MotionData && t.Texture == motion.Texture);
            var member = program.Reflection.Members[program.Find("yetiMotion")];
            var pushes = device.Commands.Where(c => c.Kind == RecordedKind.PushUniforms).ToList();
            Assert.Equal([view, -1, -1, 0], MemoryMarshal.Cast<byte, int>(pushes[^2].Uniforms.AsSpan(member.Offset, 16)).ToArray());
            Assert.Equal([view, 8, -1, 0], MemoryMarshal.Cast<byte, int>(pushes[^1].Uniforms.AsSpan(member.Offset, 16)).ToArray()); // not skinned: no bones
        }
        finally
        {
            GpuInterop.Detach(device);
        }
    }

    // ------------------------------------------------------------------ the post stack

    private sealed class Chain : IDisposable
    {
        public required RecordingDevice Device { get; init; }
        public required PostProcessor Post { get; init; }
        public required MotionVectors Motion { get; init; }
        public required RenderSurface Output { get; init; }

        public void Dispose()
        {
            Post.Unload();
            GpuInterop.Detach(Device);
            Device.Dispose();
        }
    }

    private static Chain Make(GpuCaps caps, RenderQuality? quality = null)
    {
        var device = new RecordingDevice { Caps = caps };
        GpuInterop.Attach(device);
        var motion = new MotionVectors();
        var post = new PostProcessor(null!, null!, null!, new Batch2D(device)) { Quality = quality, Motion = motion };
        post.Load(NullLogger.Instance);
        var color = device.CreateTexture(new TextureDesc(W, H, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "output"));
        return new Chain { Device = device, Post = post, Motion = motion, Output = RenderSurface.Target(color, default, W, H, W, H) };
    }

    private static CameraView View3D(Vector3 eye) => new()
    {
        Is3D = true,
        LayerMask = uint.MaxValue,
        ViewportWidth = W,
        ViewportHeight = H,
        FullWindow = true,
        Near = 0.1f,
        Far = 100f,
        Position = eye,
        Forward = -Vector3.UnitZ,
        View = Matrix4x4.CreateLookAt(eye, eye - Vector3.UnitZ, Vector3.UnitY),
        Projection = Matrix4x4.CreatePerspectiveFieldOfView(1f, W / (float)H, 0.1f, 100f),
    };

    private static PostProcess Temporal(bool taa = true, bool ssr = true) => new()
    {
        TemporalAntiAliasing = new TemporalAntiAliasing { Enabled = taa },
        ScreenSpaceReflections = new ScreenSpaceReflections { Enabled = ssr },
    };

    /// <summary>One frame of the camera, as the render system runs it; returns its first command and the camera's temporal frame.</summary>
    private static (int Start, TemporalFrame Temporal, CameraView Drawn) Frame(Chain c, PostProcess settings, Vector3 eye, RenderSurface? output = null)
    {
        var target = output ?? c.Output;
        var start = c.Device.Commands.Count;
        var cmd = c.Device.BeginFrame(target.PixelWidth, target.PixelHeight)!;
        c.Post.BeginFrame();
        var view = View3D(eye);
        view.ViewportWidth = target.PixelWidth;
        view.ViewportHeight = target.PixelHeight;
        var wants = c.Post.WantsMotion(settings);
        c.Motion.BeginFrame(wants);
        if (wants) c.Post.PrepareTemporal(settings, view);
        c.Motion.Upload(cmd, c.Device);
        var drawn = view;
        Assert.True(c.Post.Begin(target, new Color(1, 2, 3, 255), settings, ref drawn, out var scene, out var temporal));
        cmd.BeginRenderPass(scene.Pass(clear: true));
        cmd.EndRenderPass();
        c.Post.End(settings, target.WithClear(null), drawn);
        c.Device.EndFrame(cmd);
        return (start, temporal, drawn);
    }

    private static List<string> Passes(RecordingDevice device, int start) =>
        [.. device.Commands.Skip(start).Where(c => c.Kind is RecordedKind.BeginPass or RecordedKind.BeginComputePass)
            .Select(c => c.Kind == RecordedKind.BeginComputePass ? "compute: " + c.Text
                : c.Pass.Color0.Texture.IsNull ? "?" : device.Describe(c.Pass.Color0.Texture).Name ?? "?")];

    [Fact]
    public void On_sdl3_caps_taa_and_ssr_run_first_and_the_rest_reads_the_anti_aliased_scene()
    {
        using var c = Make(Sdl3Like);
        var settings = Temporal();
        settings.Bloom = new Bloom { Enabled = true, Intensity = 0.05f };
        var (start, temporal, drawn) = Frame(c, settings, new Vector3(0, 1, 5));
        Assert.Empty(c.Device.Validate());
        Assert.Equal(
        [
            "post scene",                                                    // the camera
            "taa history B", "taa output",                                   // the resolve, then the sharpening
            "compute: ssr hi-z 0", "compute: ssr hi-z 1", "compute: ssr hi-z 2", "compute: ssr hi-z 3", "compute: ssr hi-z 4",
            "compute: ssr hi-z 5", "compute: ssr hi-z 6", "compute: ssr trace", // the nearest-depth pyramid, the trace
            "bloom", "bloom", "bloom", "bloom", "bloom",                     // bloom, from the anti-aliased scene
            "output",
        ], Passes(c.Device, start));
        Assert.Equal(2 + 7 + 1, c.Post.TemporalPasses);
        // The camera's lit pass gets its G-buffer, its place in the motion data and no reflections yet.
        Assert.True(temporal.Active);
        Assert.Equal("motion vectors", c.Device.Describe(temporal.GBuffer.Velocity).Name);
        Assert.Equal(TextureFormat.Rg16F, c.Device.Describe(temporal.GBuffer.Velocity).Format);
        Assert.Equal(0, temporal.GBuffer.MotionView);
        Assert.True(temporal.Reflections.IsNull);
        // The projection was jittered by frame 0's Halton offset.
        Assert.NotEqual(View3D(new Vector3(0, 1, 5)).Projection, drawn.Projection);
        // Bloom's first pass reads the TAA output, not the scene buffer.
        var commands = c.Device.Commands.Skip(start).ToList();
        var bloom = commands.FindIndex(x => x.Kind == RecordedKind.BeginPass && c.Device.Describe(x.Pass.Color0.Texture).Name == "bloom");
        var bound = commands.Skip(bloom).First(x => x.Kind == RecordedKind.BindTextures).Textures.Select(t => c.Device.Describe(t.Texture).Name);
        Assert.Contains("taa output", bound);

        // The next frame: the reflections the trace wrote come back to the lit pass.
        var (_, second, _) = Frame(c, settings, new Vector3(0, 1, 5));
        Assert.Equal("ssr B", c.Device.Describe(second.Reflections).Name);
        Assert.Empty(c.Device.Validate());
    }

    private static string HistoryRead(Chain c, int start)
    {
        var commands = c.Device.Commands.Skip(start).ToList();
        var resolve = commands.FindIndex(x => x.Kind == RecordedKind.BeginPass && (c.Device.Describe(x.Pass.Color0.Texture).Name ?? "").StartsWith("taa history", StringComparison.Ordinal));
        var textures = commands.Skip(resolve).First(x => x.Kind == RecordedKind.BindTextures).Textures;
        var names = textures.Select(t => t.Texture == c.Device.White ? "none" : c.Device.Describe(t.Texture).Name ?? "?").ToList();
        return names.FirstOrDefault(n => n.StartsWith("taa history", StringComparison.Ordinal)) ?? "none";
    }

    [Fact]
    public void The_history_starts_again_on_the_first_frame_a_cut_a_reset_and_a_resize()
    {
        using var c = Make(Sdl3Like);
        var settings = Temporal(ssr: false);
        var eye = new Vector3(0, 1, 5);
        Assert.Equal("none", HistoryRead(c, Frame(c, settings, eye).Start));          // first frame: nothing to blend
        Assert.Equal("taa history B", HistoryRead(c, Frame(c, settings, eye).Start)); // then last frame's
        Assert.Equal("taa history A", HistoryRead(c, Frame(c, settings, eye + new Vector3(1, 0, 0)).Start)); // a small move keeps it
        Assert.Equal("none", HistoryRead(c, Frame(c, settings, eye + new Vector3(40, 0, 0)).Start)); // a cut (CutDistance 10 m)
        Assert.Equal("taa history A", HistoryRead(c, Frame(c, settings, eye + new Vector3(40, 0, 0)).Start));
        c.Motion.ResetHistory(default);
        Assert.Equal("none", HistoryRead(c, Frame(c, settings, eye + new Vector3(40, 0, 0)).Start)); // MotionVectors.ResetHistory
        Assert.Equal(4L, c.Post.TemporalStateOf(-1)!.Value.Frame - 2);
        Assert.Empty(c.Device.Validate());
    }

    [Fact]
    public void Taa_off_for_some_frames_then_on_starts_the_history_again()
    {
        using var c = Make(Sdl3Like);
        var eye = new Vector3(0, 1, 5);
        Frame(c, Temporal(), eye);
        Assert.Equal("taa history B", HistoryRead(c, Frame(c, Temporal(), eye).Start));
        // TAA off (an A/B probe or a settings toggle); SSR alone keeps the camera's temporal state alive.
        for (var i = 0; i < 5; i++) Frame(c, Temporal(taa: false), eye);
        Assert.True(c.Post.TemporalStateOf(-1)!.Value.History); // still flagged from before: only re-enabling decides
        Assert.Equal("none", HistoryRead(c, Frame(c, Temporal(), eye).Start)); // stale: nothing to blend
        Assert.NotEqual("none", HistoryRead(c, Frame(c, Temporal(), eye).Start)); // then it accumulates again
        Assert.Empty(c.Device.Validate());
    }

    [Fact]
    public void Taa_off_then_a_resize_then_on_recreates_the_history_at_the_new_size()
    {
        using var c = Make(Sdl3Like);
        var eye = new Vector3(0, 1, 5);
        Frame(c, Temporal(), eye);
        Frame(c, Temporal(), eye);
        Assert.Empty(c.Device.Validate());
        c.Device.Clear(); // the resize frees and reuses handles: validate each size's stream on its own
        const int w2 = W * 2, h2 = H * 2;
        var big = c.Device.CreateTexture(new TextureDesc(w2, h2, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, Name: "big output"));
        var resized = RenderSurface.Target(big, default, w2, h2, w2, h2);
        Frame(c, Temporal(taa: false), eye, resized); // resized while TAA is off
        var start = Frame(c, Temporal(), eye, resized).Start;
        Assert.Equal("none", HistoryRead(c, start));
        var resolve = c.Device.Commands.Skip(start).First(x => x.Kind == RecordedKind.BeginPass
            && (c.Device.Describe(x.Pass.Color0.Texture).Name ?? "").StartsWith("taa history", StringComparison.Ordinal));
        var history = c.Device.Describe(resolve.Pass.Color0.Texture);
        Assert.Equal((w2, h2), (history.Width, history.Height));
        var read = HistoryRead(c, Frame(c, Temporal(), eye, resized).Start);
        Assert.NotEqual("none", read);
        Assert.Empty(c.Device.Validate());
    }

    [Fact]
    public void The_tier_caps_ssr_and_picks_its_resolution_and_gl_caps_run_neither()
    {
        // High: half resolution (the trace dispatches over a quarter of the pixels).
        using (var c = Make(Sdl3Like))
        {
            var (start, _, _) = Frame(c, Temporal(taa: false), new Vector3(0, 1, 5));
            Assert.True(c.Motion.Supported); // GPU skinning keeps last frame's bones here
            var trace = c.Device.Commands.Skip(start).SkipWhile(x => !(x.Kind == RecordedKind.BeginComputePass && x.Text == "ssr trace"))
                .First(x => x.Kind == RecordedKind.Dispatch);
            Assert.Equal((W / 2 + 7) / 8, trace.Counts.Count);
            Assert.DoesNotContain(Passes(c.Device, start), p => p.StartsWith("taa", StringComparison.Ordinal));
        }
        using (var c = Make(Sdl3Like, new RenderQuality { SsrFullResolution = true }))
        {
            var (start, _, _) = Frame(c, Temporal(taa: false), new Vector3(0, 1, 5));
            var trace = c.Device.Commands.Skip(start).SkipWhile(x => !(x.Kind == RecordedKind.BeginComputePass && x.Text == "ssr trace"))
                .First(x => x.Kind == RecordedKind.Dispatch);
            Assert.Equal(W / 8, trace.Counts.Count);
        }
        using (var c = Make(Sdl3Like, new RenderQuality { Ssr = false, Taa = false }))
        {
            Assert.False(c.Post.IsActive(Temporal(), is3D: true));
            Assert.False(c.Post.WantsMotion(Temporal()));
        }
        // GL: TAA and SSR are SDL3 only; a camera asking for them alone costs nothing (and draws no G-buffer).
        using (var c = Make(GlLike))
        {
            Assert.False(c.Motion.Supported); // no motion vectors, so GPU skinning keeps one bone texture
            Assert.False(c.Post.IsActive(Temporal(), is3D: true));
            Assert.False(c.Post.WantsMotion(Temporal()));
            var settings = Temporal();
            settings.ColorGrading = new ColorGrading { Enabled = true };
            var (start, temporal, drawn) = Frame(c, settings, new Vector3(0, 1, 5));
            Assert.False(temporal.Active);
            Assert.Equal(["post scene", "output"], Passes(c.Device, start));
            Assert.Equal(View3D(new Vector3(0, 1, 5)).Projection, drawn.Projection); // no jitter
            Assert.Empty(c.Device.Validate());
        }
    }

    // ------------------------------------------------------------------ the occlusion's history (the GTAO flicker fix)

    private static PostProcess Occluded(bool taa = true, bool ssr = false, int frames = 0, AmbientOcclusionMethod method = AmbientOcclusionMethod.Gtao)
    {
        var settings = Temporal(taa, ssr);
        settings.AmbientOcclusion = new AmbientOcclusion { Enabled = true, Method = method };
        if (frames != 0) settings.AmbientOcclusion.TemporalFrames = frames;
        return settings;
    }

    /// <summary>The history the occlusion's accumulation pass reads ("none" for a reset) and the one it writes, or null when it didn't run.</summary>
    private static (string Read, string Written)? AoHistory(Chain c, int start)
    {
        var commands = c.Device.Commands.Skip(start).ToList();
        var pass = commands.FindIndex(x => x.Kind == RecordedKind.BeginPass && (c.Device.Describe(x.Pass.Color0.Texture).Name ?? "").StartsWith("ao history", StringComparison.Ordinal));
        if (pass < 0) return null;
        var names = commands.Skip(pass).First(x => x.Kind == RecordedKind.BindTextures).Textures
            .Select(t => t.Texture == c.Device.White ? "none" : c.Device.Describe(t.Texture).Name ?? "?").ToList();
        return (names.FirstOrDefault(n => n.StartsWith("ao history", StringComparison.Ordinal)) ?? "none", c.Device.Describe(commands[pass].Pass.Color0.Texture).Name!);
    }

    [Fact]
    public void With_taa_the_occlusion_is_accumulated_after_its_blur_and_the_resolve_reads_the_history()
    {
        foreach (var method in new[] { AmbientOcclusionMethod.Gtao, AmbientOcclusionMethod.Ssao })
        {
            using var c = Make(Sdl3Like);
            var (start, _, _) = Frame(c, Occluded(method: method), new Vector3(0, 1, 5));
            Assert.Empty(c.Device.Validate());
            Assert.Equal(["post scene", "ssao", "ssao blur", "ssao", "ao history B", "taa history B", "taa output", "output"], Passes(c.Device, start));
            Assert.Equal(2 + 1, c.Post.TemporalPasses);
            Assert.Equal(("none", "ao history B"), AoHistory(c, start)); // the first frame: nothing to blend
            // The history is the occlusion's size (half resolution by default), linear RGBA16F (visibility, view depth, frames).
            var commands = c.Device.Commands.Skip(start).ToList();
            var pass = commands.Single(x => x.Kind == RecordedKind.BeginPass && c.Device.Describe(x.Pass.Color0.Texture).Name == "ao history B");
            var desc = c.Device.Describe(pass.Pass.Color0.Texture);
            Assert.Equal((W / 2, H / 2, TextureFormat.Rgba16F), (desc.Width, desc.Height, desc.Format));
            Assert.Equal(PostProcessor.AoHistoryPass, pass.Pass.Name);
            // ...which TAA's resolve samples as the occlusion (M24 A6b: so its edges are anti-aliased), and not the composite
            // again; with the motion vectors and the depth bound to the accumulation.
            var resolve = commands.FindIndex(x => x.Kind == RecordedKind.BeginPass && c.Device.Describe(x.Pass.Color0.Texture).Name == "taa history B");
            var sharpen = commands.FindIndex(resolve + 1, x => x.Kind == RecordedKind.BeginPass);
            Assert.Contains(commands.Take(sharpen).Skip(resolve).Where(x => x.Kind == RecordedKind.BindTextures).SelectMany(x => x.Textures), t => t.Texture == pass.Pass.Color0.Texture);
            Assert.DoesNotContain(commands.Skip(sharpen).Where(x => x.Kind == RecordedKind.BindTextures).SelectMany(x => x.Textures), t => t.Texture == pass.Pass.Color0.Texture);
            var bound = commands.SkipWhile(x => x != pass).First(x => x.Kind == RecordedKind.BindTextures).Textures.Select(t => c.Device.Describe(t.Texture).Name).ToList();
            Assert.Contains("motion vectors", bound);
            Assert.Contains("post scene depth", bound);

            // The next frame blends with it and writes the other one.
            Assert.Equal(("ao history B", "ao history A"), AoHistory(c, Frame(c, Occluded(method: method), new Vector3(0, 1, 5)).Start));
            Assert.True(c.Post.AoHistoryOf(-1)!.Value.Valid);
            Assert.Empty(c.Device.Validate());
        }
    }

    [Fact]
    public void The_occlusion_history_starts_again_after_a_cut_a_reset_a_frame_without_it_and_a_resize()
    {
        using var c = Make(Sdl3Like);
        var eye = new Vector3(0, 1, 5);
        Frame(c, Occluded(), eye);
        Assert.Equal(("ao history B", "ao history A"), AoHistory(c, Frame(c, Occluded(), eye + new Vector3(1, 0, 0)).Start)); // a small move keeps it
        Assert.Equal("none", AoHistory(c, Frame(c, Occluded(), eye + new Vector3(40, 0, 0)).Start)!.Value.Read); // a cut (CutDistance 10 m)
        Assert.NotEqual("none", AoHistory(c, Frame(c, Occluded(), eye + new Vector3(40, 0, 0)).Start)!.Value.Read);
        c.Motion.ResetHistory(default);
        Assert.Equal("none", AoHistory(c, Frame(c, Occluded(), eye + new Vector3(40, 0, 0)).Start)!.Value.Read); // MotionVectors.ResetHistory
        var off = Occluded();
        off.AmbientOcclusion.Enabled = false;
        Frame(c, off, eye + new Vector3(40, 0, 0)); // a frame without occlusion: the history is stale
        Assert.Equal("none", AoHistory(c, Frame(c, Occluded(), eye + new Vector3(40, 0, 0)).Start)!.Value.Read);
        var full = Occluded();
        full.AmbientOcclusion.HalfResolution = false; // another occlusion size: new histories
        var start = Frame(c, full, eye + new Vector3(40, 0, 0)).Start;
        Assert.Equal("none", AoHistory(c, start)!.Value.Read);
        var written = c.Device.Commands.Skip(start).Single(x => x.Kind == RecordedKind.BeginPass
            && (c.Device.Describe(x.Pass.Color0.Texture).Name ?? "").StartsWith("ao history", StringComparison.Ordinal));
        Assert.Equal((W, H), (c.Device.Describe(written.Pass.Color0.Texture).Width, c.Device.Describe(written.Pass.Color0.Texture).Height));
    }

    [Fact]
    public void Ssr_alone_also_accumulates_and_one_frame_or_no_motion_vectors_keep_todays_occlusion()
    {
        using (var c = Make(Sdl3Like))
        {
            Assert.NotNull(AoHistory(c, Frame(c, Occluded(taa: false, ssr: true), new Vector3(0, 1, 5)).Start)); // motion vectors without TAA
            var (start, _, _) = Frame(c, Occluded(frames: 1), new Vector3(0, 1, 5)); // TemporalFrames 1: no history
            Assert.Null(AoHistory(c, start));
            Assert.Equal(["post scene", "ssao", "ssao blur", "ssao", "taa history A", "taa output", "output"], Passes(c.Device, start));
            Assert.False(c.Post.AoHistoryOf(-1)!.Value.Valid);
            // TAA and SSR off: no motion vectors, so no history.
            Assert.Equal(["post scene", "ssao", "ssao blur", "ssao", "output"], Passes(c.Device, Frame(c, Occluded(taa: false), new Vector3(0, 1, 5)).Start));
            Assert.Empty(c.Device.Validate());
        }
        // GL: no motion vectors, so the occlusion is as before (and the accumulation shader isn't even compiled).
        using (var c = Make(GlLike))
        {
            Assert.Equal(["post scene", "ssao", "ssao blur", "ssao", "output"], Passes(c.Device, Frame(c, Occluded(), new Vector3(0, 1, 5)).Start));
            Assert.Null(c.Post.AoHistoryOf(-1));
            Assert.Empty(c.Device.Validate());
        }
    }

    [Theory]
    [InlineData(0, AmbientOcclusion.DefaultTemporalFrames)] // a default struct
    [InlineData(-5, AmbientOcclusion.DefaultTemporalFrames)]
    [InlineData(1, 1)]                                       // off
    [InlineData(16, 16)]
    [InlineData(1000, AmbientOcclusion.MaxTemporalFrames)]
    public void The_occlusion_history_length_falls_back_to_the_default_and_is_capped(int frames, int expected) =>
        Assert.Equal(expected, PostProcessor.AoTemporalFrames(frames));

    [Fact]
    public void The_accumulation_shader_compiles_with_its_inputs()
    {
        var device = new RecordingDevice { Caps = Sdl3Like };
        GpuInterop.Attach(device);
        try
        {
            var program = GpuProgram.Compile(device, LitShader.ReadResource("post.vert"), LitShader.ReadResource("ao_temporal.frag"), "", "ao_temporal", out var log);
            Assert.True(program != null, log);
            foreach (var name in new[] { "historyTex", "velocityTex", "depthTex" }) Assert.True(program!.FindTexture(name) >= 0, name);
            Assert.True(program!.Find("frames", UniformType.Float) >= 0 && program.Find("historyValid", UniformType.Int) >= 0
                && program.Find("toPreviousView", UniformType.Mat4) >= 0);
        }
        finally
        {
            GpuInterop.Detach(device);
            device.Dispose();
        }
    }
}
