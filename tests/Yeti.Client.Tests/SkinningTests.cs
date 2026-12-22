using System.Numerics;
using Yeti.Assets;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>
/// Window-free GPU skinning logic (M16 phase 2, D-056): keyframe sampling, crossfade blending and skin matrices,
/// CPU/GPU selection and the bone limit, the bone texture's layout and budget, the per-frame bone staging, the model
/// buffer bookkeeping, skinned batching, and the shader include's skinning variant.
/// </summary>
public class SkinningTests
{
    private static BonePose At(float x, float y = 0, float z = 0, Quaternion? rotation = null, float scale = 1f) =>
        new(new Vector3(x, y, z), rotation ?? Quaternion.Identity, new Vector3(scale));

    private static void AssertClose(Vector3 expected, Vector3 actual, float tolerance = 1e-4f) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual}");

    // ---------------------------------------------------------------- sampling

    [Theory]
    [InlineData(0f, 10, 0, 0, 0f)]
    [InlineData(-3f, 10, 0, 0, 0f)]
    [InlineData(float.NaN, 10, 0, 0, 0f)]
    [InlineData(2.25f, 10, 2, 3, 0.25f)]
    [InlineData(9f, 10, 9, 9, 0f)]      // the last keyframe
    [InlineData(12f, 10, 9, 9, 0f)]     // clamped past the end
    [InlineData(0.5f, 1, 0, 0, 0f)]     // a one-keyframe clip
    public void Keyframes_bracket_the_frame_and_clamp_to_the_clip(float frame, int count, int first, int second, float t)
    {
        SkinningMath.Keyframes(frame, count, out var a, out var b, out var weight);
        Assert.Equal((first, second), (a, b));
        Assert.Equal(t, weight, 1e-6f);
    }

    [Fact]
    public void Lerp_interpolates_translation_and_scale_and_slerps_rotation()
    {
        var a = At(0, 0, 0, Quaternion.Identity, 1f);
        var b = At(2, 4, 0, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2), 3f);
        var mid = SkinningMath.Lerp(a, b, 0.5f);
        AssertClose(new Vector3(1, 2, 0), mid.Translation);
        AssertClose(new Vector3(2), mid.Scale);
        var expected = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 4);
        Assert.True(MathF.Abs(Quaternion.Dot(expected, mid.Rotation)) > 0.99999f);
        Assert.Equal(a, SkinningMath.Lerp(a, b, 0f));
        Assert.Equal(b, SkinningMath.Lerp(a, b, 1f));
    }

    [Fact]
    public void Lerp_takes_the_short_way_round_between_opposite_quaternion_signs()
    {
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.4f);
        var flipped = new Quaternion(-q.X, -q.Y, -q.Z, -q.W); // the same rotation
        var mid = SkinningMath.Lerp(At(0, rotation: q), At(0, rotation: flipped), 0.5f);
        Assert.True(MathF.Abs(Quaternion.Dot(q, mid.Rotation)) > 0.99999f);
    }

    [Fact]
    public void Blend_goes_from_the_outgoing_pose_to_the_target()
    {
        BonePose[] Outgoing() => [At(0), At(10)];
        BonePose[] target = [At(4), At(20)];

        var pose = Outgoing();
        SkinningMath.Blend(pose, target, 0f);
        Assert.Equal(Outgoing(), pose);

        pose = Outgoing();
        SkinningMath.Blend(pose, target, 1f);
        Assert.Equal(target, pose);

        pose = Outgoing();
        SkinningMath.Blend(pose, target, 0.25f);
        AssertClose(new Vector3(1, 0, 0), pose[0].Translation);
        AssertClose(new Vector3(12.5f, 0, 0), pose[1].Translation);
    }

    [Fact]
    public void A_crossfade_from_the_animator_clock_blends_the_sampled_clips()
    {
        // Two one-bone clips 1 s long: "Walk" stands at x = 0, "Run" at x = 10 (61 keyframes each).
        var walk = Enumerable.Repeat(At(0), 61).ToArray();
        var run = Enumerable.Repeat(At(10), 61).ToArray();
        var clips = new AnimationClipsAsset { Count = 2, Names = ["Walk", "Run"], Durations = [1f, 1f], BoneCounts = [1, 1], FileEvents = [[], []] };
        var assets = new AssetServer(new AssetConfig { Root = Path.GetTempPath(), HotReload = false });
        var animators = new Animators(new Models(new Window("t", 8, 8), assets));
        var app = new App(new AppConfig { DefaultPlugins = DefaultPlugins.None });
        var entity = app.World.CreateEntity();
        var instance = new SkinInstance { Owner = entity, BoneNames = ["root"] };
        var animator = new Animator(ModelAnimations.FromAssetId(3), "Walk") { CrossFade = 0.5f };
        var dt = 0.1f;
        animators.Step(instance, entity, ref animator, clips, dt, out _, out _, out _, out _, out _);

        animator.Clip = "Run"; // starts a 0.5 s crossfade
        var xs = new List<float>();
        for (var i = 0; i < 6; i++)
        {
            Assert.True(animators.Step(instance, entity, ref animator, clips, dt, out var current, out var frame, out var previous, out var previousFrame, out var blend));
            var pose = new BonePose[1];
            Sample(current == 1 ? run : walk, frame, pose);
            if (previous >= 0)
            {
                var outgoing = new BonePose[1];
                Sample(previous == 1 ? run : walk, previousFrame, outgoing);
                SkinningMath.Blend(outgoing, pose, blend);
                pose = outgoing;
            }
            xs.Add(pose[0].Translation.X);
        }
        // 0.2, 0.4, 0.6, 0.8 of the way, then all Run.
        Assert.Equal([2f, 4f, 6f, 8f, 10f, 10f], xs.Select(x => MathF.Round(x, 3)).ToArray());
    }

    /// <summary>What <see cref="Animators"/> does per clip, on managed keyframes: one bone per keyframe here.</summary>
    private static void Sample(BonePose[] keyframes, float frame, Span<BonePose> pose)
    {
        SkinningMath.Keyframes(frame, keyframes.Length, out var a, out var b, out var t);
        SkinningMath.Lerp(keyframes.AsSpan(a, 1), keyframes.AsSpan(b, 1), t, pose);
    }

    // ---------------------------------------------------------------- skin matrices

    [Fact]
    public void The_bind_pose_skins_to_identity()
    {
        BonePose[] bind = [At(1, 2, 3, Quaternion.CreateFromYawPitchRoll(0.3f, 0.2f, 0.1f), 2f), At(-1)];
        var rows = new Vector4[bind.Length * SkinningMath.RowsPerBone];
        SkinningMath.SkinRows(bind, bind, rows);
        for (var b = 0; b < bind.Length; b++)
        {
            var bone = rows.AsSpan(b * 3, 3);
            AssertClose(new Vector3(5, -7, 9), SkinningMath.Apply(bone, new Vector3(5, -7, 9)), 1e-4f);
        }
        var identity = new Vector4[3];
        SkinningMath.IdentityRows(identity);
        Assert.Equal([Vector4.UnitX, Vector4.UnitY, Vector4.UnitZ], identity);
    }

    [Fact]
    public void A_moved_bone_carries_its_vertices_along()
    {
        // A bone at (1, 0, 0) in the bind pose; posed at (1, 2, 0) and turned 90° about Y. A vertex 1 m along +X from it
        // (at (2, 0, 0)) ends 1 m along -Z from the posed bone: rotating +X by 90° about Y gives -Z.
        BonePose[] bind = [At(1)];
        BonePose[] pose = [At(1, 2, 0, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2))];
        var rows = new Vector4[3];
        SkinningMath.SkinRows(bind, pose, rows);
        AssertClose(new Vector3(1, 2, -1), SkinningMath.Apply(rows, new Vector3(2, 0, 0)));
        // The rows are exactly the System.Numerics skin matrix, inverse bind times pose.
        Matrix4x4.Invert(bind[0].ToMatrix(), out var inverse);
        AssertClose(Vector3.Transform(new Vector3(2, 0, 0), inverse * pose[0].ToMatrix()), SkinningMath.Apply(rows, new Vector3(2, 0, 0)));
    }

    [Fact]
    public void Bone_pose_matrix_scales_then_rotates_then_translates()
    {
        var pose = At(5, 0, 0, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2), 2f);
        var expected = Matrix4x4.CreateScale(2f) * Matrix4x4.CreateFromQuaternion(pose.Rotation) * Matrix4x4.CreateTranslation(5, 0, 0);
        var actual = pose.ToMatrix();
        for (var r = 0; r < 4; r++)
            for (var c = 0; c < 4; c++)
                Assert.Equal(expected[r, c], actual[r, c], 1e-5f);
        Assert.Equal(40, System.Runtime.CompilerServices.Unsafe.SizeOf<BonePose>()); // raylib's Transform layout
    }

    [Fact]
    public void Skinning_a_pose_allocates_nothing()
    {
        var bind = new BonePose[64];
        var pose = new BonePose[64];
        var scratch = new BonePose[64];
        for (var i = 0; i < 64; i++) (bind[i], pose[i], scratch[i]) = (At(i), At(i, 1, rotation: Quaternion.CreateFromYawPitchRoll(i, 0, 0)), At(-i));
        var rows = new Vector4[64 * 3];
        for (var i = 0; i < 3; i++) Run();
        Allocations.AssertNone(() =>
        {
            for (var i = 0; i < 20; i++) Run();
        });

        void Run()
        {
            SkinningMath.Lerp(bind, pose, 0.3f, scratch);
            SkinningMath.Blend(scratch, pose, 0.5f);
            SkinningMath.SkinRows(bind, scratch, rows);
        }
    }

    // ---------------------------------------------------------------- CPU or GPU

    [Fact]
    public void Gpu_skinning_is_chosen_only_when_everything_supports_it()
    {
        Assert.Equal(SkinningMode.Gpu, SkinningPolicy.Choose(SkinningMode.Gpu, 40, 256, true, true));
        Assert.Equal(SkinningMode.Cpu, SkinningPolicy.Choose(SkinningMode.Cpu, 40, 256, true, true)); // asked for the CPU
        Assert.Equal(SkinningMode.Cpu, SkinningPolicy.Choose(SkinningMode.Gpu, 40, 256, false, true)); // no mesh with bone data
        Assert.Equal(SkinningMode.Cpu, SkinningPolicy.Choose(SkinningMode.Gpu, 40, 256, true, false)); // no skinned shader variant
        Assert.Equal(SkinningMode.Cpu, SkinningPolicy.Choose(SkinningMode.Gpu, 0, 256, true, true)); // no skeleton
    }

    [Theory]
    [InlineData(64, 64, SkinningMode.Gpu)]
    [InlineData(65, 64, SkinningMode.Cpu)]
    [InlineData(256, 256, SkinningMode.Gpu)]
    [InlineData(257, 256, SkinningMode.Cpu)]
    [InlineData(300, 999, SkinningMode.Cpu)] // byte bone indices cap it at 256 whatever the setting
    public void Skeletons_over_the_bone_limit_fall_back_to_the_cpu(int bones, int max, SkinningMode expected) =>
        Assert.Equal(expected, SkinningPolicy.Choose(SkinningMode.Gpu, bones, max, true, true));

    [Fact]
    public void Animators_skinning_settings_default_to_gpu_and_check_the_bone_limit()
    {
        var assets = new AssetServer(new AssetConfig { Root = Path.GetTempPath(), HotReload = false });
        var animators = new Animators(new Models(new Window("t", 8, 8), assets));
        Assert.Equal(SkinningMode.Gpu, animators.Skinning);
        Assert.Equal(256, animators.MaxGpuBones);
        animators.MaxGpuBones = 128;
        Assert.Equal(128, animators.MaxGpuBones);
        Assert.Throws<ArgumentOutOfRangeException>(() => animators.MaxGpuBones = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => animators.MaxGpuBones = 257);
        Assert.Null(animators.Gpu); // without the client plugin's backend every entity skins on the CPU
    }

    [Theory]
    [InlineData(null, true)] // the built-in vertex shader
    [InlineData("#version 330\n#include \"yeti_vertex.glsl\"\nvoid main() { vec3 p; vec3 n; yetiDeform(p, n); }", true)]
    [InlineData("#version 330\n#include \"yeti_vertex.glsl\"\nvoid main() { }", false)] // never calls the hook
    [InlineData("#version 330\nin vec3 vertexPosition;\nvoid main() { }", false)] // no include
    public void A_custom_vert_skins_only_through_the_hook(string? source, bool skins) =>
        Assert.Equal(skins, SkinningPolicy.VertexShaderSkins(source));

    // ---------------------------------------------------------------- bone texture budget

    [Fact]
    public void Bone_texture_layout_fits_gl33_and_matches_the_shader()
    {
        Assert.Equal(768, BoneTextureLayout.Width);
        Assert.True(BoneTextureLayout.Width <= 1024 && BoneTextureLayout.MaxRows <= 1024); // GL 3.3's guaranteed texture size
        Assert.Equal(262_144, BoneTextureLayout.Capacity);
        Assert.Equal(48, BoneTextureLayout.BytesPerBone);
        Assert.Equal((0, 0), BoneTextureLayout.Texel(0));
        Assert.Equal((765, 0), BoneTextureLayout.Texel(255));
        Assert.Equal((0, 1), BoneTextureLayout.Texel(256));
        Assert.Equal((3 * 44, 3), BoneTextureLayout.Texel(3 * 256 + 44));
        // The shader computes the same texel: (bone & 255) * 3, bone >> 8.
        var vertex = LitShader.ReadResource("yeti_vertex.glsl");
        Assert.Contains("ivec2((bone & 255) * 3, bone >> 8)", vertex);
    }

    [Theory]
    [InlineData(0, 16)]
    [InlineData(1, 16)]
    [InlineData(16 * 256, 16)]
    [InlineData(16 * 256 + 1, 32)]
    [InlineData(500 * 64, 128)] // 500 characters of 64 bones: 125 rows
    [InlineData(262_144, 1024)]
    [InlineData(10_000_000, 1024)] // never past GL 3.3's guarantee
    public void Bone_texture_grows_in_powers_of_two_up_to_its_cap(int bones, int rows) =>
        Assert.Equal(rows, BoneTextureLayout.RowsFor(bones));

    [Fact]
    public void Skinning_costs_the_vertex_stage_two_uniforms_and_no_light_budget()
    {
        // A uniform array of 128 bone matrices would take 384 vec4 slots (3 rows each), over the 256 GL 3.3 guarantees
        // per stage: that's why the bones live in a texture. The skinned variant adds only a sampler and an offset.
        Assert.True(128 * SkinningMath.RowsPerBone > 256);
        var vertex = LitShader.ReadResource("yeti_vertex.glsl");
        var start = vertex.IndexOf("#ifdef YETI_SKINNING", StringComparison.Ordinal);
        var end = vertex.IndexOf("#else", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var block = vertex[start..end];
        // M22 S4: the SDL3 motion vectors add last frame's bones, a sampler (no uniform bytes), in a block GL never compiles.
        var gbuffer = block.IndexOf("#ifdef YETI_GBUFFER", StringComparison.Ordinal);
        Assert.True(gbuffer > 0);
        static string[] Uniforms(string text) =>
            [.. text.Split('\n').Where(l => l.TrimStart().StartsWith("uniform ", StringComparison.Ordinal)).Select(l => l.Trim())];
        Assert.Equal(["uniform sampler2D yetiBones;", "uniform int yetiBoneOffset;"], Uniforms(block[..gbuffer]));
        Assert.Equal(["uniform sampler2D yetiPrevBones;"], Uniforms(block[gbuffer..]));
        // The attributes sit where raylib and the instancer put them.
        Assert.Contains($"layout(location = {GpuSkinning.IndicesLocation}) in vec4 vertexBoneIndices", block);
        Assert.Contains($"layout(location = {GpuSkinning.WeightsLocation}) in vec4 vertexBoneWeights", block);
        Assert.Contains($"layout(location = {InstancedDrawer.BoneOffsetLocation}) in float instanceBoneOffset", block);
        // The bone texture's unit is free: below both shadow atlases, above the material maps.
        Assert.True(GpuSkinning.BoneSlot < LitShader.ShadowSlot && GpuSkinning.BoneSlot < LitShader.LocalShadowSlot);
        Assert.True(GpuSkinning.BoneSlot >= Yeti.Backend.MaterialMaps.Count);
    }

    [Fact]
    public void Static_shaders_compile_the_hook_empty_and_skinned_ones_get_the_define()
    {
        var plain = LitShader.Preprocess(LitShader.ReadResource("lit.vert"), "");
        Assert.Contains("#ifdef YETI_SKINNING", plain);
        Assert.DoesNotContain("#define YETI_SKINNING", plain);
        var skinned = LitShader.Preprocess(LitShader.ReadResource("lit.vert"), LitShader.SkinningDefine);
        Assert.True(skinned.IndexOf("#define YETI_SKINNING 1", StringComparison.Ordinal) < skinned.IndexOf("#ifdef YETI_SKINNING", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- per-frame staging

    [Fact]
    public void Bone_staging_hands_out_contiguous_offsets_until_full()
    {
        var gpu = new GpuSkinning(null!);
        var full = 0;
        gpu.Full = _ => full++;
        var robot = new Vector4[40 * 3];
        gpu.Begin();
        Assert.Equal(0, gpu.Add(robot));
        Assert.Equal(40, gpu.Add(robot));
        Assert.Equal(80, gpu.Used);
        gpu.Begin(); // a new frame starts over
        Assert.Equal(0, gpu.Add(robot));

        gpu.Begin();
        var huge = new Vector4[BoneTextureLayout.Capacity * 3 / 2];
        Assert.Equal(0, gpu.Add(huge));
        Assert.Equal(BoneTextureLayout.Capacity / 2, gpu.Add(huge));
        Assert.Equal(-1, gpu.Add(robot)); // full: this one draws in its bind pose
        Assert.Equal(-1, gpu.Add(robot));
        Assert.Equal(1, full); // warned once
    }

    [Fact]
    public void Bone_staging_allocates_nothing_once_warm()
    {
        var gpu = new GpuSkinning(null!);
        var robot = new Vector4[40 * 3];
        for (var f = 0; f < 3; f++)
        {
            gpu.Begin();
            for (var i = 0; i < 500; i++) gpu.Add(robot);
        }
        Allocations.AssertNone(() =>
        {
            for (var f = 0; f < 5; f++)
            {
                gpu.Begin();
                for (var i = 0; i < 500; i++) gpu.Add(robot);
            }
        });
    }

    // ---------------------------------------------------------------- model buffers

    [Fact]
    public void Bone_buffers_are_freed_exactly_once()
    {
        var buffers = new BoneBuffers();
        Assert.False(buffers.Uploaded);
        buffers.Begin(3);
        buffers.Add(0, new GpuBuffer(11));
        buffers.Add(2, new GpuBuffer(21));
        buffers.OwnShaders = true;
        Assert.True(buffers.Uploaded && buffers.Any);
        Assert.Equal([true, false, true], buffers.Skinned);
        Assert.Equal(2, buffers.BufferCount); // one interleaved bone stream per skinned mesh

        var deleted = new List<GpuBuffer>();
        Assert.Equal(2, buffers.Release(deleted.Add));
        Assert.Equal([new GpuBuffer(11), new GpuBuffer(21)], deleted);
        // Unload then hot reload: a second release frees nothing, and the next upload starts clean.
        Assert.Equal(0, buffers.Release(deleted.Add));
        Assert.Equal(2, deleted.Count);
        Assert.False(buffers.Uploaded || buffers.Any || buffers.OwnShaders);
        Assert.Empty(buffers.Skinned);
    }

    [Fact]
    public void Only_meshes_with_bone_buffers_draw_skinned()
    {
        var buffers = new BoneBuffers();
        buffers.Begin(2);
        buffers.Add(1, new GpuBuffer(5));
        Assert.False(ModelRendererKind.Skinned(buffers, 0, 0)); // a static part of the model
        Assert.True(ModelRendererKind.Skinned(buffers, 0, 1));
        Assert.False(ModelRendererKind.Skinned(buffers, -1, 1)); // not in the bone texture: bind pose
        Assert.False(ModelRendererKind.Skinned(buffers, 0, 2));
        Assert.False(ModelRendererKind.Skinned(null, 0, 1));
    }

    // ---------------------------------------------------------------- batching

    [Fact]
    public void Gpu_skinned_entities_batch_by_model_shader_and_uniforms()
    {
        var a = new AnimatedModelKind.Item { Model = 1, BoneOffset = 0, ReceiveShadows = true };
        var b = a with { BoneOffset = 40, Tint = Color.Red }; // other bones and tint: still one batch
        Assert.True(AnimatedModelKind.SameBatch(a, b, depth: false));
        Assert.False(AnimatedModelKind.SameBatch(a, b with { Model = 2 }, false));
        Assert.False(AnimatedModelKind.SameBatch(a, b with { Shader = Shader.FromAssetId(3) }, false));
        Assert.False(AnimatedModelKind.SameBatch(a, b with { BoneOffset = -1 }, false)); // CPU skinned or not posed
        var uniforms = default(MaterialUniforms);
        uniforms.Set("bob", 0.2f);
        Assert.False(AnimatedModelKind.SameBatch(a, b with { Uniforms = uniforms }, false));
        // Shadow receiving only matters to the lit pass.
        Assert.False(AnimatedModelKind.SameBatch(a, b with { ReceiveShadows = false }, false));
        Assert.True(AnimatedModelKind.SameBatch(a, b with { ReceiveShadows = false }, true));
    }

    [Fact]
    public void The_pose_cache_never_hands_a_reused_id_the_dead_entitys_pose()
    {
        var app = new App(new AppConfig { DefaultPlugins = DefaultPlugins.None });
        var model = new ModelAsset();
        var dead = app.World.CreateEntity();
        var instance = new SkinInstance { Owner = dead, Source = model, Mode = SkinningMode.Gpu, Pose = new BonePose[1] };
        Assert.True(Animators.Matches(instance, dead, model));
        Assert.False(Animators.Matches(instance, dead, new ModelAsset())); // another model

        dead.Delete();
        var reused = app.World.CreateEntity();
        Assert.Equal(dead.Id, reused.Id); // the store hands the id out again
        Assert.False(Animators.Matches(instance, reused, model)); // same id, different entity: no pose until Update replaces it
    }
}
