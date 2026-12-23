// Makes the art of the guide "Build Forest, step by step" (docs/guides/build-forest): the fir, the rock, the hut's two parts
// and the valley's height map (the shapes the Forest sample used to make in code), the props of the camp, the golden gear, its
// sound and the item pictures. All CC0.
//
//     dotnet run samples/Forest/guide/tools/make-assets.cs samples/Forest/guide/starter-assets
//
// The results are committed; run this only to change them. Uses nothing but .NET.

#:property PublishAot=false

using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;

var folder = args.Length > 0 ? args[0] : ".";
Directory.CreateDirectory(folder);

var leaves = new Look("Fir", Vector3.One, TreeTexture(), Cutout: true);
Glb.Write(Path.Combine(folder, "fir.glb"),
    new Part("Fir_LOD0", Tree(6, 14, 12, 4), leaves),
    new Part("Fir_LOD1", Tree(4, 8, 6, 1), leaves),
    new Part("Fir_LOD2", Tree(2, 3, 3, 1), leaves));

var stone = new Look("Stone", Rgb(124, 120, 114));
Glb.Write(Path.Combine(folder, "rock.glb"), new Part("Rock_LOD0", Rock(14), stone), new Part("Rock_LOD1", Rock(6), stone));

// The hut: 5 x 2.8 x 5 m with a 1.8 m doorway in its +Z wall. The roof is a file of its own, so that it can be hidden from inside.
const float w = 5f, h = 2.8f, d = 5f, t = 0.2f;
var wood = new Look("Planks", Rgb(160, 118, 80));
var floor = new Look("Floor", Rgb(110, 82, 56));
var table = new Look("Table", Rgb(130, 95, 62));
var tiles = new Look("Roof", Rgb(120, 60, 45));
Glb.Write(Path.Combine(folder, "hut_walls.glb"),
    new Part("Wall back", Box(new(0, h / 2, -d / 2), new(w, h, t)), wood),
    new Part("Wall left", Box(new(-w / 2, h / 2, 0), new(t, h, d)), wood),
    new Part("Wall right", Box(new(w / 2, h / 2, 0), new(t, h, d)), wood),
    new Part("Wall front left", Box(new(-1.7f, h / 2, d / 2), new(1.6f, h, t)), wood),
    new Part("Wall front right", Box(new(1.7f, h / 2, d / 2), new(1.6f, h, t)), wood),
    new Part("Lintel", Box(new(0, h - 0.3f, d / 2), new(1.8f, 0.6f, t)), wood));
var camp = Path.Combine(folder, "camp");
Directory.CreateDirectory(camp);
Glb.Write(Path.Combine(camp, "hut_floor.glb"),
    new Part("Floor", Box(new(0, 0.03f, 0), new(w, 0.06f, d)), floor),
    new Part("Table", Box(new(-1.2f, 0.4f, -1.2f), new(1.2f, 0.8f, 0.8f)), table));
Glb.Write(Path.Combine(folder, "hut_roof.glb"),
    new Part("Roof", Box(new(0, h + t / 2, 0), new(w + 0.8f, t, d + 0.8f)), tiles),
    new Part("Ridge", Box(new(0, h + 0.55f, 0), new(w + 0.8f, 0.7f, 1.2f)), tiles));

// The camp: a ring of stones with logs in it, and a log to sit on.
var bark = new Look("Bark", Rgb(90, 60, 38));
var cut = new Look("Cut wood", Rgb(176, 132, 84));
var stones = Enumerable.Range(0, 9).Select(i => (MathF.Tau * i / 9, 1f + 0.18f * MathF.Sin(i * 2.4f)))
    .Select(s => Move(Rock(8), Matrix4x4.CreateScale(0.15f * s.Item2) * Matrix4x4.CreateRotationY(s.Item1 * 2.3f) * Matrix4x4.CreateTranslation(MathF.Cos(s.Item1) * 0.65f, 0.06f, MathF.Sin(s.Item1) * 0.65f)));
var logs = Enumerable.Range(0, 4).Select(i => Matrix4x4.CreateRotationZ(MathF.PI / 2 - 0.25f) * Matrix4x4.CreateRotationY(i * MathF.PI / 4 + 0.2f) * Matrix4x4.CreateTranslation(0, 0.14f, 0)).ToArray();
Glb.Write(Path.Combine(camp, "campfire.glb"),
    new Part("Stones", Join(stones), stone),
    new Part("Logs", Join(logs.Select(m => Move(Cylinder(0.075f, 0.95f, 10, ends: false), m))), new Look("Charred", Rgb(58, 40, 30))),
    new Part("Log ends", Join(logs.Select(m => Move(Cylinder(0.075f, 0.95f, 10, ends: true), m))), cut));
var lying = Matrix4x4.CreateRotationZ(MathF.PI / 2) * Matrix4x4.CreateTranslation(0, 0.2f, 0);
Glb.Write(Path.Combine(camp, "log.glb"),
    new Part("Log", Move(Cylinder(0.23f, 1.7f, 14, ends: false), lying), bark),
    new Part("Ends", Move(Cylinder(0.23f, 1.7f, 14, ends: true), lying), cut));

File.WriteAllBytes(Path.Combine(folder, "valley_height.png"), Valley.HeightMap());

// The quest: the golden gear, which stands on its edge, and the sound of getting something.
var quest = Path.Combine(folder, "quest");
Directory.CreateDirectory(quest);
var gold = new Look("Gold", Rgb(255, 196, 60), Glow: 0.4f); // seen at night, too
Glb.Write(Path.Combine(quest, "gear.glb"), new Part("Gear", Move(Gear(0.42f, 0.32f, 0.12f, 0.12f, 10), Matrix4x4.CreateRotationX(MathF.PI / 2) * Matrix4x4.CreateTranslation(0, 0.5f, 0)), gold));
File.WriteAllBytes(Path.Combine(quest, "pickup.wav"), Chime());

// The pictures of the items, for the HUD.
var menus = Path.Combine(folder, "menus");
Directory.CreateDirectory(menus);
File.WriteAllBytes(Path.Combine(menus, "icon_gear.png"), Icon(static p =>
{
    var (r, a) = (p.Length(), MathF.Atan2(p.Y, p.X));
    var tooth = MathF.Cos(a * 10) > 0 ? 0.88f : 0.68f;
    return r < tooth && r > 0.26f;
}, new Vector3(255, 200, 70)));
File.WriteAllBytes(Path.Combine(menus, "icon_bolt.png"), Icon(static p =>
{
    var q = new Vector2(p.X * 0.707f + p.Y * 0.707f, p.Y * 0.707f - p.X * 0.707f); // lying at 45 degrees
    var head = q.X is > -0.85f and < -0.45f && MathF.Abs(q.Y) < 0.42f;
    var thread = q.X is >= -0.45f and < 0.85f && MathF.Abs(q.Y) < (MathF.Sin(q.X * 30f) > 0 ? 0.2f : 0.15f);
    return head || thread;
}, new Vector3(255, 226, 130)));
return;

// A gear lying flat around the origin: teeth out to one radius, a rim at another, and a hole in the middle.
static Shape Gear(float tips, float rim, float hole, float thick, int teeth)
{
    var shape = new Shape();
    var steps = teeth * 4; // rim, rim, tip, tip
    float Out(int i) => (i % 4) is 2 or 3 ? tips : rim;
    Vector3 At(int i, float radius, float y)
    {
        var (sin, cos) = MathF.SinCos(MathF.Tau * (i + ((i % 4) is 2 ? -0.35f : (i % 4) is 3 ? 0.35f : 0f)) / steps);
        return new Vector3(cos * radius, y, sin * radius);
    }
    void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        var normal = Vector3.Normalize(Vector3.Cross(b - a, c - a));
        var first = shape.Positions.Count;
        foreach (var p in new[] { a, b, c, d })
        {
            shape.Positions.Add(p);
            shape.Normals.Add(normal);
            shape.Uvs.Add(new Vector2(p.X, p.Z));
        }
        shape.Indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
    }
    var y = thick / 2;
    for (var i = 0; i < steps; i++)
    {
        var j = i + 1;
        var (oi, oj) = (Out(i), Out(j % steps));
        Quad(At(i, hole, y), At(j, hole, y), At(j, oj, y), At(i, oi, y));
        Quad(At(i, oi, -y), At(j, oj, -y), At(j, hole, -y), At(i, hole, -y));
        Quad(At(i, oi, y), At(j, oj, y), At(j, oj, -y), At(i, oi, -y));
        Quad(At(j, hole, y), At(i, hole, y), At(i, hole, -y), At(j, hole, -y));
    }
    return shape;
}

// Two rising notes, 0.6 seconds, as a 16-bit wave file.
static byte[] Chime()
{
    const int rate = 44100;
    var samples = new short[(int)(rate * 0.6f)];
    for (var i = 0; i < samples.Length; i++)
    {
        var t = (float)i / rate;
        var value = Note(t, 880f) + Note(t - 0.09f, 1318.5f);
        samples[i] = (short)(Math.Clamp(value * 0.35f, -1f, 1f) * short.MaxValue);
    }
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    writer.Write("RIFF"u8); writer.Write(36 + samples.Length * 2); writer.Write("WAVEfmt "u8); writer.Write(16);
    writer.Write((short)1); writer.Write((short)1); writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
    writer.Write("data"u8); writer.Write(samples.Length * 2);
    foreach (var sample in samples) writer.Write(sample);
    return stream.ToArray();

    static float Note(float t, float hertz) => t <= 0 ? 0 : MathF.Min(1f, t * 200f) * MathF.Exp(-t * 8f) * (MathF.Sin(MathF.Tau * hertz * t) + 0.3f * MathF.Sin(MathF.Tau * hertz * 2.01f * t));
}

// A 64 x 64 picture: a shape in one colour, lighter at the top, with a dark edge, on nothing.
static byte[] Icon(Func<Vector2, bool> inside, Vector3 colour)
{
    const int size = 64, fine = 4;
    var pixels = new byte[size * size * 4];
    for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            float shape = 0, edge = 0;
            for (var s = 0; s < fine * fine; s++)
            {
                var p = new Vector2((x + (s % fine + 0.5f) / fine) / size, (y + (s / fine + 0.5f) / fine) / size) * 2.1f - new Vector2(1.05f);
                if (inside(p)) shape++;
                else if (inside(p + new Vector2(0.09f, 0)) || inside(p - new Vector2(0.09f, 0)) || inside(p + new Vector2(0, 0.09f)) || inside(p - new Vector2(0, 0.09f))) edge++;
            }
            var alpha = (shape + edge) / (fine * fine);
            if (alpha <= 0) continue;
            var light = colour * (1.12f - 0.45f * y / size) * (shape / (shape + edge)) + new Vector3(24, 20, 16) * (edge / (shape + edge));
            var at = (y * size + x) * 4;
            (pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]) = ((byte)Math.Clamp(light.X, 0, 255), (byte)Math.Clamp(light.Y, 0, 255), (byte)Math.Clamp(light.Z, 0, 255), (byte)(alpha * 255));
        }
    return Png.Write(size, size, 8, 6, pixels);
}

static Vector3 Rgb(byte r, byte g, byte b)
{
    // glTF colours are linear.
    static float Linear(byte v) => v <= 10 ? v / 255f / 12.92f : MathF.Pow((v / 255f + 0.055f) / 1.055f, 2.4f);
    return new Vector3(Linear(r), Linear(g), Linear(b));
}

static Shape Box(Vector3 at, Vector3 size)
{
    var shape = new Shape();
    ReadOnlySpan<(Vector3 Normal, Vector3 Right)> sides = [(Vector3.UnitX, -Vector3.UnitZ), (-Vector3.UnitX, Vector3.UnitZ), (Vector3.UnitY, Vector3.UnitX), (-Vector3.UnitY, Vector3.UnitX), (Vector3.UnitZ, Vector3.UnitX), (-Vector3.UnitZ, -Vector3.UnitX)];
    foreach (var (normal, right) in sides)
    {
        var up = Vector3.Cross(normal, right);
        var first = shape.Positions.Count;
        foreach (var (u, v) in new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) })
        {
            shape.Positions.Add(at + (normal + right * u + up * v) * size * 0.5f);
            shape.Normals.Add(normal);
            shape.Uvs.Add(new Vector2((u + 1) / 2f, (1 - v) / 2f));
        }
        shape.Indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
    }
    return shape;
}

// An upright cylinder around the origin: its side, or its two ends.
static Shape Cylinder(float radius, float length, int sides, bool ends)
{
    var shape = new Shape();
    foreach (var end in ends ? new[] { -1f, 1f } : [0f])
    {
        var first = shape.Positions.Count;
        for (var i = 0; i <= sides; i++)
        {
            var (sin, cos) = MathF.SinCos(MathF.Tau * i / sides);
            foreach (var y in ends ? new[] { end } : [-1f, 1f])
            {
                shape.Positions.Add(new Vector3(cos * radius, y * length / 2, sin * radius));
                shape.Normals.Add(ends ? new Vector3(0, end, 0) : new Vector3(cos, 0, sin));
                shape.Uvs.Add(new Vector2((float)i / sides, y * 0.5f + 0.5f));
            }
            if (i == sides) continue;
            if (!ends) shape.Indices.AddRange([i * 2, i * 2 + 1, i * 2 + 2, i * 2 + 1, i * 2 + 3, i * 2 + 2]);
            else if (i > 0) shape.Indices.AddRange(end > 0 ? [first, first + i + 1, first + i] : [first, first + i, first + i + 1]);
        }
    }
    return shape;
}

static Shape Move(Shape shape, Matrix4x4 by)
{
    for (var i = 0; i < shape.Positions.Count; i++)
    {
        shape.Positions[i] = Vector3.Transform(shape.Positions[i], by);
        shape.Normals[i] = Vector3.Normalize(Vector3.TransformNormal(shape.Normals[i], by));
    }
    return shape;
}

static Shape Join(IEnumerable<Shape> shapes)
{
    var all = new Shape();
    foreach (var shape in shapes)
    {
        var first = all.Positions.Count;
        all.Positions.AddRange(shape.Positions);
        all.Normals.AddRange(shape.Normals);
        all.Uvs.AddRange(shape.Uvs);
        all.Indices.AddRange(shape.Indices.Select(i => i + first));
    }
    return all;
}

// A fir: a tapered trunk and tiers of crossed cards with leaves.
static Shape Tree(int layers, int cards, int sides, int detail)
{
    var shape = new Shape();
    const float height = 9f;
    for (var i = 0; i <= sides; i++)
    {
        var a = MathF.Tau * i / sides;
        var dir = new Vector3(MathF.Cos(a), 0, MathF.Sin(a));
        shape.Positions.AddRange([dir * 0.28f, dir * 0.06f + new Vector3(0, height * 0.85f, 0)]);
        shape.Normals.AddRange([dir, dir]);
        shape.Uvs.AddRange([new Vector2(0.5f * i / sides, 1f), new Vector2(0.5f * i / sides, 0f)]);
        if (i == sides) continue;
        var b = i * 2;
        shape.Indices.AddRange([b, b + 1, b + 2, b + 1, b + 3, b + 2]);
    }
    for (var tier = 0; tier < layers; tier++)
    {
        var bottom = 1.6f + tier * (height - 2.4f) / layers;
        var top = Math.Min(height, bottom + (height - 1.2f) / layers * 1.9f);
        var half = 2.6f * (1f - tier / (layers + 0.5f));
        for (var c = 0; c < cards; c++)
        {
            var a = MathF.PI * c / cards + tier * 0.4f;
            var across = new Vector3(MathF.Cos(a), 0, MathF.Sin(a)) * half;
            var first = shape.Positions.Count;
            for (var v = 0; v <= detail; v++)
                for (var u = 0; u <= detail; u++)
                {
                    float fu = (float)u / detail, fv = (float)v / detail;
                    var along = across * ((fu * 2f - 1f) * (1f - 0.85f * fv));
                    var droop = new Vector3(0, -0.35f * half * (fu - 0.5f) * (fu - 0.5f) * 4f * (1f - fv), 0);
                    var corner = along + new Vector3(0, bottom + (top - bottom) * fv, 0) + droop;
                    var outward = corner with { Y = 0 };
                    shape.Positions.Add(corner);
                    shape.Normals.Add(Vector3.Normalize(outward.LengthSquared() > 1e-4f ? outward + new Vector3(0, half * 0.8f, 0) : Vector3.UnitY));
                    shape.Uvs.Add(new Vector2(0.5f + 0.5f * fu, 1f - fv));
                }
            for (var v = 0; v < detail; v++)
                for (var u = 0; u < detail; u++)
                {
                    int p = first + v * (detail + 1) + u, q = p + detail + 1;
                    shape.Indices.AddRange([p, p + 1, q + 1, p, q + 1, q]);
                }
        }
    }
    return shape;
}

// A lumpy, flattened ball.
static Shape Rock(int segments)
{
    var shape = new Shape();
    var rings = Math.Max(3, segments / 2);
    for (var r = 0; r <= rings; r++)
        for (var s = 0; s <= segments; s++)
        {
            var (phi, theta) = (MathF.PI * r / rings, MathF.Tau * (s % segments) / segments);
            var dir = new Vector3(MathF.Sin(phi) * MathF.Cos(theta), MathF.Cos(phi), MathF.Sin(phi) * MathF.Sin(theta));
            var bump = 1f + 0.18f * MathF.Sin(dir.X * 5f + 1f) * MathF.Cos(dir.Z * 4f) + 0.1f * MathF.Sin(dir.Y * 7f);
            shape.Positions.Add(dir * bump * new Vector3(1.2f, 0.7f, 1f));
            shape.Normals.Add(Vector3.Zero);
            shape.Uvs.Add(new Vector2((float)s / segments, (float)r / rings));
        }
    for (var r = 0; r < rings; r++)
        for (var s = 0; s < segments; s++)
        {
            int a = r * (segments + 1) + s, b = a + segments + 1;
            if (r > 0) shape.Indices.AddRange([a, a + 1, b]);
            if (r < rings - 1) shape.Indices.AddRange([a + 1, b + 1, b]);
        }
    // Smooth normals: every triangle's, added up at each place (the seam and the poles have several vertices in one place).
    var sums = new Dictionary<Vector3, Vector3>();
    Vector3 Key(Vector3 p) => new(MathF.Round(p.X, 3), MathF.Round(p.Y, 3), MathF.Round(p.Z, 3));
    for (var i = 0; i < shape.Indices.Count; i += 3)
    {
        Vector3 a = shape.Positions[shape.Indices[i]], b = shape.Positions[shape.Indices[i + 1]], c = shape.Positions[shape.Indices[i + 2]];
        foreach (var p in new[] { a, b, c }) sums[Key(p)] = sums.GetValueOrDefault(Key(p)) + Vector3.Cross(b - a, c - a);
    }
    for (var i = 0; i < shape.Positions.Count; i++) shape.Normals[i] = Vector3.Normalize(sums[Key(shape.Positions[i])]);
    return shape;
}

// Bark in the left half, leaves with holes between them in the right half.
static byte[] TreeTexture()
{
    const int width = 256, height = 128;
    var pixels = new byte[width * height * 4];
    void Set(int x, int y, byte r, byte g, byte b, byte a) => (pixels[(y * width + x) * 4], pixels[(y * width + x) * 4 + 1], pixels[(y * width + x) * 4 + 2], pixels[(y * width + x) * 4 + 3]) = (r, g, b, a);
    var rng = new Random(7);
    for (var y = 0; y < height; y++)
        for (var x = 0; x < 128; x++)
        {
            var v = (byte)(70 + 25 * MathF.Sin(x * 0.7f + MathF.Sin(y * 0.15f) * 2f) + rng.Next(18));
            Set(x, y, v, (byte)(v * 0.72f), (byte)(v * 0.5f), 255);
        }
    for (var y = 0; y < height; y++)
        for (var x = 128; x < width; x++) Set(x, y, 34, 80, 40, 0);
    for (var i = 0; i < 280; i++)
    {
        int cx = 136 + rng.Next(112), cy = 6 + rng.Next(116), rx = 3 + rng.Next(6), ry = 2 + rng.Next(3);
        var shade = 0.65f + 0.5f * (float)rng.NextDouble();
        for (var y = -ry; y <= ry; y++)
            for (var x = -rx; x <= rx; x++)
                if (x * x * ry * ry + y * y * rx * rx <= rx * rx * ry * ry && cx + x is >= 128 and < width && cy + y is >= 0 and < height)
                    Set(cx + x, cy + y, (byte)(28 * shade), (byte)(82 * shade), (byte)(42 * shade), 255);
    }
    return Png.Write(width, height, 8, 6, pixels);
}

/// <summary>A mesh under construction.</summary>
internal sealed class Shape
{
    public readonly List<Vector3> Positions = [], Normals = [];
    public readonly List<Vector2> Uvs = [];
    public readonly List<int> Indices = [];
}

/// <summary>A glTF material: a linear colour and perhaps a texture.</summary>
internal sealed record Look(string Name, Vector3 Colour, byte[]? Texture = null, bool Cutout = false, float Glow = 0f);

/// <summary>A node with its mesh.</summary>
internal sealed record Part(string Name, Shape Shape, Look Look);

/// <summary>Writes binary glTF.</summary>
internal static class Glb
{
    public static void Write(string path, params Part[] parts)
    {
        var bytes = new MemoryStream();
        JsonArray views = [], accessors = [], meshes = [], nodes = [], materials = [], images = [], textures = [];
        var looks = parts.Select(p => p.Look).Distinct().ToList();
        foreach (var look in looks)
        {
            var colour = new JsonObject { ["baseColorFactor"] = Floats(look.Colour.X, look.Colour.Y, look.Colour.Z, 1f), ["metallicFactor"] = 0, ["roughnessFactor"] = 1 };
            if (look.Texture != null)
            {
                images.Add(new JsonObject { ["bufferView"] = View(look.Texture, null), ["mimeType"] = "image/png" });
                textures.Add(new JsonObject { ["source"] = images.Count - 1 });
                colour["baseColorTexture"] = new JsonObject { ["index"] = textures.Count - 1 };
            }
            var material = new JsonObject { ["name"] = look.Name, ["pbrMetallicRoughness"] = colour };
            if (look.Cutout) (material["alphaMode"], material["alphaCutoff"], material["doubleSided"]) = ("MASK", 0.5, true);
            if (look.Glow > 0f) material["emissiveFactor"] = Floats(look.Colour.X * look.Glow, look.Colour.Y * look.Glow, look.Colour.Z * look.Glow);
            materials.Add(material);
        }
        foreach (var part in parts)
        {
            var s = part.Shape;
            var position = Accessor(View(Pack(s.Positions.SelectMany(static p => new[] { p.X, p.Y, p.Z })), 34962), 5126, s.Positions.Count, "VEC3");
            accessors[position]!["min"] = Floats(s.Positions.Min(static p => p.X), s.Positions.Min(static p => p.Y), s.Positions.Min(static p => p.Z));
            accessors[position]!["max"] = Floats(s.Positions.Max(static p => p.X), s.Positions.Max(static p => p.Y), s.Positions.Max(static p => p.Z));
            meshes.Add(new JsonObject
            {
                ["name"] = part.Name,
                ["primitives"] = new JsonArray(new JsonObject
                {
                    ["attributes"] = new JsonObject
                    {
                        ["POSITION"] = position,
                        ["NORMAL"] = Accessor(View(Pack(s.Normals.SelectMany(static p => new[] { p.X, p.Y, p.Z })), 34962), 5126, s.Normals.Count, "VEC3"),
                        ["TEXCOORD_0"] = Accessor(View(Pack(s.Uvs.SelectMany(static p => new[] { p.X, p.Y })), 34962), 5126, s.Uvs.Count, "VEC2"),
                    },
                    ["indices"] = Accessor(View(s.Indices.SelectMany(static i => BitConverter.GetBytes((ushort)i)).ToArray(), 34963), 5123, s.Indices.Count, "SCALAR"),
                    ["material"] = looks.IndexOf(part.Look),
                }),
            });
            nodes.Add(new JsonObject { ["name"] = part.Name, ["mesh"] = meshes.Count - 1 });
        }
        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = "Yeti Forest guide, make-assets.cs", ["copyright"] = "CC0 1.0" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray([.. Enumerable.Range(0, nodes.Count).Select(static i => (JsonNode)i)]) }),
            ["nodes"] = nodes, ["meshes"] = meshes, ["materials"] = materials, ["accessors"] = accessors, ["bufferViews"] = views,
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = bytes.Length }),
        };
        if (images.Count > 0) (root["images"], root["textures"]) = (images, textures);
        var json = Encoding.UTF8.GetBytes(root.ToJsonString());
        json = [.. json, .. Enumerable.Repeat((byte)' ', (4 - json.Length % 4) % 4)];
        using var file = new BinaryWriter(File.Create(path));
        file.Write(0x46546C67); // "glTF"
        file.Write(2);
        file.Write(12 + 8 + json.Length + 8 + (int)bytes.Length);
        file.Write(json.Length);
        file.Write(0x4E4F534A); // "JSON"
        file.Write(json);
        file.Write((int)bytes.Length);
        file.Write(0x004E4942); // "BIN"
        file.Write(bytes.ToArray());

        int View(byte[] data, int? target)
        {
            var view = new JsonObject { ["buffer"] = 0, ["byteOffset"] = bytes.Length, ["byteLength"] = data.Length };
            if (target != null) view["target"] = target;
            views.Add(view);
            bytes.Write(data);
            while (bytes.Length % 4 != 0) bytes.WriteByte(0);
            return views.Count - 1;
        }

        int Accessor(int view, int type, int count, string kind)
        {
            accessors.Add(new JsonObject { ["bufferView"] = view, ["componentType"] = type, ["count"] = count, ["type"] = kind });
            return accessors.Count - 1;
        }
    }

    private static byte[] Pack(IEnumerable<float> values) => values.SelectMany(static v => BitConverter.GetBytes(v)).ToArray();

    private static JsonArray Floats(params float[] values) => [.. values.Select(static v => JsonNode.Parse(v.ToString("R", CultureInfo.InvariantCulture)))];
}

/// <summary>Writes PNG files.</summary>
internal static class Png
{
    public static byte[] Write(int width, int height, byte depth, byte colourType, byte[] pixels)
    {
        var row = pixels.Length / height;
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
            for (var y = 0; y < height; y++)
            {
                // Filter "up": what changed from the row above. Heights hardly do.
                zlib.WriteByte(2);
                for (var x = 0; x < row; x++) zlib.WriteByte((byte)(pixels[y * row + x] - (y > 0 ? pixels[(y - 1) * row + x] : 0)));
            }
        var file = new MemoryStream();
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9]) = (depth, colourType);
        Chunk("IHDR", header);
        Chunk("IDAT", packed.ToArray());
        Chunk("IEND", []);
        return file.ToArray();

        void Chunk(string name, byte[] data)
        {
            byte[] body = [.. Encoding.ASCII.GetBytes(name), .. data];
            var crc = 0xFFFFFFFFu;
            foreach (var b in body)
            {
                crc ^= b;
                for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320u : crc >> 1;
            }
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
            file.Write(number);
            file.Write(body);
            BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
            file.Write(number);
        }
    }
}

/// <summary>The valley's shape: a flat clearing in the middle, rolling hills around it, mountains at the edges. 512 m wide, 110 m high.</summary>
internal static class Valley
{
    private const int Samples = 513;
    private const float Size = 512f, Range = 110f, Clearing = 14f;

    // Where the paths go: the hills are gentler beside them.
    private static readonly Vector2[][] Paths =
    [
        [new(0, 0), new(12, -12), new(24, -22), new(34, -38), new(42, -52), new(46, -58)],
        [new(0, 0), new(-18, 14), new(-40, 30), new(-70, 36), new(-110, 58), new(-150, 70)],
        [new(0, 0), new(16, 20), new(30, 48), new(40, 90), new(64, 128)],
        [new(-9, -8), new(-14, -30), new(-30, -60), new(-36, -100)],
    ];

    public static byte[] HeightMap()
    {
        var pixels = new byte[Samples * Samples * 2];
        for (var z = 0; z < Samples; z++)
            for (var x = 0; x < Samples; x++)
            {
                var height = Height(new Vector2(x, z) * (Size / (Samples - 1)) - new Vector2(Size / 2));
                BinaryPrimitives.WriteUInt16BigEndian(pixels.AsSpan((z * Samples + x) * 2), (ushort)MathF.Round(Math.Clamp(height / Range, 0f, 1f) * 65535f));
            }
        return Png.Write(Samples, Samples, 16, 0, pixels);
    }

    private static float Height(Vector2 p)
    {
        var r = p.Length();
        var rise = Smooth((r - 22f) / 26f);
        var hills = 9f * (Noise(p * 0.009f) - 0.5f) + 4f * (Noise(p * 0.028f + new Vector2(7.1f, 3.3f)) - 0.5f);
        hills *= 1f - 0.6f * Smooth(1f - PathDistance(p) / 12f);
        var edge = MathF.Max(MathF.Abs(p.X), MathF.Abs(p.Y)) * 0.75f + r * 0.25f;
        var mountain = Smooth((edge - 175f) / 70f);
        var ridge = MathF.Pow(Math.Clamp(1f - MathF.Abs(Noise(p * 0.012f + new Vector2(2.7f, 9.1f)) * 2f - 1f), 0f, 1f), 3f);
        return Clearing + rise * (hills + 3f) + mountain * (38f + 40f * ridge + 10f * Noise(p * 0.04f));
    }

    private static float PathDistance(Vector2 p)
    {
        var best = float.MaxValue;
        foreach (var path in Paths)
            for (var s = 0; s + 1 < path.Length; s++)
            {
                var along = path[s + 1] - path[s];
                best = MathF.Min(best, Vector2.Distance(p, path[s] + along * Math.Clamp(Vector2.Dot(p - path[s], along) / along.LengthSquared(), 0f, 1f)));
            }
        return best;
    }

    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    // Four octaves of value noise, 0..1.
    private static float Noise(Vector2 p)
    {
        float sum = 0, amplitude = 0.5f, total = 0;
        for (var o = 0; o < 4; o++)
        {
            var i = new Vector2(MathF.Floor(p.X), MathF.Floor(p.Y));
            var f = p - i;
            var u = f * f * (new Vector2(3f) - 2f * f);
            float a = Hash(i), b = Hash(i + Vector2.UnitX), c = Hash(i + Vector2.UnitY), e = Hash(i + Vector2.One);
            sum += (a + (b - a) * u.X + (c - a) * u.Y + (a - b - c + e) * u.X * u.Y) * amplitude;
            total += amplitude;
            p *= 2.03f;
            amplitude *= 0.5f;
        }
        return sum / total;
    }

    private static float Hash(Vector2 p)
    {
        var n = (uint)((int)p.X * 374761393 + (int)p.Y * 668265263);
        n = (n ^ (n >> 13)) * 1274126177u;
        return (n ^ (n >> 16)) / (float)uint.MaxValue;
    }
}
