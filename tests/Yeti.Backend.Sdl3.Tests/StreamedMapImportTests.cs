using System.Buffers.Binary;
using System.Reflection;
using System.Text;
using Yeti.Assets;

namespace Yeti.Backend.Sdl3.Tests;

/// <summary>
/// M24 A7: the glTF importer says where each mipmapped material map's image can be read again (a side file, a byte range of
/// a GLB), and makes it with only its smallest mips when asked.
/// </summary>
public sealed class StreamedMapImportTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("yeti-streamed-map-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static byte[] Png(int size)
    {
        var pixels = new byte[size * size * 4];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i % 4 == 3 ? 255 : 40 * (i % 4 + 1)); // 40, 80, 120, 255
        return PngEncoder.Encode(size, size, pixels);
    }

    private const string Rest = """
        "asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{"mesh":0}],
        "meshes":[{"primitives":[{"attributes":{"POSITION":0},"material":0}]}],
        "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[1,1,0]}],
        "materials":[{"pbrMetallicRoughness":{"baseColorTexture":{"index":0},"metallicRoughnessTexture":{"index":0}}}],
        "textures":[{"source":0}]
        """;

    private static byte[] Triangle()
    {
        var bytes = new byte[36];
        float[] p = [0, 0, 0, 1, 0, 0, 0, 1, 0];
        for (var i = 0; i < p.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4), p[i]);
        return bytes;
    }

    private ModelData Import(string name, RecordingDevice device, int startBytes)
    {
        var context = (AssetLoadContext)Activator.CreateInstance(typeof(AssetLoadContext), BindingFlags.NonPublic | BindingFlags.Instance, null,
            [Path.Combine(_root, name), false, null, null], null)!;
        return Sdl3Importers.Instance.ImportModel(context, null, device, startBytes);
    }

    [Fact]
    public void Maps_name_their_side_file_and_start_small_when_asked()
    {
        File.WriteAllBytes(Path.Combine(_root, "wood grain.png"), Png(64));
        File.WriteAllBytes(Path.Combine(_root, "t.bin"), Triangle());
        File.WriteAllText(Path.Combine(_root, "t.gltf"),
            $$"""{ {{Rest}}, "images":[{"uri":"wood%20grain.png"}], "buffers":[{"uri":"t.bin","byteLength":36}], "bufferViews":[{"buffer":0,"byteLength":36}] }""");
        using var device = new RecordingDevice();
        var model = Import("t.gltf", device, startBytes: 2000);
        Assert.Equal([ImageChannel.All, ImageChannel.Blue, ImageChannel.Green], model.Streamed.OrderBy(m => m.Map).Select(m => m.Source.Channel));
        foreach (var map in model.Streamed)
        {
            Assert.Equal(("wood grain.png", 0L, -1, ".png"), (Path.GetFileName(map.Source.Path), map.Source.Offset, map.Source.Length, map.Source.Extension));
            var desc = device.Describe(model.Materials[map.Material].Maps[map.Map].Texture);
            Assert.Equal((64, 2, 16, 5), (map.Width, map.Top, desc.Width, desc.MipLevels));
        }
        var whole = Import("t.gltf", device, startBytes: 0);
        Assert.All(whole.Streamed, m => Assert.Equal((0, 64), (m.Top, device.Describe(whole.Materials[m.Material].Maps[m.Map].Texture).Width)));
    }

    [Fact]
    public void Maps_inside_a_glb_name_their_byte_range_and_data_uris_load_whole()
    {
        var png = Png(32);
        var bin = Triangle().Concat(png).Concat(new byte[(4 - png.Length % 4) % 4]).ToArray();
        var json = Encoding.UTF8.GetBytes($$"""{ {{Rest}}, "images":[{"bufferView":1,"mimeType":"image/png"}], "buffers":[{"byteLength":{{bin.Length}}}], "bufferViews":[{"buffer":0,"byteLength":36},{"buffer":0,"byteOffset":36,"byteLength":{{png.Length}}}] }""");
        json = [.. json, .. Enumerable.Repeat((byte)' ', (4 - json.Length % 4) % 4)];
        using (var file = new BinaryWriter(File.Create(Path.Combine(_root, "t.glb"))))
        {
            foreach (var v in new[] { 0x46546C67u, 2u, (uint)(28 + json.Length + bin.Length), (uint)json.Length, 0x4E4F534Au }) file.Write(v);
            file.Write(json);
            file.Write((uint)bin.Length);
            file.Write(0x004E4942u);
            file.Write(bin);
        }
        using var device = new RecordingDevice();
        var source = Import("t.glb", device, 0).Streamed[0].Source;
        Assert.Equal(png, File.ReadAllBytes(source.Path).AsSpan((int)source.Offset, source.Length).ToArray());

        File.WriteAllBytes(Path.Combine(_root, "t.bin"), Triangle());
        File.WriteAllText(Path.Combine(_root, "d.gltf"),
            $$"""{ {{Rest}}, "images":[{"uri":"data:image/png;base64,{{Convert.ToBase64String(png)}}"}], "buffers":[{"uri":"t.bin","byteLength":36}], "bufferViews":[{"buffer":0,"byteLength":36}] }""");
        var inline = Import("d.gltf", device, startBytes: 100);
        Assert.Empty(inline.Streamed);
        Assert.Equal(32, device.Describe(inline.Materials[1].Maps[0].Texture).Width);
    }
}
