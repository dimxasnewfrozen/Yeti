using System.Numerics;
using SharpGLTF.Schema2;
using Xunit;
using Yeti.Assets;
using Yeti.Import.Fbx;

namespace Yeti.Import.Tests;

/// <summary>
/// FBX to GLB (FB2). The fixture skinned-quad.fbx is hand-written ASCII FBX made for these tests, and skinned-quad.gltf
/// is the same scene written as glTF by hand; both are MIT like the rest of Yeti. The converted GLB is read back with
/// SharpGLTF, which validates it, and compared with the glTF.
/// </summary>
public class FbxImportTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    /// <summary>
    /// The native converter is built from source (native/ufbx/build.*), not committed. Locally the FBX tests skip when it
    /// hasn't been built; in CI (CI=true), where the build step makes it, a missing library is a failure.
    /// </summary>
    private static void RequireNative()
    {
        if (FbxConverter.IsAvailable) return;
        if (Environment.GetEnvironmentVariable("CI") is "true" or "1")
            Assert.Fail("yeti_fbx native library missing in CI: native/ufbx/build.* must run before the tests");
        Assert.Skip("yeti_fbx isn't built here: run native/ufbx/build.ps1 (Windows) or build.sh (Linux/macOS)");
    }

    private static ModelRoot Convert(out List<string> warnings, ImportSettings? settings = null)
    {
        warnings = [];
        var glb = FbxConverter.ConvertToGlb(File.ReadAllBytes(Fixture("skinned-quad.fbx")), settings, null, warnings);
        return ModelRoot.ParseGLB(glb); // SharpGLTF validates the GLB as it reads it
    }

    [Fact]
    public void Native_library_is_ufbx_0_23_2()
    {
        RequireNative();
        Assert.Equal("0.23.2", FbxConverter.NativeVersion);
    }

    [Fact]
    public void Converted_fbx_matches_the_equivalent_gltf()
    {
        RequireNative();
        var fbx = Convert(out var warnings);
        var gltf = ModelRoot.Load(Fixture("skinned-quad.gltf"));

        Assert.Equal(gltf.LogicalNodes.Count, fbx.LogicalNodes.Count);
        Assert.Equal(gltf.LogicalMeshes.Count, fbx.LogicalMeshes.Count);
        Assert.Equal(gltf.LogicalSkins.Count, fbx.LogicalSkins.Count);
        Assert.Equal(gltf.LogicalAnimations.Count, fbx.LogicalAnimations.Count);
        Assert.Equal(gltf.LogicalMaterials.Count, fbx.LogicalMaterials.Count);
        Assert.Empty(warnings);

        // Mesh: one primitive, the same 4 welded vertices (as a set) and 2 triangles, skinned.
        var a = gltf.LogicalMeshes[0].Primitives;
        var b = fbx.LogicalMeshes[0].Primitives;
        Assert.Equal(a.Count, b.Count);
        var pa = a[0].GetVertexAccessor("POSITION").AsVector3Array().ToHashSet();
        var pb = b[0].GetVertexAccessor("POSITION").AsVector3Array().Select(Round).ToHashSet();
        Assert.Equal(pa, pb);
        Assert.Equal(a[0].GetIndices().Count, b[0].GetIndices().Count);
        foreach (var attribute in new[] { "NORMAL", "TEXCOORD_0", "JOINTS_0", "WEIGHTS_0" })
            Assert.NotNull(b[0].GetVertexAccessor(attribute));

        // UVs follow glTF's top-left origin: the vertex at the top of the quad (y = 2) has v = 0.
        var positions = b[0].GetVertexAccessor("POSITION").AsVector3Array();
        var uvs = b[0].GetVertexAccessor("TEXCOORD_0").AsVector2Array();
        for (var i = 0; i < positions.Count; i++)
            Assert.Equal(positions[i].Y > 1 ? 0f : 1f, uvs[i].Y, 4);

        // Skin weights: the bottom vertices follow Root only; the top ones split evenly between Root and Tip.
        var weights = b[0].GetVertexAccessor("WEIGHTS_0").AsVector4Array();
        for (var i = 0; i < positions.Count; i++)
            Assert.Equal(positions[i].Y > 1 ? 0.5f : 1f, weights[i].X, 4);

        // Skin: the same joints by name, and the same inverse bind matrices.
        var sa = gltf.LogicalSkins[0];
        var sb = fbx.LogicalSkins[0];
        Assert.Equal(sa.JointsCount, sb.JointsCount);
        for (var j = 0; j < sa.JointsCount; j++)
        {
            Assert.Equal(sa.GetJoint(j).Joint.Name, sb.GetJoint(j).Joint.Name);
            AssertNear(sa.GetJoint(j).InverseBindMatrix, sb.GetJoint(j).InverseBindMatrix);
        }
        Assert.Equal("Tip", fbx.LogicalNodes.Single(n => n.Name == "Root").VisualChildren.Single().Name);
        Assert.Equal(new Vector3(0, 1, 0), Round(fbx.LogicalNodes.Single(n => n.Name == "Tip").LocalTransform.Translation));

        // Animation: one clip, "Wave", one channel (Tip's rotation; nothing else moves), 45 degrees about Z at the end.
        var clip = fbx.LogicalAnimations[0];
        Assert.Equal("Wave", clip.Name);
        Assert.Equal(gltf.LogicalAnimations[0].Channels.Count, clip.Channels.Count);
        var tip = fbx.LogicalNodes.Single(n => n.Name == "Tip");
        Assert.Equal(1f, clip.Duration, 3);
        var expected = gltf.LogicalAnimations[0].FindRotationChannel(gltf.LogicalNodes.Single(n => n.Name == "Tip")).GetRotationSampler().CreateCurveSampler().GetPoint(1f);
        var actual = clip.FindRotationChannel(tip).GetRotationSampler().CreateCurveSampler().GetPoint(1f);
        Assert.True(MathF.Abs(Quaternion.Dot(expected, actual)) > 0.9999f, $"Tip rotation {actual}, expected {expected}");
        var half = clip.FindRotationChannel(tip).GetRotationSampler().CreateCurveSampler().GetPoint(0.5f);
        Assert.Equal(MathF.Sin(MathF.PI / 16), half.Z, 2);             // 22.5 degrees halfway

        // Material: the red Phong becomes an opaque red metallic-roughness material.
        var material = fbx.LogicalMaterials[0];
        Assert.Equal("Red", material.Name);
        Assert.Equal(new Vector4(1, 0, 0, 1), material.FindChannel("BaseColor")!.Value.Color);
        Assert.Equal(AlphaMode.OPAQUE, material.Alpha);
        Assert.Same(material, b[0].Material);
    }

    [Fact]
    public void Frame_rate_and_scale_come_from_the_settings()
    {
        RequireNative();
        var model = Convert(out _, new ImportSettings { FrameRate = 10, Scale = 2 });
        var tip = model.LogicalNodes.Single(n => n.Name == "Tip");
        var keys = model.LogicalAnimations[0].FindRotationChannel(tip).GetRotationSampler().GetLinearKeys().Count();
        Assert.Equal(11, keys);                                          // 0, 0.1 ... 1 s
        var wrapper = model.DefaultScene.VisualChildren.Single();
        Assert.Equal("FbxImportScale", wrapper.Name);
        Assert.Equal(new Vector3(2), wrapper.LocalTransform.Scale);
    }

    [Fact]
    public void Processor_imports_fbx_through_the_cache()
    {
        RequireNative();
        var dir = Path.Combine(Path.GetTempPath(), "yeti-fbx-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var source = Path.Combine(dir, "hero.fbx");
            File.Copy(Fixture("skinned-quad.fbx"), source);
            var pipeline = new ImportPipeline(ImportCache.ForProject(dir)).Add(new FbxProcessor());
            var first = pipeline.Import(source);
            Assert.EndsWith(".glb", first.ProductPath);
            Assert.Single(ModelRoot.ParseGLB(File.ReadAllBytes(first.ProductPath!)).LogicalSkins);
            Assert.True(pipeline.Import(source).FromCache);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    public static TheoryData<string, byte[]> MalformedFiles()
    {
        var fixture = File.ReadAllBytes(Fixture("skinned-quad.fbx"));
        var binaryHeader = "Kaydara FBX Binary  \0\x1a\0"u8.ToArray();
        var random = new byte[4096];
        new Random(1234).NextBytes(random);
        var badIndices = System.Text.Encoding.ASCII.GetBytes(System.Text.Encoding.ASCII.GetString(fixture)
            .Replace("a: 0,1,2,-4", "a: 0,1,99999999,-2147483648"));
        return new TheoryData<string, byte[]>
        {
            { "random bytes", random },
            { "truncated text", fixture[..(fixture.Length / 3)] },
            { "binary header then garbage", [.. binaryHeader, 0xE8, 0x1C, 0, 0, .. random[..200]] },
            { "binary header with a huge node length", [.. binaryHeader, 0xE8, 0x1C, 0, 0, 0xFF, 0xFF, 0xFF, 0x7F, 0xFF, 0xFF, 0xFF, 0x7F, 0xFF, 0xFF, 0xFF, 0x7F, 3, (byte)'A', (byte)'B', (byte)'C'] },
            { "out-of-range indices", badIndices },
        };
    }

    [Theory]
    [MemberData(nameof(MalformedFiles))]
    public void Malformed_fbx_fails_cleanly_or_converts_safely(string what, byte[] data)
    {
        RequireNative();
        try
        {
            var glb = FbxConverter.ConvertToGlb(data);
            ModelRoot.ParseGLB(glb); // whatever ufbx salvaged must still be a valid GLB
        }
        catch (InvalidDataException e)
        {
            Assert.False(string.IsNullOrWhiteSpace(e.Message), what);
        }
    }

    [Fact]
    public void Limits_refuse_oversized_files()
    {
        RequireNative();
        var fixture = File.ReadAllBytes(Fixture("skinned-quad.fbx"));
        Assert.Throws<InvalidDataException>(() => FbxConverter.ConvertToGlb([]));
        Assert.Contains("MaxFileBytes", Assert.Throws<InvalidDataException>(() => FbxConverter.ConvertToGlb(fixture, null, new FbxImportOptions { MaxFileBytes = 100 })).Message);
        Assert.Contains("MaxNodes", Assert.Throws<InvalidDataException>(() => FbxConverter.ConvertToGlb(fixture, null, new FbxImportOptions { MaxNodes = 1 })).Message);
        Assert.Contains("MaxCorners", Assert.Throws<InvalidDataException>(() => FbxConverter.ConvertToGlb(fixture, null, new FbxImportOptions { MaxCorners = 3 })).Message);
        Assert.Contains("MaxAnimationKeys", Assert.Throws<InvalidDataException>(() => FbxConverter.ConvertToGlb(fixture, new ImportSettings { FrameRate = 1000 }, new FbxImportOptions { MaxAnimationKeys = 10 })).Message);
    }

    [Theory]
    [InlineData("textures/rock.png", "textures/rock.png", false)]
    [InlineData("textures\\rock 2.png", "textures/rock%202.png", false)]
    [InlineData("C:\\Users\\artist\\rock.png", "rock.png", true)]
    [InlineData("/home/artist/rock.png", "rock.png", true)]
    [InlineData("../../secret/rock.png", "rock.png", true)]
    [InlineData("./a/./b.png", "a/b.png", false)]
    [InlineData("", null, false)]
    [InlineData("..", null, true)]
    public void Texture_paths_stay_relative_and_inside(string path, string? expected, bool noted)
    {
        Assert.Equal(expected, FbxConverter.SafeUri(path, out var note));
        Assert.Equal(noted, note is not null);
    }

    private sealed class MemoryFiles(Dictionary<string, byte[]> files) : IFileProvider
    {
        public bool Exists(string path) => files.ContainsKey(path);
        public Stream OpenRead(string path) => new MemoryStream(files[path]);
        public IEnumerable<string> EnumerateFiles(string directory, bool recursive = true) => files.Keys;
    }

    [Fact]
    public void Runtime_files_convert_on_request_and_pass_everything_else_through()
    {
        RequireNative();
        var inner = new MemoryFiles(new() { ["/a/hero.fbx"] = File.ReadAllBytes(Fixture("skinned-quad.fbx")), ["/a/x.png"] = [1, 2, 3] });
        IFileProvider files = new FbxRuntimeFiles(inner);
        Assert.True(files.Exists("/a/hero.fbx.glb"));
        Assert.False(files.Exists("/a/other.fbx.glb"));
        Assert.Equal([1, 2, 3], files.ReadAllBytes("/a/x.png"));
        var glb = files.ReadAllBytes("/a/hero.fbx.glb");
        Assert.Same(glb, files.ReadAllBytes("/a/hero.fbx.glb"));         // converted once
        Assert.Single(ModelRoot.ParseGLB(glb).LogicalAnimations);
    }

    private static Vector3 Round(Vector3 v) => new(MathF.Round(v.X, 4) + 0f, MathF.Round(v.Y, 4) + 0f, MathF.Round(v.Z, 4) + 0f);

    private static void AssertNear(Matrix4x4 a, Matrix4x4 b)
    {
        for (var r = 0; r < 4; r++)
            for (var c = 0; c < 4; c++)
                Assert.Equal(a[r, c], b[r, c], 4);
    }
}
