using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace Wildwood.Client;

/// <summary>
/// An old broadleaf tree, baked by the build-world tool into a glTF model (a <c>.gltf</c> and its <c>.bin</c>): a tall,
/// flared, slightly bent trunk with the bark texture set, a handful of limbs, and crossed leaf cards in clusters at the
/// limbs' ends and the crown (the generated leaf texture, alpha-tested, two-sided). Vertex colours carry wind weights
/// for the coming wind step: red the trunk's sway (0 at the root, 1 at the top), green the limbs' bend, blue the leaves'
/// flutter.
/// </summary>
internal static class TreeModel
{
    private sealed class Part
    {
        public readonly List<Vector3> Positions = [], Normals = [];
        public readonly List<Vector2> Uvs = [];
        public readonly List<Vector4> Colors = [];
        public readonly List<int> Indices = [];
    }

    public static void Write(string directory, string name, int seed)
    {
        var random = new Random(seed);
        var bark = new Part();
        var leaves = new Part();
        var height = 17f + 6f * random.NextSingle();
        var radius = 0.62f + 0.2f * random.NextSingle();
        var bendPhase = random.NextSingle() * MathF.Tau;
        Vector3 Axis(float y) => new(0.35f * MathF.Sin(y * 0.13f + bendPhase), y, 0.25f * MathF.Cos(y * 0.11f + bendPhase));
        float TrunkRadius(float y) => radius * (1f - 0.72f * y / height) * (1f + 0.7f * MathF.Exp(-y / 0.7f));

        // The trunk: 14 rings of 12 sides, the bark repeating every 2 m up and twice around.
        const int rings = 14, sides = 12;
        for (var r = 0; r <= rings; r++)
        {
            var y = height * r / rings;
            var center = Axis(y);
            for (var s = 0; s <= sides; s++)
            {
                var a = MathF.Tau * s / sides;
                var n = new Vector3(MathF.Cos(a), 0, MathF.Sin(a));
                var wobble = 1f + 0.06f * MathF.Sin(a * 3f + y * 0.7f + seed);
                bark.Positions.Add(center + n * TrunkRadius(y) * wobble);
                bark.Normals.Add(n);
                bark.Uvs.Add(new Vector2(2f * s / sides, -y / 2f));
                bark.Colors.Add(new Vector4(y / height, 0, 0, 1));
            }
        }
        Grid(bark, 0, rings, sides);

        // Limbs from the upper trunk, each a short tapered tube ending in leaf clusters.
        var limbs = 6 + random.Next(3);
        for (var l = 0; l < limbs; l++)
        {
            var y0 = height * (0.48f + 0.36f * l / limbs) + random.NextSingle();
            var yaw = l * 2.4f + random.NextSingle() * 0.6f;
            var outward = new Vector3(MathF.Cos(yaw), 0, MathF.Sin(yaw));
            var dir = Vector3.Normalize(outward + new Vector3(0, 0.55f + 0.4f * random.NextSingle(), 0));
            var length = 3.5f + 3f * random.NextSingle();
            var start = Axis(y0);
            var r0 = TrunkRadius(y0) * 0.45f;
            var first = bark.Positions.Count;
            const int limbRings = 4, limbSides = 6;
            var side = Vector3.Normalize(Vector3.Cross(dir, Vector3.UnitY));
            var up = Vector3.Cross(side, dir);
            for (var r = 0; r <= limbRings; r++)
            {
                var t = (float)r / limbRings;
                var c = start + dir * length * t + new Vector3(0, -0.4f * t * t, 0);
                for (var s = 0; s <= limbSides; s++)
                {
                    var a = MathF.Tau * s / limbSides;
                    var n = side * MathF.Cos(a) + up * MathF.Sin(a);
                    bark.Positions.Add(c + n * r0 * (1f - 0.75f * t));
                    bark.Normals.Add(n);
                    bark.Uvs.Add(new Vector2((float)s / limbSides, -t * length / 2f));
                    bark.Colors.Add(new Vector4(y0 / height, t, 0, 1));
                }
            }
            Grid(bark, first, limbRings, limbSides);
            for (var k = 0; k < 4; k++)
            {
                var t = 0.45f + 0.18f * k;
                Cluster(leaves, start + dir * length * t + new Vector3(0, 0.6f, 0), 2.6f + random.NextSingle(), random, y0 / height, t);
            }
        }
        // The crown over the top.
        for (var k = 0; k < 7; k++)
        {
            var a = k * 0.9f;
            var at = Axis(height * 0.95f) + new Vector3(MathF.Cos(a), 0.3f * k / 7f, MathF.Sin(a)) * (k == 0 ? 0f : 2.2f);
            Cluster(leaves, at, 3f + random.NextSingle(), random, 1f, 1f);
        }
        WriteGltf(directory, name, bark, leaves);
    }

    /// <summary>Quads between consecutive rings of <paramref name="sides"/> + 1 vertices.</summary>
    private static void Grid(Part part, int first, int rings, int sides)
    {
        for (var r = 0; r < rings; r++)
            for (var s = 0; s < sides; s++)
            {
                int a = first + r * (sides + 1) + s, b = a + sides + 1;
                part.Indices.AddRange([a, b, a + 1, a + 1, b, b + 1]);
            }
    }

    /// <summary>Three crossed leaf cards around <paramref name="center"/>, with normals bent outwards for a rounder crown.</summary>
    private static void Cluster(Part part, Vector3 center, float size, Random random, float sway, float bend)
    {
        for (var c = 0; c < 3; c++)
        {
            var yaw = random.NextSingle() * MathF.Tau;
            var tilt = (random.NextSingle() - 0.5f) * 0.9f;
            var rotation = Quaternion.CreateFromYawPitchRoll(yaw, tilt, (random.NextSingle() - 0.5f) * 0.5f);
            var right = Vector3.Transform(Vector3.UnitX, rotation) * size * 0.5f;
            var up = Vector3.Transform(Vector3.UnitY, rotation) * size * 0.5f;
            var outward = center with { Y = 0 };
            var normal = Vector3.Normalize((outward.LengthSquared() > 0.01f ? Vector3.Normalize(outward) : Vector3.Zero) + Vector3.UnitY * 0.8f);
            var first = part.Positions.Count;
            Vector2[] corners = [new(-1, -1), new(1, -1), new(1, 1), new(-1, 1)];
            foreach (var k in corners)
            {
                part.Positions.Add(center + right * k.X + up * k.Y);
                part.Normals.Add(normal);
                part.Uvs.Add(new Vector2((k.X + 1) * 0.5f, 1f - (k.Y + 1) * 0.5f));
                part.Colors.Add(new Vector4(sway, bend, 1f, 1f));
            }
            part.Indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
        }
    }

    private static void WriteGltf(string directory, string name, Part bark, Part leaves)
    {
        using var bin = new MemoryStream();
        var views = new List<string>();
        var accessors = new List<string>();
        int View(byte[] bytes, int target)
        {
            while (bin.Length % 4 != 0) bin.WriteByte(0);
            var offset = bin.Length;
            bin.Write(bytes);
            views.Add(string.Create(CultureInfo.InvariantCulture, $"{{\"buffer\":0,\"byteOffset\":{offset},\"byteLength\":{bytes.Length},\"target\":{target}}}"));
            return views.Count - 1;
        }
        int Accessor(int view, int componentType, int count, string type, string extra = "")
        {
            accessors.Add(string.Create(CultureInfo.InvariantCulture, $"{{\"bufferView\":{view},\"componentType\":{componentType},\"count\":{count},\"type\":\"{type}\"{extra}}}"));
            return accessors.Count - 1;
        }
        static byte[] Floats(IEnumerable<float> values) => [.. values.SelectMany(BitConverter.GetBytes)];
        string Primitive(Part part, int material)
        {
            var min = part.Positions.Aggregate(new Vector3(float.MaxValue), Vector3.Min);
            var max = part.Positions.Aggregate(new Vector3(float.MinValue), Vector3.Max);
            var bounds = string.Create(CultureInfo.InvariantCulture, $",\"min\":[{min.X},{min.Y},{min.Z}],\"max\":[{max.X},{max.Y},{max.Z}]");
            var position = Accessor(View(Floats(part.Positions.SelectMany(v => new[] { v.X, v.Y, v.Z })), 34962), 5126, part.Positions.Count, "VEC3", bounds);
            var normal = Accessor(View(Floats(part.Normals.SelectMany(v => new[] { v.X, v.Y, v.Z })), 34962), 5126, part.Normals.Count, "VEC3");
            var uv = Accessor(View(Floats(part.Uvs.SelectMany(v => new[] { v.X, v.Y })), 34962), 5126, part.Uvs.Count, "VEC2");
            var color = Accessor(View(Floats(part.Colors.SelectMany(v => new[] { v.X, v.Y, v.Z, v.W })), 34962), 5126, part.Colors.Count, "VEC4");
            var index = Accessor(View([.. part.Indices.SelectMany(i => BitConverter.GetBytes((ushort)i))], 34963), 5123, part.Indices.Count, "SCALAR"); // 16-bit: every loader reads it
            return $"{{\"attributes\":{{\"POSITION\":{position},\"NORMAL\":{normal},\"TEXCOORD_0\":{uv},\"COLOR_0\":{color}}},\"indices\":{index},\"material\":{material}}}";
        }
        var primitives = $"{Primitive(bark, 0)},{Primitive(leaves, 1)}";
        File.WriteAllBytes(Path.Combine(directory, name + ".bin"), bin.ToArray());
        var json = new StringBuilder();
        json.Append("{\"asset\":{\"version\":\"2.0\",\"generator\":\"Wildwood build-world (CC0)\"},\"scene\":0,\"scenes\":[{\"nodes\":[0]}],");
        json.Append(CultureInfo.InvariantCulture, $"\"nodes\":[{{\"name\":\"{name}\",\"mesh\":0}}],\"meshes\":[{{\"name\":\"{name}\",\"primitives\":[{primitives}]}}],");
        json.Append("\"materials\":[");
        json.Append("{\"name\":\"bark\",\"pbrMetallicRoughness\":{\"baseColorTexture\":{\"index\":0},\"metallicRoughnessTexture\":{\"index\":2},\"metallicFactor\":0,\"roughnessFactor\":1},\"normalTexture\":{\"index\":1},\"occlusionTexture\":{\"index\":2}},");
        json.Append("{\"name\":\"leaves\",\"pbrMetallicRoughness\":{\"baseColorTexture\":{\"index\":3},\"metallicFactor\":0,\"roughnessFactor\":0.75},\"alphaMode\":\"MASK\",\"alphaCutoff\":0.5,\"doubleSided\":true}],");
        json.Append("\"samplers\":[{\"magFilter\":9729,\"minFilter\":9987,\"wrapS\":10497,\"wrapT\":10497}],");
        json.Append("\"textures\":[{\"sampler\":0,\"source\":0},{\"sampler\":0,\"source\":1},{\"sampler\":0,\"source\":2},{\"sampler\":0,\"source\":3}],");
        json.Append("\"images\":[{\"uri\":\"bark_brown_02_diff_1k.png\"},{\"uri\":\"bark_brown_02_nor_gl_1k.png\"},{\"uri\":\"bark_brown_02_arm_1k.png\"},{\"uri\":\"leaves.png\"}],");
        json.Append(CultureInfo.InvariantCulture, $"\"buffers\":[{{\"uri\":\"{name}.bin\",\"byteLength\":{bin.Length}}}],");
        json.Append(CultureInfo.InvariantCulture, $"\"bufferViews\":[{string.Join(",", views)}],\"accessors\":[{string.Join(",", accessors)}]}}");
        File.WriteAllText(Path.Combine(directory, name + ".gltf"), json.ToString());
    }
}

/// <summary>A minimal PNG writer (8-bit RGBA, no filtering) for the textures the build-world tool generates.</summary>
internal static class Png
{
    private static readonly uint[] Table = MakeTable();

    public static void Write(string path, int width, int height, byte[] rgba)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.SmallestSize, leaveOpen: true))
            for (var y = 0; y < height; y++)
            {
                z.WriteByte(0);
                z.Write(rgba, y * width * 4, width * 4);
            }
        using var file = File.Create(path);
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BigEndian(header, 0, (uint)width);
        BigEndian(header, 4, (uint)height);
        (header[8], header[9]) = (8, 6);
        Chunk(file, "IHDR", header);
        Chunk(file, "IDAT", raw.ToArray());
        Chunk(file, "IEND", []);
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var head = new byte[8];
        BigEndian(head, 0, (uint)data.Length);
        Encoding.ASCII.GetBytes(type, 0, 4, head, 4);
        s.Write(head);
        s.Write(data);
        var crc = 0xFFFFFFFFu;
        foreach (var b in head.AsSpan(4)) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        var tail = new byte[4];
        BigEndian(tail, 0, crc ^ 0xFFFFFFFFu);
        s.Write(tail);
    }

    private static void BigEndian(byte[] b, int at, uint v) => (b[at], b[at + 1], b[at + 2], b[at + 3]) = ((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);

    private static uint[] MakeTable()
    {
        var table = new uint[256];
        for (var n = 0u; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}

/// <summary>The sounds, synthesized by the build-world tool (CC0): the forest's wind and birds, the bow, the arrows, the stag.</summary>
internal static class GeneratedSounds
{
    public const int Rate = 22050;

    public static IEnumerable<(string Name, short[] Samples)> All()
    {
        yield return ("forest-wind.wav", Wind());
        yield return ("bird-a.wav", Bird(1, 2600f, 3800f, 3, 0.09f));
        yield return ("bird-b.wav", Bird(2, 3400f, 2500f, 2, 0.14f));
        yield return ("bird-c.wav", Bird(3, 4200f, 4800f, 5, 0.05f));
        yield return ("bow-release.wav", BowRelease());
        yield return ("arrow-thunk.wav", Thud(4, 0.3f, 95f, 0.55f));
        yield return ("arrow-hit.wav", Thud(5, 0.4f, 60f, 0.8f));
        yield return ("stag-call.wav", StagCall());
        yield return ("stag-snort.wav", Snort());
    }

    /// <summary>A soft, gusting wind: low-passed noise, its ends crossfaded so it loops.</summary>
    private static float[] WindRaw(Random random, int length)
    {
        var s = new float[length];
        float lp1 = 0, lp2 = 0;
        for (var i = 0; i < length; i++)
        {
            var t = (float)i / Rate;
            lp1 += 0.02f * (random.NextSingle() * 2 - 1 - lp1);
            lp2 += 0.05f * (lp1 - lp2);
            s[i] = lp2 * (0.6f + 0.4f * MathF.Sin(t * 0.9f) * MathF.Sin(t * 0.37f + 1f)) * 6f;
        }
        return s;
    }

    private static short[] Wind()
    {
        var random = new Random(1);
        var length = Rate * 8;
        var fade = Rate;
        var raw = WindRaw(random, length + fade);
        var s = new float[length];
        for (var i = 0; i < length; i++) s[i] = raw[i];
        for (var i = 0; i < fade; i++)
        {
            var k = (float)i / fade;
            s[i] = raw[i] * k + raw[length + i] * (1 - k);
        }
        return Pcm(s, 0.5f);
    }

    private static short[] Bird(int seed, float from, float to, int chirps, float chirp)
    {
        var random = new Random(seed);
        var s = new float[(int)(Rate * (chirps * (chirp + 0.06f) + 0.1f))];
        for (var c = 0; c < chirps; c++)
        {
            var start = (int)(c * (chirp + 0.06f) * Rate);
            var n = (int)(chirp * Rate);
            var phase = 0f;
            var jitter = 1f + (random.NextSingle() - 0.5f) * 0.1f;
            for (var i = 0; i < n && start + i < s.Length; i++)
            {
                var t = (float)i / n;
                var f = (from + (to - from) * t) * jitter;
                phase += MathF.Tau * f / Rate;
                s[start + i] += MathF.Sin(phase) * MathF.Sin(MathF.PI * t) * (0.8f + 0.2f * MathF.Sin(phase * 0.5f));
            }
        }
        return Pcm(s, 0.35f);
    }

    private static short[] BowRelease()
    {
        var random = new Random(6);
        var s = new float[(int)(Rate * 0.6f)];
        for (var i = 0; i < s.Length; i++)
        {
            var t = (float)i / Rate;
            var twang = (MathF.Sin(MathF.Tau * 98f * t) + 0.5f * MathF.Sin(MathF.Tau * 196f * t) + 0.25f * MathF.Sin(MathF.Tau * 294f * t)) * MathF.Exp(-t * 9f);
            var click = (random.NextSingle() * 2 - 1) * MathF.Exp(-t * 90f);
            s[i] = twang * 0.6f + click * 0.5f;
        }
        return Pcm(s, 0.8f);
    }

    private static short[] Thud(int seed, float seconds, float pitch, float noise)
    {
        var random = new Random(seed);
        var s = new float[(int)(Rate * seconds)];
        float lp = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var t = (float)i / Rate;
            lp += 0.15f * (random.NextSingle() * 2 - 1 - lp);
            s[i] = MathF.Sin(MathF.Tau * pitch * t * (1f - t)) * MathF.Exp(-t * 18f) + lp * noise * 3f * MathF.Exp(-t * 30f);
        }
        return Pcm(s, 0.9f);
    }

    /// <summary>A deep, rising and falling bellow: a buzzy low voice with vibrato and breath.</summary>
    private static short[] StagCall()
    {
        var random = new Random(7);
        var seconds = 2.6f;
        var s = new float[(int)(Rate * seconds)];
        var phase = 0f;
        float lp = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var t = (float)i / Rate;
            var u = t / seconds;
            var f = 78f + 46f * MathF.Sin(MathF.PI * MathF.Pow(u, 0.7f)) + 3f * MathF.Sin(MathF.Tau * 5.5f * t);
            phase += MathF.Tau * f / Rate;
            var voice = 0f;
            for (var k = 1; k <= 8; k++) voice += MathF.Sin(phase * k) / k * (k == 3 ? 1.6f : 1f);
            lp += 0.08f * (random.NextSingle() * 2 - 1 - lp);
            var envelope = MathF.Min(1f, t / 0.35f) * MathF.Min(1f, (seconds - t) / 0.6f);
            s[i] = (voice * 0.6f + lp * 1.5f) * envelope;
        }
        return Pcm(s, 0.8f);
    }

    private static short[] Snort()
    {
        var random = new Random(8);
        var s = new float[(int)(Rate * 0.55f)];
        float a = 0, b = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var t = (float)i / Rate;
            var x = random.NextSingle() * 2 - 1;
            a += 0.35f * (x - a);
            b += 0.05f * (x - b);
            s[i] = (a - b) * MathF.Min(1f, t / 0.02f) * MathF.Exp(-t * 7f) * 2.5f;
        }
        return Pcm(s, 0.8f);
    }

    /// <summary>Normalizes to <paramref name="peak"/> of full scale, as 16-bit samples.</summary>
    private static short[] Pcm(float[] s, float peak)
    {
        var max = 1e-6f;
        foreach (var v in s) max = MathF.Max(max, MathF.Abs(v));
        var pcm = new short[s.Length];
        for (var i = 0; i < s.Length; i++) pcm[i] = (short)(s[i] / max * peak * short.MaxValue);
        return pcm;
    }

    public static void Write(string path, short[] samples)
    {
        using var file = File.Create(path);
        using var w = new BinaryWriter(file);
        w.Write("RIFF"u8);
        w.Write(36 + samples.Length * 2);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(Rate);
        w.Write(Rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(samples.Length * 2);
        foreach (var v in samples) w.Write(v);
    }
}
