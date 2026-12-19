using System.Runtime.InteropServices;
using Raylib_cs;
using Rl = Raylib_cs.Raylib;

namespace Yeti.Backend.Raylib.Tests;

/// <summary>
/// M20 I1 (D-074): raylib's own default font, <c>GenMesh*</c> output and <c>LoadModel</c> results, which need its GL
/// context, against the C# ports in <c>Yeti.Backend</c> (live, byte for byte) and the snapshot the SDL3 importer tests
/// compare against on CI. Opens a hidden raylib window, so it runs only with <c>YETI_GUI_TESTS=1</c>;
/// <c>YETI_UPDATE_SNAPSHOTS=1</c> rewrites the snapshot instead of checking it.
/// </summary>
public unsafe class RaylibImportSnapshotTests
{
    [Fact]
    public void Raylib_default_font_meshes_and_models_match_the_ports_and_the_snapshot()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("YETI_GUI_TESTS") == "1", "GUI test: set YETI_GUI_TESTS=1 (opens a hidden raylib window, needs OpenGL 3.3)");
        var root = ImportSnapshot.RepoRoot(AppContext.BaseDirectory);
        var cwd = Environment.CurrentDirectory;
        Rl.SetTraceLogLevel(TraceLogLevel.Warning);
        Rl.SetConfigFlags(ConfigFlags.HiddenWindow);
        Rl.InitWindow(64, 64, "yeti import snapshot");
        try
        {
            Assert.True(Rl.IsWindowReady(), "raylib could not open a window");
            var lines = new List<string> { "# raylib 6.0 (Raylib-cs 8.1.0) imports, written by RaylibImportSnapshotTests with YETI_GUI_TESTS=1 YETI_UPDATE_SNAPSHOTS=1." };

            // The default font, read back from raylib's texture, and the shapes rectangle InitWindow picked (no MSAA).
            var font = Rl.GetFontDefault();
            var image = Rl.LoadImageFromTexture(font.Texture);
            var glyphs = new GlyphData[font.GlyphCount];
            var recs = new Rect[font.GlyphCount];
            for (var i = 0; i < font.GlyphCount; i++)
            {
                glyphs[i] = new GlyphData(font.Glyphs[i].Value, font.Glyphs[i].OffsetX, font.Glyphs[i].OffsetY, font.Glyphs[i].AdvanceX);
                recs[i] = new Rect(font.Recs[i].X, font.Recs[i].Y, font.Recs[i].Width, font.Recs[i].Height);
            }
            var shapes = Rl.GetShapesTextureRectangle();
            var raylibFont = new DefaultFontData(new FontData(font.BaseSize, font.GlyphPadding, glyphs, recs, RaylibImporters.ExpandGrayAlpha(image)),
                new Rect(shapes.X, shapes.Y, shapes.Width, shapes.Height));
            Rl.UnloadImage(image);
            var port = DefaultFont.Create(msaa: false);
            Assert.Equal(raylibFont.Font.Atlas.Pixels, port.Font.Atlas.Pixels);
            Assert.Equal(raylibFont.Font.Glyphs, port.Font.Glyphs);
            Assert.Equal(raylibFont.Font.Recs, port.Font.Recs);
            Assert.Equal(raylibFont.ShapesRect, port.ShapesRect);
            Assert.Equal((raylibFont.Font.BaseSize, raylibFont.Font.Padding), (port.Font.BaseSize, port.Font.Padding));
            lines.Add("== font");
            ImportSnapshot.Font(lines, raylibFont);

            // GenMesh*, against MeshGen stream by stream.
            foreach (var g in ImportSnapshot.GeneratedMeshes)
            {
                var native = g.Shape switch
                {
                    MeshPrimitive.Cube => Rl.GenMeshCube(g.A, g.B, g.C),
                    MeshPrimitive.Sphere => Rl.GenMeshSphere(g.A, g.I, g.J),
                    MeshPrimitive.Plane => Rl.GenMeshPlane(g.A, g.B, g.I, g.J),
                    _ => Rl.GenMeshCylinder(g.A, g.B, g.I),
                };
                var raylib = RaylibImporters.CopyMesh(native);
                Rl.UnloadMesh(native);
                var key = ImportSnapshot.GeneratedKey(g);
                AssertSameMesh(key, raylib, MeshGen.Generate(g.Shape, g.A, g.B, g.C, g.I, g.J));
                lines.Add("== " + key);
                ImportSnapshot.Mesh(lines, "", raylib);
            }

            // LoadModel: what the SDL3 importer has to reproduce.
            foreach (var relative in ImportSnapshot.Models)
            {
                lines.Add("== model " + relative.Replace('\\', '/'));
                Describe(lines, Path.Combine(root, relative));
            }

            var path = Path.Combine(root, ImportSnapshot.RelativePath);
            if (Environment.GetEnvironmentVariable("YETI_UPDATE_SNAPSHOTS") == "1")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, string.Join("\n", lines) + "\n");
            }
            else Assert.Equal(File.ReadAllLines(path).Skip(1), lines.Skip(1)); // the header comment may change
        }
        finally
        {
            Rl.CloseWindow();
            Environment.CurrentDirectory = cwd; // raylib's OBJ loader changes directory while it loads
        }
    }

    private static void AssertSameMesh(string key, MeshData expected, MeshData actual)
    {
        Assert.True(expected.VertexCount == actual.VertexCount, $"{key}: {actual.VertexCount} vertices, raylib has {expected.VertexCount}");
        Assert.True(expected.TriangleCount == actual.TriangleCount, $"{key}: {actual.TriangleCount} triangles, raylib has {expected.TriangleCount}");
        Same("positions", expected.Vertices, actual.Vertices);
        Same("texcoords", expected.TexCoords, actual.TexCoords);
        Same("normals", expected.Normals, actual.Normals);
        Same("tangents", expected.Tangents, actual.Tangents);
        Same("colors", expected.Colors, actual.Colors);
        Same("indices", expected.Indices, actual.Indices);

        void Same<T>(string stream, T[]? e, T[]? a) where T : unmanaged
        {
            Assert.True((e == null) == (a == null), $"{key} {stream}: raylib has {(e == null ? "none" : "some")}");
            if (e == null || a == null) return;
            Assert.True(e.Length == a.Length, $"{key} {stream}: {a.Length} values, raylib has {e.Length}");
            var eb = MemoryMarshal.AsBytes(e.AsSpan());
            var ab = MemoryMarshal.AsBytes(a.AsSpan());
            var size = eb.Length / e.Length;
            for (var i = 0; i < e.Length; i++)
                Assert.True(eb.Slice(i * size, size).SequenceEqual(ab.Slice(i * size, size)), $"{key} {stream}[{i}]: {a[i]}, raylib has {e[i]}");
        }
    }

    private static void Describe(List<string> lines, string path)
    {
        var model = Rl.LoadModel(path);
        try
        {
            Assert.True(model.MeshCount > 0, "raylib could not load " + path);
            lines.Add($"meshes={model.MeshCount} materials={model.MaterialCount}");
            for (var m = 0; m < model.MeshCount; m++)
                ImportSnapshot.Mesh(lines, $"mesh {m}: material={model.MeshMaterial[m]} ", RaylibImporters.CopyMesh(model.Meshes[m]));
            var white = Rlgl.GetTextureIdDefault();
            for (var m = 0; m < model.MaterialCount; m++)
            {
                for (var i = 0; i < MaterialMaps.Count; i++)
                {
                    var map = model.Materials[m].Maps[i];
                    var texture = map.Texture.Id == 0 ? "none" : map.Texture.Id == white ? "white" : Read(map.Texture);
                    if (ImportSnapshot.Map(m, i, texture, new Color(map.Color.R, map.Color.G, map.Color.B, map.Color.A), map.Value) is { } line) lines.Add(line);
                }
            }
            var skeleton = model.Skeleton;
            lines.Add($"bones={skeleton.BoneCount}");
            for (var b = 0; b < skeleton.BoneCount; b++)
                lines.Add(ImportSnapshot.Bone(b, new BoneData(skeleton.Bones[b].NameToString(), skeleton.Bones[b].Parent), *(PoseData*)&skeleton.BindPose[b]));
            var box = Rl.GetModelBoundingBox(model);
            lines.Add($"bounds {ImportSnapshot.Bits(box.Min)} {ImportSnapshot.Bits(box.Max)}");
        }
        finally
        {
            for (var m = 0; m < model.MaterialCount; m++)
            {
                for (var i = 0; i < MaterialMaps.Count; i++)
                {
                    var id = model.Materials[m].Maps[i].Texture.Id;
                    if (id != 0 && id != Rlgl.GetTextureIdDefault()) Rl.UnloadTexture(model.Materials[m].Maps[i].Texture);
                }
            }
            Rl.UnloadModel(model);
        }
    }

    private static string Read(Texture2D texture)
    {
        var image = Rl.LoadImageFromTexture(texture);
        Rl.ImageFormat(ref image, PixelFormat.UncompressedR8G8B8A8);
        try
        {
            return ImportSnapshot.Texture(image.Width, image.Height, new ReadOnlySpan<byte>(image.Data, image.Width * image.Height * 4));
        }
        finally
        {
            Rl.UnloadImage(image);
        }
    }
}
