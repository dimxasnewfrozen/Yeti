using System.Numerics;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <content>What the renderers report (M24 A7): which textures they draw, and how finely they are seen.</content>
public sealed partial class TextureStreaming
{
    /// <summary>
    /// Reports that <paramref name="texture"/> is drawn this frame across about <paramref name="projectedSizePx"/>
    /// pixels (the larger side of what it covers on screen). For a game's own renderers; Yeti's 3D renderers report the
    /// textures they draw themselves. Call in <c>Render</c>; textures that don't stream are ignored.
    /// </summary>
    public void Report(Texture texture, float projectedSizePx)
    {
        if (texture.Id > 0 && _indexByAsset.TryGetValue(texture.Id, out var index)) Report(index, projectedSizePx > 0 ? 1f / projectedSizePx : float.PositiveInfinity);
    }

    /// <summary>
    /// Reports texture <paramref name="index"/> with the share of it one pixel covers (<paramref name="uvPerPixel"/>). Its
    /// smaller side counts, so neither direction is too blurry; a negative mip bias (temporal anti-aliasing) asks for more.
    /// </summary>
    private void Report(int index, float uvPerPixel)
    {
        ref readonly var t = ref _tracked[index];
        var texels = Math.Min(t.Width, t.Height) * Math.Max(1e-3f, TexelDensity) * uvPerPixel;
        _planner.Report(index, float.IsFinite(texels) ? MathF.Log2(Math.Max(texels, 1e-6f)) + GpuInterop.MipBias : t.Levels);
    }

    /// <summary>Reports a texture asset; <paramref name="uvPerPixel"/> 0 only claims it (a 3D renderer uses it, but it isn't in view).</summary>
    internal void ReportTexture(Texture texture, float uvPerPixel)
    {
        if (texture.Id <= 0 || !_indexByAsset.TryGetValue(texture.Id, out var index)) return;
        if (uvPerPixel > 0) Report(index, uvPerPixel);
        else _planner.Claim(index);
    }

    /// <summary>
    /// Reports the maps of <paramref name="material"/> on <paramref name="mesh"/>, seen at <paramref name="pixelsPerUnit"/>
    /// pixels per unit of the mesh's own space at its nearest point; 0 only claims them. A mesh without usable UVs counts as
    /// showing the texture once across its bounds (<paramref name="radius"/>, the mesh's own).
    /// </summary>
    internal void ReportMaterial(in Material material, MeshData? mesh, float radius, float pixelsPerUnit)
    {
        var uvPerPixel = pixelsPerUnit > 0 ? DensityOf(mesh, radius) / pixelsPerUnit : 0f;
        ReportTexture(material.Texture, uvPerPixel);
        ReportTexture(material.NormalMap, uvPerPixel);
        ReportTexture(material.MetallicRoughnessMap, uvPerPixel);
        ReportTexture(material.OcclusionMap, uvPerPixel);
        ReportTexture(material.EmissiveMap, uvPerPixel);
        ReportUniforms(material.Uniforms, uvPerPixel);
    }

    /// <summary>Reports a custom shader's textures as the mesh's own UVs show them: what the shader does with them isn't known.</summary>
    internal void ReportUniforms(in MaterialUniforms uniforms, float uvPerPixel)
    {
        if (uniforms.IsEmpty) return;
        for (var i = 0; i < MaterialUniforms.Capacity; i++)
            if (uniforms[i] is { Kind: MaterialUniformKind.Texture } u) ReportTexture(u.Texture, uvPerPixel);
    }

    /// <summary>A mesh's <see cref="UvDensity"/>, measured once per upload; the texture once across the bounds when it has none (or its vertices change).</summary>
    private static float DensityOf(MeshData? mesh, float radius)
    {
        if (mesh?.Gpu is { Dynamic: false } gpu)
        {
            if (float.IsNaN(gpu.UvDensity)) gpu.UvDensity = UvDensity.Of(mesh);
            if (gpu.UvDensity > 0f) return gpu.UvDensity;
        }
        return 0.5f / MathF.Max(radius, 1e-6f);
    }

    /// <summary>
    /// Reports a model's maps, for the meshes level <paramref name="level"/> draws (all of them for -1), seen at
    /// <paramref name="pixelsPerUnit"/> pixels per unit of the model's space at its nearest point; 0 only claims them.
    /// </summary>
    internal void ReportModel(ModelAsset model, int level, float pixelsPerUnit)
    {
        if (model.StreamedMaps is not { } maps) return;
        for (var i = 0; i < model.Native.MeshCount; i++)
        {
            if (maps[ModelRendererKind.MaterialIndex(model.Native, i)] is not { } indices) continue;
            var visible = pixelsPerUnit > 0 && (level < 0 || model.InLod(i, level));
            var density = model.UvDensity[i] > 0f ? model.UvDensity[i] : 0.5f / MathF.Max(model.Bounds.Radius, 1e-6f);
            foreach (var index in indices)
                if (visible) Report(index, density / pixelsPerUnit);
                else _planner.Claim(index);
        }
    }

    /// <summary>
    /// Whether renderers should claim the textures of what is out of view too: some are unclaimed, and a moment ago textures
    /// loaded, streaming was turned on or what there is to draw changed (<see cref="Gathered"/>). Not for longer than it
    /// matters, so a UI texture nothing ever claims doesn't cost every frame.
    /// </summary>
    internal bool Unclaimed => _planner.UnclaimedCount > 0 && _now - _claimsFrom <= GraceSeconds + 0.25;

    /// <summary>
    /// The 3D renderables of the frame: when they aren't the last ones, renderers claim for a while again, since a
    /// texture may have loaded long before the first entity that draws it.
    /// </summary>
    internal void Gathered(ReadOnlySpan<RenderItem3D> items)
    {
        if (_planner.UnclaimedCount == 0 || Unclaimed) return;
        ulong all = 0; // whatever their order
        foreach (ref readonly var item in items)
        {
            var hash = (item.SortKey + 1) * 0x9E3779B97F4A7C15;
            all += hash ^ (hash >> 32);
        }
        if (all == _gathered) return;
        _gathered = all;
        _claimsFrom = _now;
    }

    /// <summary>
    /// Asks for what baking an impostor needs (its source <paramref name="pixels"/> across a bounding sphere of
    /// <paramref name="radius"/>) and returns whether it is all there.
    /// </summary>
    internal bool ReadyToBake(in ImpostorSource source, ModelAsset? model, MeshData? mesh, float radius, float pixels)
    {
        var pixelsPerUnit = pixels / (2f * MathF.Max(radius, 1e-6f));
        if (model == null)
        {
            if (!_indexByAsset.TryGetValue(source.Texture, out var index)) return true;
            Report(index, DensityOf(mesh, radius) / pixelsPerUnit);
            return Ready(index);
        }
        ReportModel(model, 0, pixelsPerUnit);
        var ready = true;
        if (model.StreamedMaps is { } maps)
            foreach (var indices in maps)
                if (indices != null)
                    foreach (var index in indices) ready &= Ready(index);
        return ready;
    }

    private bool Ready(int index) => _planner.Top(index) <= _planner.Wanted(index);

    /// <summary>
    /// Pixels per world unit at the nearest point of a bounding sphere, as <see cref="Renderer3D.ProjectedDiameter"/>
    /// measures it: at the near plane from inside it.
    /// </summary>
    internal static float PixelsPerUnit(in CameraView view, Vector3 center, float radius)
    {
        var r = MathF.Max(radius, 1e-4f);
        return Renderer3D.ProjectedDiameter(view, center, r) / (2f * r);
    }
}

/// <summary>How finely a mesh's UVs map a texture onto its surface (M24 A7). Pure.</summary>
internal static class UvDensity
{
    private const int Bins = 256, BinsPerOctave = 8;

    /// <summary>
    /// The share of the texture a unit of the mesh's surface covers, in the direction that covers least, at the 2nd
    /// percentile of its area: nearly every triangle packs the texture at least this densely, so a mip picked with it is fine
    /// enough. 0 when the mesh has no usable UVs.
    /// </summary>
    public static float Of(MeshData mesh)
    {
        if (mesh.Vertices is not { } p || mesh.TexCoords is not { } uv) return 0f;
        Span<float> area = stackalloc float[Bins];
        area.Clear();
        var total = 0f;
        var triangles = mesh.Indices != null ? mesh.TriangleCount : mesh.VertexCount / 3;
        for (var t = 0; t < triangles; t++)
        {
            int a = t * 3, b = a + 1, c = a + 2;
            if (mesh.Indices is { } indices) (a, b, c) = (indices[a], indices[b], indices[c]);
            var last = Math.Max(a, Math.Max(b, c)) + 1;
            if (last * 3 > p.Length || last * 2 > uv.Length) continue;
            var pa = new Vector3(p[a * 3], p[a * 3 + 1], p[a * 3 + 2]);
            var e1 = new Vector3(p[b * 3], p[b * 3 + 1], p[b * 3 + 2]) - pa;
            var e2 = new Vector3(p[c * 3], p[c * 3 + 1], p[c * 3 + 2]) - pa;
            float u1 = uv[b * 2] - uv[a * 2], v1 = uv[b * 2 + 1] - uv[a * 2 + 1], u2 = uv[c * 2] - uv[a * 2], v2 = uv[c * 2 + 1] - uv[a * 2 + 1];
            var size = Vector3.Cross(e1, e2).Length();
            var det = u1 * v2 - v1 * u2;
            if (!(size > 0f) || !float.IsFinite(size) || !(MathF.Abs(det) > 1e-14f) || !float.IsFinite(det)) continue;
            // dP/du and dP/dv; the longest stretch of a UV unit is the largest singular value of (dP/du, dP/dv).
            var du = (e1 * v2 - e2 * v1) / det;
            var dv = (e2 * u1 - e1 * u2) / det;
            float uu = du.LengthSquared(), vv = dv.LengthSquared(), cross = Vector3.Dot(du, dv);
            var longest = MathF.Sqrt((uu + vv + MathF.Sqrt((uu - vv) * (uu - vv) + 4f * cross * cross)) * 0.5f);
            if (!(longest > 0f) || !float.IsFinite(longest)) continue;
            area[Math.Clamp((int)(Bins / 2 - MathF.Log2(longest) * BinsPerOctave), 0, Bins - 1)] += size;
            total += size;
        }
        if (!(total > 0f)) return 0f;
        var sum = 0f;
        for (var i = 0; i < Bins; i++)
        {
            sum += area[i];
            if (sum >= total * 0.02f) return MathF.Pow(2f, (i - Bins / 2) / (float)BinsPerOctave); // the bin's lower edge
        }
        return 0f;
    }
}
