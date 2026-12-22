using System.Text;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// OBJ/MTL import for the SDL3 backend: a port of the tinyobj_loader_c parser raylib 6.0 uses (with
/// <c>TINYOBJ_FLAG_TRIANGULATE</c>) and of raylib's <c>LoadOBJ</c>, so OBJ models split into the same meshes with the same
/// vertices as on the raylib backend.
/// </summary>
/// <remarks>
/// raylib's semantics, kept: faces are fan-triangulated and unindexed; a new mesh starts at each object or group boundary
/// (tinyobj counts those in face lines, raylib compares them with triangle indices) and at each material change; texture
/// coordinates are flipped vertically; missing normals are (0, 1, 0); colours are opaque white; materials take
/// <c>map_Kd</c>, <c>map_Ks</c>, <c>bump</c>/<c>map_bump</c> and <c>disp</c> textures and <c>Kd</c>/<c>Ks</c>/<c>Ke</c>/<c>Ns</c>.
/// tinyobj_loader_c is Copyright (c) 2016-2019 Syoyo Fujita and many contributors (MIT); raylib's code is Copyright (c)
/// 2013-2026 Ramon Santamaria (@raysan5), zlib/libpng licence.
/// </remarks>
internal static class ObjImporter
{
    private const int InvalidIndex = int.MinValue; // tinyobj's 0x80000000

    /// <summary>One corner of a face: its position, texcoord and normal indices.</summary>
    private struct FaceIndex
    {
        public int V, Vt, Vn;
    }

    /// <summary>A material of the MTL file.</summary>
    private sealed class ObjMaterial
    {
        public string? Name;
        public float[] Diffuse = new float[3], Specular = new float[3], Emission = new float[3];
        public float Shininess = 1.0f;
        public string? DiffuseTex, SpecularTex, BumpTex, DisplacementTex;
    }

    /// <summary>Imports an OBJ file and its material library (read through <paramref name="side"/>).</summary>
    /// <exception cref="InvalidDataException">The file is empty.</exception>
    public static CpuModel Load(byte[] file, string name, SideFiles side, ImageDecoder decode)
    {
        // raylib reads the file as text: everything up to the first NUL.
        var length = Array.IndexOf(file, (byte)0);
        var text = length < 0 ? file : file[..length];
        if (text.Length < 1) throw new InvalidDataException($"Could not load model '{name}': the OBJ file is empty.");

        var vertices = new List<float>();
        var normals = new List<float>();
        var texcoords = new List<float>();
        var faces = new List<FaceIndex>();
        var faceNumVerts = new List<int>();
        var materialIds = new List<int>();
        var shapeOffsets = new List<int>(); // tinyobj's shapes[].face_offset, in face lines
        var materials = new List<ObjMaterial>();
        var materialTable = new Dictionary<string, int>(StringComparer.Ordinal);

        // tinyobj parses every line, loads the material library (the last mtllib), then builds the attributes.
        var lines = SplitLines(text);
        string? mtllib = null;
        foreach (var line in lines)
            if (Command(line) is ("mtllib", var rest)) mtllib = rest;
        if (mtllib != null && side.Read(mtllib) is { } mtl) ParseMtl(mtl, materials, materialTable);

        var materialId = -1;
        var faceLines = 0;
        var shapeLines = new List<(bool BeforeFaces, int FaceLines)>();
        foreach (var line in lines)
        {
            var token = SkipSpace(line, 0);
            if (token >= line.Length || line[token] == '#') continue;
            var c0 = line[token];
            var c1 = Char(line, token + 1);
            var c2 = Char(line, token + 2);
            if (c0 == 'v' && IsSpace(c1))
            {
                var p = token + 2;
                vertices.Add(ParseFloat(line, ref p));
                vertices.Add(ParseFloat(line, ref p));
                vertices.Add(ParseFloat(line, ref p));
            }
            else if (c0 == 'v' && c1 == 'n' && IsSpace(c2))
            {
                var p = token + 3;
                normals.Add(ParseFloat(line, ref p));
                normals.Add(ParseFloat(line, ref p));
                normals.Add(ParseFloat(line, ref p));
            }
            else if (c0 == 'v' && c1 == 't' && IsSpace(c2))
            {
                var p = token + 3;
                texcoords.Add(ParseFloat(line, ref p));
                texcoords.Add(ParseFloat(line, ref p));
            }
            else if (c0 == 'f' && IsSpace(c1))
            {
                var p = SkipSpace(line, token + 2);
                var f = new List<FaceIndex>();
                while (!IsNewLine(Char(line, p)))
                {
                    f.Add(ParseTriple(line, ref p, vertices.Count / 3, texcoords.Count / 2, normals.Count / 3));
                    while (Char(line, p) is (byte)' ' or (byte)'\t' or (byte)'\r') p++;
                }
                for (var k = 2; k < f.Count; k++) // fan triangulation
                {
                    faces.Add(f[0]);
                    faces.Add(f[k - 1]);
                    faces.Add(f[k]);
                    faceNumVerts.Add(3);
                    materialIds.Add(materialId);
                }
                faceLines++;
            }
            else if (Command(line) is ("usemtl", var mtlName))
            {
                if (mtlName.Length > 0) materialId = materialTable.TryGetValue(mtlName, out var id) ? id : -1;
            }
            else if ((c0 == 'g' || c0 == 'o') && IsSpace(c1)) shapeLines.Add((faceLines == 0, faceLines));
        }

        // tinyobj's shape list (only the offsets raylib reads).
        {
            var prevFaceOffset = 0;
            var shapeIdx = 0;
            var prevShapeFaceOffset = 0;
            foreach (var (beforeFaces, count) in shapeLines)
            {
                if (beforeFaces)
                {
                    prevShapeFaceOffset = prevFaceOffset = count;
                    continue;
                }
                if (shapeIdx == 0)
                {
                    shapeOffsets.Add(0); // prev_shape.face_offset, never set
                    shapeIdx++;
                    prevFaceOffset = count;
                }
                else if (count - prevFaceOffset > 0)
                {
                    shapeOffsets.Add(prevFaceOffset);
                    shapeIdx++;
                    prevFaceOffset = count;
                }
                prevShapeFaceOffset = count;
            }
            if (faceLines - prevFaceOffset > 0 && faceLines - prevShapeFaceOffset > 0) shapeOffsets.Add(prevFaceOffset);
        }

        // raylib's LoadOBJ: a mesh per shape and material run.
        var numFaces = faceNumVerts.Count;
        var numFaceNumVerts = faces.Count; // tinyobj names the totals the other way round; raylib uses this one as an end
        var meshVerts = new List<List<int>>(); // per mesh, the face-vertex indices
        var meshMaterial = new List<int>();
        var nextShape = 1;
        var nextShapeEnd = shapeOffsets.Count > 1 ? shapeOffsets[nextShape] : numFaceNumVerts;
        var lastMaterial = -1;
        var faceVert = 0;
        meshVerts.Add([]);
        meshMaterial.Add(0);
        for (var faceId = 0; faceId < numFaces; faceId++)
        {
            var newMesh = false;
            if (faceId >= nextShapeEnd)
            {
                nextShape++;
                nextShapeEnd = nextShape < shapeOffsets.Count ? shapeOffsets[nextShape] : numFaceNumVerts;
                newMesh = true;
            }
            if (lastMaterial != -1 && materialIds[faceId] != lastMaterial) newMesh = true;
            lastMaterial = materialIds[faceId];
            if (newMesh)
            {
                meshVerts.Add([]);
                meshMaterial.Add(0);
            }
            meshMaterial[^1] = lastMaterial >= 0 && lastMaterial < materials.Count ? lastMaterial : 0;
            for (var f = 0; f < faceNumVerts[faceId]; f++) meshVerts[^1].Add(faceVert++);
        }

        var cpu = new CpuModel();
        var model = cpu.Model;
        model.Meshes = new MeshData[meshVerts.Count];
        for (var m = 0; m < meshVerts.Count; m++)
        {
            var list = meshVerts[m];
            var n = list.Count;
            var mesh = model.Meshes[m] = new MeshData { VertexCount = n, TriangleCount = n / 3 };
            if (n == 0) continue; // raylib's empty allocations read back as none
            mesh.Vertices = new float[n * 3];
            mesh.Normals = new float[n * 3];
            mesh.TexCoords = new float[n * 2];
            mesh.Colors = new byte[n * 4];
            Array.Fill(mesh.Colors, (byte)255);
            for (var v = 0; v < n; v++)
            {
                var fi = faces[list[v]];
                for (var i = 0; i < 3; i++) mesh.Vertices[v * 3 + i] = At(vertices, fi.V * 3 + i);
                if (texcoords.Count > 0 && fi.Vt != InvalidIndex && fi.Vt >= 0)
                {
                    mesh.TexCoords[v * 2] = At(texcoords, fi.Vt * 2);
                    mesh.TexCoords[v * 2 + 1] = 1.0f - At(texcoords, fi.Vt * 2 + 1);
                }
                if (normals.Count > 0 && fi.Vn != InvalidIndex && fi.Vn >= 0)
                    for (var i = 0; i < 3; i++) mesh.Normals[v * 3 + i] = At(normals, fi.Vn * 3 + i);
                else mesh.Normals[v * 3 + 1] = 1.0f;
            }
        }
        model.MeshMaterial = [.. meshMaterial];

        // Materials: ProcessMaterialsOBJ, or raylib's default material.
        model.Materials = new MaterialData[Math.Max(materials.Count, 1)];
        if (materials.Count == 0) GltfImporter.DefaultMaterial(ref model.Materials[0], cpu, 0);
        for (var m = 0; m < materials.Count; m++)
        {
            var mat = materials[m];
            GltfImporter.DefaultMaterial(ref model.Materials[m], cpu, m);
            ref var maps = ref model.Materials[m].Maps;
            if (mat.DiffuseTex != null) cpu.SetTexture(m, 0, LoadTexture(mat.DiffuseTex, side, decode));
            else maps[0].Color = Rgb(mat.Diffuse);
            maps[0].Value = 0;
            if (mat.SpecularTex != null) cpu.SetTexture(m, 1, LoadTexture(mat.SpecularTex, side, decode));
            maps[1].Color = Rgb(mat.Specular);
            maps[1].Value = 0;
            if (mat.BumpTex != null) cpu.SetTexture(m, 2, LoadTexture(mat.BumpTex, side, decode));
            maps[2].Color = new Color(255, 255, 255, 255);
            maps[2].Value = mat.Shininess;
            maps[5].Color = Rgb(mat.Emission);
            if (mat.DisplacementTex != null) cpu.SetTexture(m, 6, LoadTexture(mat.DisplacementTex, side, decode));
        }
        (model.BoundsMin, model.BoundsMax) = RlMath.ModelBounds(model.Meshes);
        return cpu;

        static Color Rgb(float[] c) => new(GltfImporter.ToByte(c[0] * 255.0f), GltfImporter.ToByte(c[1] * 255.0f), GltfImporter.ToByte(c[2] * 255.0f), 255);
    }

    /// <summary>raylib's <c>LoadTexture</c>: decoded by the file's extension; a missing or undecodable file gives no texture.</summary>
    private static ImageData? LoadTexture(string fileName, SideFiles side, ImageDecoder decode)
    {
        if (side.Read(fileName) is not { } bytes) return null;
        var dot = fileName.LastIndexOf('.');
        return dot < 0 ? null : decode(bytes, fileName[dot..]);
    }

    private static float At(List<float> list, int index) => (uint)index < (uint)list.Count ? list[index] : 0; // C reads out of bounds

    // ------------------------------------------------------------------ tinyobj's tokenizer

    /// <summary>tinyobj's line split: <c>\n</c>, a lone <c>\r</c>, or the end; a <c>\r</c> before <c>\n</c> is dropped.</summary>
    private static List<byte[]> SplitLines(byte[] buf)
    {
        var lines = new List<byte[]>();
        var end = buf.Length;
        var prev = 0;
        var lastEnding = 0;
        for (var i = 0; i < end; i++)
        {
            var ending = buf[i] == '\n' || (buf[i] == '\r' && i + 1 < end && buf[i + 1] != '\n');
            if (!ending) continue;
            var len = i - prev;
            if (i > 0 && buf[i - 1] == '\r') len--;
            lines.Add(buf.AsSpan(prev, Math.Max(len, 0)).ToArray());
            prev = i + 1;
            lastEnding = i;
        }
        if (end - lastEnding > 0)
        {
            var len = end - 1 - lastEnding;
            if (prev < end) lines.Add(buf.AsSpan(prev, Math.Clamp(len, 0, end - prev)).ToArray());
        }
        return lines;
    }

    /// <summary>A <c>usemtl</c>/<c>mtllib</c> line's name: the rest of the line after the keyword and spaces.</summary>
    private static (string Keyword, string Text)? Command(byte[] line)
    {
        var token = SkipSpace(line, 0);
        foreach (var keyword in (ReadOnlySpan<string>)["usemtl", "mtllib"])
        {
            if (line.Length - token < 7 || !line.AsSpan(token, 6).SequenceEqual(Encoding.ASCII.GetBytes(keyword)) || !IsSpace(line[token + 6])) continue;
            var p = SkipSpace(line, token + 7);
            return (keyword, Encoding.UTF8.GetString(line.AsSpan(p)));
        }
        return null;
    }

    private static FaceIndex ParseTriple(byte[] line, ref int p, int vCount, int tCount, int nCount)
    {
        var vi = new FaceIndex { V = InvalidIndex, Vt = InvalidIndex, Vn = InvalidIndex };
        vi.V = Atoi(line, p);
        SkipIndex(line, ref p);
        if (Char(line, p) == '/')
        {
            p++;
            if (Char(line, p) == '/')
            {
                p++;
                vi.Vn = Atoi(line, p);
                SkipIndex(line, ref p);
            }
            else
            {
                vi.Vt = Atoi(line, p);
                SkipIndex(line, ref p);
                if (Char(line, p) == '/')
                {
                    p++;
                    vi.Vn = Atoi(line, p);
                    SkipIndex(line, ref p);
                }
            }
        }
        return new FaceIndex { V = FixIndex(vi.V, vCount), Vt = FixIndex(vi.Vt, tCount), Vn = FixIndex(vi.Vn, nCount) };

        static void SkipIndex(byte[] line, ref int p)
        {
            while (Char(line, p) is not (0 or (byte)'/' or (byte)' ' or (byte)'\t' or (byte)'\r')) p++;
        }
    }

    /// <summary>tinyobj's <c>fixIndex</c>: 1-based to 0-based, negative relative to the count so far.</summary>
    private static int FixIndex(int idx, int n) => idx > 0 ? idx - 1 : idx == 0 ? 0 : unchecked(n + idx);

    private static int Atoi(byte[] s, int p)
    {
        var value = 0;
        var sign = 1;
        if (Char(s, p) is (byte)'+' or (byte)'-')
        {
            if (s[p] == '-') sign = -1;
            p++;
        }
        while (Char(s, p) is >= (byte)'0' and <= (byte)'9') value = unchecked(value * 10 + (s[p++] - '0'));
        return unchecked(value * sign);
    }

    /// <summary>tinyobj's <c>parseFloat</c>: skip spaces, take the token up to a space, parse it with <c>tryParseDouble</c>.</summary>
    private static float ParseFloat(byte[] line, ref int p)
    {
        p = SkipSpace(line, p);
        var end = p;
        while (Char(line, end) is not (0 or (byte)' ' or (byte)'\t' or (byte)'\r')) end++;
        TryParseDouble(line, p, end, out var value);
        p = end;
        return (float)value;
    }

    /// <summary>tinyobj's <c>tryParseDouble</c>, digit by digit as it computes (not correctly rounded, like the original).</summary>
    private static bool TryParseDouble(byte[] s, int start, int end, out double result)
    {
        result = 0;
        if (start >= end) return false;
        var mantissa = 0.0;
        var exponent = 0;
        var sign = '+';
        var expSign = '+';
        var curr = start;
        if (s[curr] is (byte)'+' or (byte)'-')
        {
            sign = (char)s[curr];
            curr++;
        }
        else if (!IsDigit(s[curr])) return false;

        var read = 0;
        var notEnd = curr != end;
        while (notEnd && IsDigit(Char(s, curr)))
        {
            mantissa *= 10;
            mantissa += s[curr] - 0x30;
            curr++;
            read++;
            notEnd = curr != end;
        }
        if (read == 0) return false;
        if (notEnd)
        {
            var parseExponent = true;
            if (s[curr] == '.')
            {
                curr++;
                read = 1;
                notEnd = curr != end;
                while (notEnd && IsDigit(Char(s, curr)))
                {
                    var frac = 1.0;
                    for (var f = 0; f < read; f++) frac *= 0.1;
                    mantissa += (s[curr] - 0x30) * frac;
                    read++;
                    curr++;
                    notEnd = curr != end;
                }
            }
            else if (s[curr] is not ((byte)'e' or (byte)'E')) parseExponent = false;

            if (parseExponent && notEnd && s[curr] is (byte)'e' or (byte)'E')
            {
                curr++;
                notEnd = curr != end;
                if (notEnd && s[curr] is (byte)'+' or (byte)'-')
                {
                    expSign = (char)s[curr];
                    curr++;
                }
                else if (!IsDigit(Char(s, curr))) return false;
                read = 0;
                notEnd = curr != end;
                while (notEnd && IsDigit(Char(s, curr)))
                {
                    exponent *= 10;
                    exponent += s[curr] - 0x30;
                    curr++;
                    read++;
                    notEnd = curr != end;
                }
                if (read == 0) return false;
            }
        }
        double a = 1.0, b = 1.0;
        for (var i = 0; i < exponent; i++) a *= 5.0;
        for (var i = 0; i < exponent; i++) b *= 2.0;
        if (expSign == '-')
        {
            a = 1.0 / a;
            b = 1.0 / b;
        }
        result = (sign == '+' ? 1 : -1) * (mantissa * a * b);
        return true;
    }

    private static bool IsDigit(byte c) => (uint)(c - '0') < 10u;

    private static bool IsSpace(byte c) => c is (byte)' ' or (byte)'\t';

    private static bool IsNewLine(byte c) => c is (byte)'\r' or (byte)'\n' or 0;

    private static byte Char(byte[] line, int i) => i < line.Length ? line[i] : (byte)0; // the C line buffer is NUL-terminated

    private static int SkipSpace(byte[] line, int p)
    {
        while (IsSpace(Char(line, p))) p++;
        return p;
    }

    // ------------------------------------------------------------------ the material library

    /// <summary>tinyobj's MTL parser, read as text (CR LF to LF, as the C runtime's text mode does on Windows).</summary>
    private static void ParseMtl(byte[] data, List<ObjMaterial> materials, Dictionary<string, int> table)
    {
        var material = new ObjMaterial();
        var hasPrevious = false;
        var text = data.AsSpan();
        var nul = text.IndexOf((byte)0);
        if (nul >= 0) text = text[..nul];
        foreach (var raw in Encoding.UTF8.GetString(text).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = Encoding.UTF8.GetBytes(raw);
            var token = SkipSpace(line, 0);
            if (token >= line.Length || line[token] == '#') continue;
            var rest = line.AsSpan(token);
            if (Keyword(rest, "newmtl"))
            {
                if (hasPrevious) materials.Add(material);
                else hasPrevious = true;
                material = new ObjMaterial();
                var nameStart = token + 7;
                var name = Encoding.UTF8.GetString(line.AsSpan(Math.Min(nameStart, line.Length))).Split([' ', '\t', '\r', '\n', '\v', '\f'], StringSplitOptions.RemoveEmptyEntries);
                material.Name = name.Length > 0 ? name[0] : "";
                table[material.Name] = materials.Count;
                continue;
            }
            var p = token + 2;
            if (rest.StartsWith("Kd"u8) && IsSpace(Char(line, token + 2))) Floats3(material.Diffuse);
            else if (rest.StartsWith("Ks"u8) && IsSpace(Char(line, token + 2))) Floats3(material.Specular);
            else if (rest.StartsWith("Ke"u8) && IsSpace(Char(line, token + 2))) Floats3(material.Emission);
            else if (rest.StartsWith("Ns"u8) && IsSpace(Char(line, token + 2))) material.Shininess = ParseFloat(line, ref p);
            else if (Keyword(rest, "map_Kd")) material.DiffuseTex = TexName(line, token + 7);
            else if (Keyword(rest, "map_Ks")) material.SpecularTex = TexName(line, token + 7);
            else if (Keyword(rest, "map_bump")) material.BumpTex = TexName(line, token + 9);
            else if (Keyword(rest, "bump")) material.BumpTex = TexName(line, token + 5);
            else if (Keyword(rest, "disp")) material.DisplacementTex = TexName(line, token + 5);

            void Floats3(float[] target)
            {
                target[0] = ParseFloat(line, ref p);
                target[1] = ParseFloat(line, ref p);
                target[2] = ParseFloat(line, ref p);
            }
        }
        if (material.Name != null) materials.Add(material);

        static bool Keyword(ReadOnlySpan<byte> rest, string keyword) =>
            rest.Length > keyword.Length && rest.StartsWith(Encoding.ASCII.GetBytes(keyword)) && IsSpace(rest[keyword.Length]);

        // The rest of the line, up to a CR or LF (my_strdup).
        static string TexName(byte[] line, int start) => start >= line.Length ? "" : Encoding.UTF8.GetString(line.AsSpan(start)).TrimEnd('\r');
    }
}
