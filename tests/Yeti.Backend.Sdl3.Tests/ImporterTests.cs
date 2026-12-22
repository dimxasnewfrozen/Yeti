using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Yeti.Assets;
using Yeti.Backend.Raylib;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M20 I1 (D-074; docs/design/sdl3-backend.md 5): the SDL3 importers against raylib, with no GPU (they run on Linux CI).
/// The default font, <c>GenMesh*</c> ports and model imports are compared byte for byte with the snapshot raylib wrote
/// (<c>RaylibImportSnapshotTests</c> in <c>Yeti.Backend.Raylib.Tests</c>, which also checks it against raylib live);
/// animations are compared with raylib's own CPU loader (<c>LoadModelAnimations</c>) directly.
/// </summary>
public class ImporterTests
{
    private static readonly string Root = ImportSnapshot.RepoRoot(AppContext.BaseDirectory);
    private static readonly Dictionary<string, List<string>> Snapshot =
        ImportSnapshot.Sections(File.ReadAllLines(Path.Combine(Root, ImportSnapshot.RelativePath)));

    // ------------------------------------------------------------------ default font and primitive meshes

    [Fact]
    public void Default_font_is_byte_identical_to_raylibs()
    {
        var lines = new List<string>();
        ImportSnapshot.Font(lines, DefaultFont.Create(msaa: false));
        Assert.Equal(Snapshot["font"], lines);
    }

    [Fact]
    public void Default_font_shapes_rectangle_follows_raylibs_msaa_rule()
    {
        var plain = DefaultFont.Create(msaa: false);
        var msaa = DefaultFont.Create(msaa: true);
        var rec = plain.Font.Recs[95];
        Assert.Equal(new Rect(rec.X + 1, rec.Y + 1, rec.Width - 2, rec.Height - 2), plain.ShapesRect);
        Assert.Equal(new Rect(rec.X + 2, rec.Y + 2, 1, 1), msaa.ShapesRect);
        Assert.Same(plain.Font, msaa.Font); // built once
    }

    [Fact]
    public void Sdl3_default_font_appears_with_the_window()
    {
        var importers = Sdl3Importers.Instance;
        importers.WindowClosed();
        Assert.Null(importers.DefaultFont);
        importers.WindowOpened(msaa: false);
        Assert.Equal(DefaultFont.Create(false).ShapesRect, importers.DefaultFont!.ShapesRect);
        importers.WindowClosed();
        Assert.Null(importers.DefaultFont);
    }

    public static TheoryData<string> GeneratedMeshes() => [.. ImportSnapshot.GeneratedMeshes.Select(ImportSnapshot.GeneratedKey)];

    [Theory]
    [MemberData(nameof(GeneratedMeshes))]
    public void Generated_mesh_is_byte_identical_to_raylibs(string key)
    {
        var g = ImportSnapshot.GeneratedMeshes.Single(m => ImportSnapshot.GeneratedKey(m) == key);
        var mesh = Sdl3Importers.Instance.GenerateMesh(g.Shape, g.A, g.B, g.C, g.I, g.J);
        var lines = new List<string>();
        ImportSnapshot.Mesh(lines, "", mesh);
        var x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        if (x64 && (OperatingSystem.IsWindows() || g.Shape is not (MeshPrimitive.Sphere or MeshPrimitive.Cylinder)))
        {
            Assert.Equal(Snapshot[key], lines);
            return;
        }
        // Sphere and cylinder come from MathF.Sin/Cos, which call the platform's C maths library: the snapshot is
        // raylib on Windows (MSVC's), and on Linux both raylib and the port get glibc's last-bit-different results.
        // On Arm64 every shape can differ in the last bit (the JIT and the C maths library fuse multiply-adds there).
        // Here: identical structure (counts, which streams exist, indices), and the geometry checked numerically.
        static bool TrigStream(string line) => line.TrimStart().Split(' ')[0] is "positions" or "normals" or "texcoords";
        static string Shape(string line) => TrigStream(line) ? line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0] + (line.EndsWith(" -", StringComparison.Ordinal) ? " -" : " +") : line;
        Assert.Equal(Snapshot[key].Select(Shape), lines.Select(Shape));
        for (var v = 0; v < mesh.VertexCount; v++)
        {
            var p = new Vector3(mesh.Vertices![v * 3], mesh.Vertices[v * 3 + 1], mesh.Vertices[v * 3 + 2]);
            var n = new Vector3(mesh.Normals![v * 3], mesh.Normals[v * 3 + 1], mesh.Normals[v * 3 + 2]);
            Assert.InRange(n.Length(), 0.999f, 1.001f);
            if (g.Shape == MeshPrimitive.Sphere) Assert.InRange(p.Length(), g.A * 0.9999f, g.A * 1.0001f);
            else if (g.Shape == MeshPrimitive.Cylinder) Assert.InRange(new Vector2(p.X, p.Z).Length(), 0f, g.A * 1.0001f);
            // Other shapes: structure only. A zero-resolution plane is NaN on raylib too, and NaN bits differ on Arm64.
        }
    }

    // ------------------------------------------------------------------ models

    public static TheoryData<string> Models() => [.. ImportSnapshot.Models.Select(m => m.Replace('\\', '/'))];

    [Theory]
    [MemberData(nameof(Models))]
    public void Model_import_matches_raylibs_LoadModel(string relative)
    {
        var cpu = Sdl3Importers.LoadModel(Context(relative), stagedPath: null);
        var expected = Snapshot["model " + relative];
        var actual = Describe(cpu);
        for (var i = 0; i < Math.Min(expected.Count, actual.Count); i++)
            Assert.True(expected[i] == actual[i], $"{relative}, line {i + 1}:\n  raylib: {expected[i]}\n  sdl3:   {actual[i]}");
        Assert.Equal(expected.Count, actual.Count);
    }

    [Fact]
    public void Robot_has_raylibs_meshes_material_slots_and_skeleton()
    {
        var model = Sdl3Importers.LoadModel(Context("samples/Sandbox3D.Client/assets/robot.glb"), null).Model;
        Assert.Equal(19, model.MeshCount);
        Assert.Equal(4, model.MaterialCount); // the default material + 3
        Assert.Equal(43, model.Bones.Length);
        Assert.All(model.Meshes, m => Assert.Equal(43, m.BoneCount));
        Assert.All(model.MeshMaterial, m => Assert.InRange(m, 1, 3));
        Assert.Equal(new Color(188, 92, 12, 255), model.Materials[1].Maps[0].Color);
    }

    [Fact]
    public void Upload_creates_each_map_texture_and_uses_white_for_the_defaults()
    {
        var device = new RecordingDevice();
        var model = Sdl3Importers.Instance.ImportModel(Context("tests/Yeti.Backend.Sdl3.Tests/Fixtures/fixture.gltf"), null, device);
        Assert.Equal(device.White, model.Materials[0].Maps[0].Texture);
        var albedo = model.Materials[1].Maps[0].Texture;
        Assert.False(albedo.IsNull);
        Assert.NotEqual(device.White, albedo);
        // M24: a full mip chain (the GPU writes the levels) and trilinear sampling, not raylib's one point-sampled level.
        Assert.Equal(new TextureDesc(4, 4, TextureFormat.Rgba8, TextureUsage.Sampled | TextureUsage.RenderTarget, 3, Name: "model"), device.Describe(albedo));
        Assert.Equal(SamplerDesc.TiledTrilinear, device.TextureSampler(albedo));
        Assert.NotEqual(albedo, model.Materials[1].Maps[4].Texture); // occlusion: the same image, its own texture (as raylib)
        Assert.True(model.Materials[1].Maps[6].Texture.IsNull);
    }

    [Fact]
    public void A_missing_image_only_loses_its_texture_and_a_missing_buffer_names_the_file()
    {
        var dir = Directory.CreateTempSubdirectory("yeti-gltf-").FullName;
        try
        {
            File.Copy(Path.Combine(Root, "tests/Yeti.Backend.Sdl3.Tests/Fixtures/fixture.gltf"), Path.Combine(dir, "fixture.gltf"));
            var cpu = Sdl3Importers.LoadModel(Context(Path.Combine(dir, "fixture.gltf")), null); // fixture_mr.png is missing
            Assert.DoesNotContain(cpu.Textures, t => t.Material == 1 && t.Map is 1 or 3 or 5);
            Assert.Contains(cpu.Textures, t => t.Material == 1 && t.Map == 0 && t.Image != null);

            var external = File.ReadAllText(Path.Combine(dir, "fixture.gltf"));
            var start = external.IndexOf("\"uri\": \"data:application/octet-stream", StringComparison.Ordinal);
            var end = external.IndexOf('"', start + 8);
            File.WriteAllText(Path.Combine(dir, "buffer.gltf"), external[..start] + "\"uri\": \"buffer.bin" + external[end..]);
            var e = Assert.Throws<InvalidDataException>(() => Sdl3Importers.LoadModel(Context(Path.Combine(dir, "buffer.gltf")), null));
            Assert.Contains("buffer.bin", e.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_staged_obj_reads_its_side_files_from_the_staged_copy()
    {
        var dir = Directory.CreateTempSubdirectory("yeti-obj-").FullName;
        try
        {
            foreach (var f in new[] { "fixture.obj", "fixture.mtl", "fixture_obj.png" })
                File.Copy(Path.Combine(Root, "tests/Yeti.Backend.Sdl3.Tests/Fixtures", f), Path.Combine(dir, f));
            var context = Context("tests/Yeti.Backend.Sdl3.Tests/Fixtures/fixture.obj");
            Assert.Equal(Describe(Sdl3Importers.LoadModel(context, null)), Describe(Sdl3Importers.LoadModel(context, Path.Combine(dir, "fixture.obj"))));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("robot.iqm", "IQM")]
    [InlineData("level.vox", "VOX")]
    [InlineData("guy.m3d", "M3D")]
    public void Iqm_vox_and_m3d_say_they_are_not_supported_on_sdl3(string file, string format)
    {
        var dir = Directory.CreateTempSubdirectory("yeti-fmt-").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(dir, file), [1, 2, 3, 4]);
            var e = Assert.Throws<InvalidDataException>(() => Sdl3Importers.Instance.ImportModel(Context(Path.Combine(dir, file)), null, new RecordingDevice()));
            Assert.Contains($"{format} models are not supported on the SDL3 backend", e.Message, StringComparison.Ordinal);
            if (format != "VOX")
                Assert.Throws<InvalidDataException>(() => Sdl3Importers.Instance.ImportAnimations(Context(Path.Combine(dir, file))));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ------------------------------------------------------------------ animations

    [Fact]
    public void Animations_match_raylibs_LoadModelAnimations() => AssertAnimationsMatchRaylib("samples/Forest/assets/robot.glb");

    /// <summary>
    /// raylib plays all of a bone's channels with the last one's interpolation; Yeti keeps each channel's own. So the
    /// fixture, whose bones mix them, is compared in two parts that each leave every bone with one interpolation: the
    /// channels that share the bone's last one, and the others.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Animations_match_raylibs_for_every_interpolation(bool lastOfEachBone)
    {
        var dir = Directory.CreateTempSubdirectory("yeti-anim-").FullName;
        try
        {
            var fixtures = Path.Combine(Root, "tests/Yeti.Backend.Sdl3.Tests/Fixtures");
            foreach (var f in Directory.GetFiles(fixtures)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));
            var path = Path.Combine(dir, "fixture.gltf");
            var doc = JsonNode.Parse(File.ReadAllText(path))!;
            foreach (var animation in doc["animations"]!.AsArray())
            {
                var channels = animation!["channels"]!.AsArray();
                int Bone(JsonNode? c) => (int)c!["target"]!["node"]!;
                string Interpolation(JsonNode? c) => (string)animation["samplers"]![(int)c!["sampler"]!]!["interpolation"]!;
                var last = channels.GroupBy(Bone).ToDictionary(g => g.Key, g => Interpolation(g.Last()));
                foreach (var c in channels.Where(c => Interpolation(c) == last[Bone(c)] != lastOfEachBone).ToList()) channels.Remove(c);
            }
            var animations = doc["animations"]!.AsArray();
            foreach (var empty in animations.Where(a => a!["channels"]!.AsArray().Count == 0).ToList()) animations.Remove(empty);
            Assert.NotEmpty(animations);
            // Relaxed escaping: raylib's parser reads a data URI's '+' as written, not as an escape.
            File.WriteAllText(path, doc.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            AssertAnimationsMatchRaylib(path);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void AssertAnimationsMatchRaylib(string relative)
    {
        var expected = RaylibImporters.Instance.ImportAnimations(Context(relative)); // raylib's CPU loader: no window needed
        var actual = Sdl3Importers.Instance.ImportAnimations(Context(relative));
        var ends = EarliestChannelEnds(relative);
        Assert.Equal(expected.Length, actual.Length);
        var mismatches = new List<string>();
        var worst = 0f;
        for (var a = 0; a < expected.Length; a++)
        {
            Assert.Equal(expected[a].Name, actual[a].Name);
            Assert.Equal(expected[a].BoneCount, actual[a].BoneCount);
            Assert.Equal(expected[a].Frames.Length, actual[a].Frames.Length);
            for (var f = 0; f < expected[a].Frames.Length && f / 60f < ends[a]; f++) // from a channel's last key on, M24 A8 differs
            {
                for (var b = 0; b < expected[a].BoneCount; b++)
                {
                    var e = expected[a].Frames[f][b];
                    var x = actual[a].Frames[f][b];
                    var d = MaxDiff(e, x);
                    worst = MathF.Max(worst, d);
                    if (!SameBits(e, x) && mismatches.Count < 10) mismatches.Add($"{expected[a].Name} frame {f} bone {b}: diff {d}");
                }
            }
        }
        // Arm64 fuses multiply-adds along the bone chain, so deep skeletons drift a little further there.
        var tolerance = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 1e-5f : 1e-3f;
        Assert.True(worst <= tolerance, $"worst difference {worst}");
        // Bit-identical on x64. On Arm64, raylib's C code is compiled with fused multiply-adds, so the last bit differs.
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64) Assert.True(mismatches.Count == 0, "Not bit-identical:\n" + string.Join("\n", mismatches));
    }

    [Fact]
    public void A_gltf_without_a_skin_has_no_animations_as_on_raylib()
    {
        var dir = Directory.CreateTempSubdirectory("yeti-anim-").FullName;
        try
        {
            var text = File.ReadAllText(Path.Combine(Root, "tests/Yeti.Backend.Sdl3.Tests/Fixtures/fixture.gltf"))
                .Replace("\"skins\"", "\"_skins\"", StringComparison.Ordinal).Replace("\"skin\": 0", "\"_skin\": 0", StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(dir, "noskin.gltf"), text);
            var e = Assert.Throws<InvalidDataException>(() => Sdl3Importers.Instance.ImportAnimations(Context(Path.Combine(dir, "noskin.gltf"))));
            Assert.Contains("No skeletal animations", e.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static float MaxDiff(PoseData a, PoseData b) => new[]
    {
        MathF.Abs(a.Translation.X - b.Translation.X), MathF.Abs(a.Translation.Y - b.Translation.Y), MathF.Abs(a.Translation.Z - b.Translation.Z),
        MathF.Abs(a.Rotation.X - b.Rotation.X), MathF.Abs(a.Rotation.Y - b.Rotation.Y), MathF.Abs(a.Rotation.Z - b.Rotation.Z), MathF.Abs(a.Rotation.W - b.Rotation.W),
        MathF.Abs(a.Scale.X - b.Scale.X), MathF.Abs(a.Scale.Y - b.Scale.Y), MathF.Abs(a.Scale.Z - b.Scale.Z),
    }.Max();

    private static bool SameBits(PoseData a, PoseData b) =>
        ImportSnapshot.Bits(a.Translation) == ImportSnapshot.Bits(b.Translation) && ImportSnapshot.Bits(a.Rotation) == ImportSnapshot.Bits(b.Rotation)
        && ImportSnapshot.Bits(a.Scale) == ImportSnapshot.Bits(b.Scale);

    /// <summary>The SDL3 import in the snapshot's form (what the raylib capture writes for <c>LoadModel</c>).</summary>
    private static List<string> Describe(CpuModel cpu)
    {
        var model = cpu.Model;
        var lines = new List<string> { $"meshes={model.MeshCount} materials={model.MaterialCount}" };
        for (var m = 0; m < model.MeshCount; m++) ImportSnapshot.Mesh(lines, $"mesh {m}: material={model.MeshMaterial[m]} ", model.Meshes[m]);
        for (var m = 0; m < model.MaterialCount; m++)
        {
            for (var i = 0; i < MaterialMaps.Count; i++)
            {
                var map = model.Materials[m].Maps[i];
                var entry = cpu.Textures.FindIndex(t => t.Material == m && t.Map == i);
                var texture = entry < 0 ? "none" : cpu.Textures[entry].Image is { } image ? ImportSnapshot.Texture(image.Width, image.Height, image.Pixels) : "white";
                if (ImportSnapshot.Map(m, i, texture, map.Color, map.Value) is { } line) lines.Add(line);
            }
        }
        lines.Add($"bones={model.Bones.Length}");
        // raylib's snapshot holds names as its 32-byte fields keep them; the importer keeps them whole (M24 A8, GltfSkinTests).
        for (var b = 0; b < model.Bones.Length; b++)
            lines.Add(ImportSnapshot.Bone(b, model.Bones[b] with { Name = RaylibName(model.Bones[b].Name) }, model.BindPose[b]));
        lines.Add($"bounds {ImportSnapshot.Bits(model.BoundsMin)} {ImportSnapshot.Bits(model.BoundsMax)}");
        return lines;
    }

    /// <summary>A name as raylib's 32-byte fields keep it: at most 31 UTF-8 bytes.</summary>
    private static string RaylibName(string name)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(name);
        return bytes.Length <= 31 ? name : System.Text.Encoding.UTF8.GetString(bytes, 0, 31);
    }

    /// <summary>
    /// Per animation of the file, the earliest time one of its channels ends (its sampler input's last key). From there
    /// on the importer holds each channel's last key, where raylib showed key 1 (M24 A8), so only earlier frames match.
    /// </summary>
    private static float[] EarliestChannelEnds(string relative)
    {
        var file = File.ReadAllBytes(Path.GetFullPath(relative, Root));
        using var doc = System.Text.Json.JsonDocument.Parse(GltfMaterials.Json(file).ToArray());
        var root = doc.RootElement;
        var accessors = root.GetProperty("accessors");
        float LastKey(int index)
        {
            var accessor = accessors[index];
            if (accessor.TryGetProperty("max", out var max)) return max[0].GetSingle();
            var view = root.GetProperty("bufferViews")[accessor.GetProperty("bufferView").GetInt32()];
            var uri = root.GetProperty("buffers")[view.GetProperty("buffer").GetInt32()].GetProperty("uri").GetString()!;
            var buffer = Convert.FromBase64String(uri[(uri.IndexOf(',', StringComparison.Ordinal) + 1)..]); // the fixtures' data URIs
            var offset = view.GetProperty("byteOffset").GetInt32() + (accessor.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0);
            return BitConverter.ToSingle(buffer, offset + (accessor.GetProperty("count").GetInt32() - 1) * 4);
        }
        return [.. root.GetProperty("animations").EnumerateArray().Select(a =>
            a.GetProperty("samplers").EnumerateArray().Select(s => LastKey(s.GetProperty("input").GetInt32())).DefaultIfEmpty(0f).Min())];
    }

    /// <summary>An asset load context for a file on disk (its constructor is internal to Yeti.Core).</summary>
    private static AssetLoadContext Context(string path)
    {
        var full = Path.GetFullPath(path, Root);
        return (AssetLoadContext)Activator.CreateInstance(typeof(AssetLoadContext), BindingFlags.NonPublic | BindingFlags.Instance, null,
            [full, false, null, null], null)!;
    }
}
