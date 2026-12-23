using Raylib_cs;
using Yeti.Assets;
using RlColor = Raylib_cs.Color;
using RlMesh = Raylib_cs.Mesh;
using RlModel = Raylib_cs.Model;

namespace Yeti.Backend.Raylib;

/// <summary>
/// raylib's CPU asset importers: stb_image through <c>LoadImageFromMemory</c> (JPEG through <see cref="JpegDecoder"/>), stb_truetype through
/// <c>LoadFontData</c>/<c>GenImageFontAtlas</c>, cgltf/tinyobj through <c>LoadModel</c> and <c>LoadModelAnimations</c>.
/// Results are copied into managed memory and raylib's copies freed. The default font and primitive meshes are the C#
/// ports shared with the SDL3 backend (<see cref="Backend.DefaultFont"/>, <see cref="MeshGen"/>).
/// </summary>
/// <remarks>
/// <c>LoadModel</c> uploads to raylib's GL context as it loads: the meshes are copied back out and
/// raylib's GPU copies deleted (the client uploads its own on the device), while the model's textures are adopted by the
/// GL device. It tells the device that GL state changed behind it (<see cref="GlDevice.InvalidateState"/>).
/// </remarks>
internal sealed unsafe class RaylibImporters : IAssetImporters
{
    /// <summary>The importers every raylib backend shares (they keep no per-app state).</summary>
    public static readonly RaylibImporters Instance = new();

    private static DefaultFontData? _defaultFont;

    private RaylibImporters() { }

    /// <inheritdoc />
    public DefaultFontData? DefaultFont => _defaultFont;

    /// <inheritdoc />
    public bool TryDecodeImage(ReadOnlySpan<byte> data, string extension, out ImageData? image, out string? error)
    {
        image = null;
        error = null;
        if (JpegDecoder.IsJpeg(data)) return JpegDecoder.TryDecode(data, out image, out error); // off in raylib's build
        var native = Raylib_cs.Raylib.LoadImageFromMemory(extension, data.ToArray());
        if (!Raylib_cs.Raylib.IsImageValid(native))
        {
            if (native.Width != 0 || native.Height != 0) Raylib_cs.Raylib.UnloadImage(native);
            error = "not an image raylib decodes";
            return false;
        }
        try
        {
            var format = ToDeviceFormat(ref native);
            var bytes = native.Width * native.Height * format.BytesPerPixel();
            image = new ImageData(native.Width, native.Height, format, new ReadOnlySpan<byte>(native.Data, bytes).ToArray());
            return true;
        }
        catch (NotSupportedException e)
        {
            error = e.Message;
            return false;
        }
        finally
        {
            Raylib_cs.Raylib.UnloadImage(native);
        }
    }

    /// <summary>
    /// The device format an image uploads as, converting it in place when needed: 8-bit images of any layout become
    /// RGBA8 (raylib's grey, grey+alpha and RGB textures sample the same values through their swizzles), float images
    /// keep their precision (R32 → R32F, three-channel → RGBA32F).
    /// </summary>
    /// <exception cref="NotSupportedException">A compressed format.</exception>
    internal static TextureFormat ToDeviceFormat(ref Image image)
    {
        switch (image.Format)
        {
            case PixelFormat.UncompressedR8G8B8A8: return TextureFormat.Rgba8;
            case PixelFormat.UncompressedR32: return TextureFormat.R32F;
            case PixelFormat.UncompressedR32G32B32A32: return TextureFormat.Rgba32F;
            case PixelFormat.UncompressedR16G16B16A16: return TextureFormat.Rgba16F;
            case PixelFormat.UncompressedR32G32B32 or PixelFormat.UncompressedR16 or PixelFormat.UncompressedR16G16B16:
                Raylib_cs.Raylib.ImageFormat(ref image, PixelFormat.UncompressedR32G32B32A32);
                return TextureFormat.Rgba32F;
            case PixelFormat.UncompressedGrayscale or PixelFormat.UncompressedGrayAlpha or PixelFormat.UncompressedR5G6B5
                or PixelFormat.UncompressedR8G8B8 or PixelFormat.UncompressedR5G5B5A1 or PixelFormat.UncompressedR4G4B4A4:
                Raylib_cs.Raylib.ImageFormat(ref image, PixelFormat.UncompressedR8G8B8A8);
                return TextureFormat.Rgba8;
            default:
                throw new NotSupportedException($"Images in raylib's pixel format {image.Format} can't be uploaded.");
        }
    }

    /// <inheritdoc />
    public FontData? RasterizeFont(ReadOnlySpan<byte> data, int size, ReadOnlySpan<int> codepoints, int padding)
    {
        int count;
        GlyphInfo* glyphs;
        fixed (byte* bytes = data)
        fixed (int* cps = codepoints)
            glyphs = Raylib_cs.Raylib.LoadFontData(bytes, data.Length, size, cps, codepoints.Length, FontType.Default, &count);
        if (glyphs == null || count == 0)
        {
            if (glyphs != null) Raylib_cs.Raylib.UnloadFontData(glyphs, count);
            return null;
        }
        Rectangle* recs = null;
        var atlas = Raylib_cs.Raylib.GenImageFontAtlas(glyphs, &recs, count, size, padding, 0);
        try
        {
            if (atlas.Data == null) throw new InvalidDataException($"Could not build the glyph atlas ({count} glyphs at {size} px).");
            return new FontData(size, padding, CopyGlyphs(glyphs, count), CopyRecs(recs, count), ExpandGrayAlpha(atlas));
        }
        finally
        {
            if (atlas.Data != null) Raylib_cs.Raylib.UnloadImage(atlas);
            Raylib_cs.Raylib.UnloadFontData(glyphs, count);
            if (recs != null) Raylib_cs.Raylib.MemFree(recs);
        }
    }

    /// <summary>
    /// raylib's grey+alpha atlas (R = grey, G = coverage) as RGBA8 with exactly the texels its RG8 swizzle (R, R, R, G)
    /// samples, byte for byte (raylib's <c>ImageFormat</c> converts through floats and may round). Other 8-bit formats
    /// are converted by raylib.
    /// </summary>
    internal static ImageData ExpandGrayAlpha(Image image)
    {
        var count = image.Width * image.Height;
        var rgba = new byte[count * 4];
        if (image.Format == PixelFormat.UncompressedGrayAlpha)
        {
            ExpandGrayAlpha(new ReadOnlySpan<byte>(image.Data, count * 2), rgba);
            return new ImageData(image.Width, image.Height, TextureFormat.Rgba8, rgba);
        }
        var copy = Raylib_cs.Raylib.ImageCopy(image);
        try
        {
            Raylib_cs.Raylib.ImageFormat(ref copy, PixelFormat.UncompressedR8G8B8A8);
            new ReadOnlySpan<byte>(copy.Data, count * 4).CopyTo(rgba);
        }
        finally
        {
            Raylib_cs.Raylib.UnloadImage(copy);
        }
        return new ImageData(image.Width, image.Height, TextureFormat.Rgba8, rgba);
    }

    /// <summary>Grey+alpha pairs to RGBA (grey, grey, grey, alpha).</summary>
    internal static void ExpandGrayAlpha(ReadOnlySpan<byte> grayAlpha, Span<byte> rgba)
    {
        for (int i = 0, o = 0; i + 1 < grayAlpha.Length; i += 2, o += 4)
        {
            var g = grayAlpha[i];
            rgba[o] = g;
            rgba[o + 1] = g;
            rgba[o + 2] = g;
            rgba[o + 3] = grayAlpha[i + 1];
        }
    }

    private static GlyphData[] CopyGlyphs(GlyphInfo* glyphs, int count)
    {
        var result = new GlyphData[count];
        for (var i = 0; i < count; i++) result[i] = new GlyphData(glyphs[i].Value, glyphs[i].OffsetX, glyphs[i].OffsetY, glyphs[i].AdvanceX);
        return result;
    }

    private static Rect[] CopyRecs(Rectangle* recs, int count)
    {
        var result = new Rect[count];
        for (var i = 0; i < count; i++) result[i] = new Rect(recs[i].X, recs[i].Y, recs[i].Width, recs[i].Height);
        return result;
    }

    /// <summary>
    /// Makes the default font available once the window is open: the shared C# port of raylib's (<see cref="Backend.DefaultFont"/>),
    /// byte for byte the atlas, glyphs and shapes rectangle <c>InitWindow</c> makes (<c>RaylibImportSnapshotTests</c>
    /// checks it against raylib live), so nothing is read back from GL. <paramref name="msaa"/> is raylib's
    /// <c>FLAG_MSAA_4X_HINT</c>, which moves the shapes rectangle.
    /// </summary>
    internal static void CaptureDefaultFont(bool msaa) => _defaultFont = Backend.DefaultFont.Create(msaa);

    /// <summary>Forgets the default font (the window closed).</summary>
    internal static void ForgetDefaultFont() => _defaultFont = null;

    /// <summary>
    /// raylib's glTF loader keeps the metallic, roughness and emissive factors only when the material has the
    /// matching texture, and drops the normal scale and occlusion strength; read them all from the file (its material
    /// <c>i</c> is raylib's <c>i + 1</c>, after the default material).
    /// </summary>
    private static void ApplyGltfFactors(ModelData model, AssetLoadContext context, string? stagedPath)
    {
        if (!GltfMaterials.IsGltf(context.Path)) return;
        byte[] file;
        try
        {
            file = stagedPath != null ? File.ReadAllBytes(stagedPath) : context.ReadAllBytes();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return; // raylib read it a moment ago; without the bytes the materials keep the defaults
        }
        ApplyGltfFactors(model, file);
    }

    /// <summary>Sets the PBR factors of <paramref name="model"/>'s materials from a .gltf or .glb file's bytes (material i of the file is i + 1).</summary>
    internal static void ApplyGltfFactors(ModelData model, ReadOnlySpan<byte> file)
    {
        var factors = GltfMaterials.Read(file);
        for (var i = 0; i < factors.Length && i + 1 < model.Materials.Length; i++) model.Materials[i + 1].Pbr = factors[i];
    }

    /// <summary>
    /// raylib takes the bind pose from the joints' rest pose and keeps bone names in 32-byte fields; put back the
    /// file's inverse bind matrices (<see cref="GltfSkins.ApplyInverseBinds"/>) and the joints' whole names.
    /// </summary>
    private static void ApplyGltfSkin(ModelData model, AssetLoadContext context, string? stagedPath)
    {
        if (!GltfMaterials.IsGltf(context.Path) || ReadModelFile(context, stagedPath) is not { } file) return;
        if (GltfSkins.JointNames(file) is { } names && names.Length == model.Bones.Length) // whole names (raylib cuts them to 31 bytes)
            for (var b = 0; b < names.Length; b++) model.Bones[b] = new BoneData(names[b], model.Bones[b].Parent);
        var folder = stagedPath != null ? Path.GetDirectoryName(Path.GetFullPath(stagedPath)) : null;
        GltfSkins.ApplyInverseBinds(model, file, uri => ReadSide(context, folder, uri), context.Path);
    }

    private static byte[]? ReadModelFile(AssetLoadContext context, string? stagedPath)
    {
        try
        {
            return stagedPath != null ? File.ReadAllBytes(stagedPath) : context.ReadAllBytes();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A glTF buffer next to the model: through the asset context, or inside a staged model's folder.</summary>
    private static byte[]? ReadSide(AssetLoadContext context, string? stagedFolder, string uri)
    {
        try
        {
            if (stagedFolder == null) return context.Exists(uri) ? context.ReadAllBytes(uri) : null;
            var path = Path.GetFullPath(uri, stagedFolder);
            var inside = path.StartsWith(stagedFolder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            return inside && File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public ModelData ImportModel(AssetLoadContext context, string? stagedPath, IGpuDevice device, int startBytes = 0)
    {
        RlModel native;
        IReadOnlyList<string> missing = []; // only a routed load records missing files
        if (stagedPath != null) native = Raylib_cs.Raylib.LoadModel(stagedPath); // a staged OBJ: raylib reads the copies on disk
        else
        {
            using (RaylibFiles.Route(context))
                native = Raylib_cs.Raylib.LoadModel(context.Path);
            missing = RaylibFiles.Missing;
        }
        GlDevice.Current?.InvalidateState(); // LoadModel uploaded meshes and textures through rlgl
        if (native.MeshCount == 0 || native.Meshes == null)
        {
            if (native.MeshCount != 0 || native.MaterialCount != 0) Free(native, null);
            throw new InvalidDataException($"Could not load model '{context.Path}'." +
                (missing.Count > 0 ? $" Missing: {string.Join(", ", missing)}." : ""));
        }
        var adopted = new Dictionary<uint, GpuTexture>();
        try
        {
            var model = new ModelData { Transform = native.Transform };
            var box = Raylib_cs.Raylib.GetModelBoundingBox(native); // includes the model transform
            model.BoundsMin = box.Min;
            model.BoundsMax = box.Max;
            model.Meshes = new MeshData[native.MeshCount];
            for (var m = 0; m < native.MeshCount; m++) model.Meshes[m] = CopyMesh(native.Meshes[m]);
            model.MeshMaterial = new int[native.MeshCount];
            if (native.MeshMaterial != null)
                for (var m = 0; m < native.MeshCount; m++) model.MeshMaterial[m] = native.MeshMaterial[m];
            model.Materials = new MaterialData[Math.Max(native.MaterialCount, 0)];
            var gl = device as GlDevice;
            var defaultTexture = Rlgl.GetTextureIdDefault();
            for (var m = 0; m < native.MaterialCount; m++)
            {
                var maps = native.Materials[m].Maps;
                if (maps == null) continue;
                for (var i = 0; i < MaterialMaps.Count; i++)
                {
                    ref var map = ref model.Materials[m].Maps[i];
                    map.Color = Color(maps[i].Color);
                    map.Value = maps[i].Value;
                    var id = maps[i].Texture.Id;
                    if (id == 0) continue;
                    if (id == defaultTexture) map.Texture = device.White;
                    else if (adopted.TryGetValue(id, out var known)) map.Texture = known;
                    else if (gl != null) adopted[id] = map.Texture = Adopt(gl, maps[i].Texture);
                }
            }
            ApplyGltfFactors(model, context, stagedPath);
            MeshTangents.Ensure(model, device.White); // normal-mapped meshes without tangents get generated ones
            var skeleton = native.Skeleton;
            if (skeleton.BoneCount > 0 && skeleton.Bones != null && skeleton.BindPose != null)
            {
                model.Bones = new BoneData[skeleton.BoneCount];
                model.BindPose = new PoseData[skeleton.BoneCount];
                for (var b = 0; b < skeleton.BoneCount; b++)
                {
                    model.Bones[b] = new BoneData(skeleton.Bones[b].NameToString(), skeleton.Bones[b].Parent);
                    model.BindPose[b] = *(PoseData*)&skeleton.BindPose[b];
                }
                ApplyGltfSkin(model, context, stagedPath);
            }
            Free(native, adopted);
            return model;
        }
        catch
        {
            foreach (var (_, texture) in adopted) device.Destroy(texture);
            Free(native, adopted);
            throw;
        }
    }

    /// <summary>
    /// Puts a texture raylib loaded on the GL device: the device owns it from now on. Its sampling is recorded as raylib
    /// left it (<c>rlLoadTexture</c>: nearest and repeat, or trilinear when the image brought mipmaps).
    /// </summary>
    private static GpuTexture Adopt(GlDevice gl, Texture2D texture)
    {
        var levels = Math.Max(1, texture.Mipmaps);
        var sampler = levels > 1 ? new SamplerDesc(Filter.Linear, Filter.Linear, MipFilter.Linear) : new SamplerDesc(Filter.Nearest, Filter.Nearest);
        var format = texture.Format switch
        {
            PixelFormat.UncompressedR32 => TextureFormat.R32F,
            PixelFormat.UncompressedR32G32B32A32 or PixelFormat.UncompressedR32G32B32 => TextureFormat.Rgba32F,
            PixelFormat.UncompressedR16G16B16A16 or PixelFormat.UncompressedR16G16B16 => TextureFormat.Rgba16F,
            _ => TextureFormat.Rgba8, // what it samples as (grey and RGB through raylib's swizzles)
        };
        return gl.AdoptTexture(texture.Id, new TextureDesc(texture.Width, texture.Height, format, TextureUsage.Sampled, levels, Name: "model"), owned: true, sampler);
    }

    /// <summary>
    /// Frees raylib's model: its meshes (VAOs, buffers, CPU arrays) and material map arrays. Textures that were adopted
    /// are the device's now; any other non-default texture (a load that failed half way) is unloaded here.
    /// </summary>
    private static void Free(RlModel model, Dictionary<uint, GpuTexture>? adopted)
    {
        var defaultTexture = Rlgl.GetTextureIdDefault();
        HashSet<uint>? freed = null;
        for (var m = 0; m < model.MaterialCount; m++)
        {
            var maps = model.Materials[m].Maps;
            if (maps == null) continue;
            for (var i = 0; i < MaterialMaps.Count; i++)
            {
                var texture = maps[i].Texture;
                if (texture.Id == 0 || texture.Id == defaultTexture || (adopted != null && adopted.ContainsKey(texture.Id))) continue;
                freed ??= [];
                if (freed.Add(texture.Id)) Raylib_cs.Raylib.UnloadTexture(texture);
            }
        }
        Raylib_cs.Raylib.UnloadModel(model); // meshes and map arrays, not textures
        GlDevice.Current?.InvalidateState();
    }

    /// <inheritdoc />
    public AnimationData[] ImportAnimations(AssetLoadContext context)
    {
        var count = 0;
        ModelAnimation* clips;
        using (RaylibFiles.Route(context)) // the file and its buffers come from the asset server's file provider
            clips = Raylib_cs.Raylib.LoadModelAnimations(context.Path, ref count);
        if (clips == null || count <= 0)
        {
            if (clips != null) Raylib_cs.Raylib.UnloadModelAnimations(clips, count);
            throw new InvalidDataException($"No skeletal animations in '{context.Path}'.");
        }
        try
        {
            var result = new AnimationData[count];
            for (var i = 0; i < count; i++)
            {
                ref readonly var clip = ref clips[i];
                var frames = new PoseData[Math.Max(clip.KeyFrameCount, 0)][];
                for (var k = 0; k < frames.Length; k++)
                    frames[k] = clip.KeyframePoses == null ? [] : new ReadOnlySpan<PoseData>(clip.KeyframePoses[k], clip.BoneCount).ToArray();
                result[i] = new AnimationData { Name = clip.NameToString(), BoneCount = clip.BoneCount, Frames = frames };
            }
            WholeClipNames(result, context);
            return result;
        }
        finally
        {
            Raylib_cs.Raylib.UnloadModelAnimations(clips, count);
        }
    }

    /// <summary>
    /// raylib keeps clip names in 32-byte fields (31 UTF-8 bytes); a glTF file's own names are whole. raylib loads
    /// every animation in file order, so the names pair up by index (only when the counts agree).
    /// </summary>
    private static void WholeClipNames(AnimationData[] clips, AssetLoadContext context)
    {
        if (!GltfMaterials.IsGltf(context.Path) || ReadModelFile(context, null) is not { } file) return;
        if (GltfSkins.AnimationNames(file) is not { } names || names.Length != clips.Length) return;
        for (var i = 0; i < clips.Length; i++)
            if (names[i].Length > 0) clips[i].Name = names[i];
    }

    /// <inheritdoc />
    /// <remarks>
    /// The shared C# port of raylib's <c>GenMesh*</c> (<see cref="MeshGen"/>, byte for byte raylib's output), so
    /// no GL context is touched.
    /// </remarks>
    public MeshData GenerateMesh(MeshPrimitive shape, float a, float b, float c, int i, int j) => MeshGen.Generate(shape, a, b, c, i, j);

    /// <summary>A raylib mesh's CPU arrays, copied into managed memory.</summary>
    internal static MeshData CopyMesh(in RlMesh mesh)
    {
        var n = mesh.VertexCount;
        var data = new MeshData
        {
            VertexCount = n,
            TriangleCount = mesh.TriangleCount,
            Vertices = Copy(mesh.Vertices, n * 3),
            TexCoords = Copy(mesh.TexCoords, n * 2),
            TexCoords2 = Copy(mesh.TexCoords2, n * 2),
            Normals = Copy(mesh.Normals, n * 3),
            Tangents = Copy(mesh.Tangents, n * 4),
            Colors = Copy(mesh.Colors, n * 4),
            Indices = Copy(mesh.Indices, mesh.TriangleCount * 3),
            BoneIndices = Copy(mesh.BoneIndices, n * 4),
            BoneWeights = Copy(mesh.BoneWeights, n * 4),
            BoneCount = mesh.BoneCount,
        };
        return data;
    }

    private static T[]? Copy<T>(T* source, int count) where T : unmanaged =>
        source == null || count <= 0 ? null : new ReadOnlySpan<T>(source, count).ToArray();

    private static Color Color(RlColor c) => new(c.R, c.G, c.B, c.A);
}
