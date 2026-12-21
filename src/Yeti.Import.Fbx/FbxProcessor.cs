using System.Globalization;
using Yeti.Import.Meshlets;

namespace Yeti.Import.Fbx;

/// <summary>
/// The import processor for FBX models: <c>hero.fbx</c> becomes <c>hero.fbx.glb</c> through <see cref="FbxConverter"/>,
/// so a published game loads glTF only and ships no FBX code. Register it with
/// <c>pipeline.Add(new FbxProcessor())</c>. The sidecar's <c>frameRate</c> and <c>scale</c> apply. When meshoptimizer's
/// native library is built (<see cref="MeshletProcessor.IsAvailable"/>), the GLB also gets the meshlet stream
/// (<see cref="Meshlets"/>, D-077 A7), as <see cref="MeshletProcessor"/> gives a <c>.glb</c> source.
/// </summary>
public sealed class FbxProcessor : IAssetProcessor
{
    /// <summary>The processor version, part of every model's cache key. Bump it when the output changes.</summary>
    public const int Version = 2;

    private static readonly string[] SourceExtensions = [".fbx"];

    /// <summary>Creates the processor with conversion limits (the defaults when null).</summary>
    public FbxProcessor(FbxImportOptions? options = null) => Options = options ?? new FbxImportOptions();

    /// <summary>The conversion limits.</summary>
    public FbxImportOptions Options { get; }

    /// <summary>The meshlet limits of the GLB's meshlet stream; null leaves the stream out (default: <see cref="MeshletOptions"/>'s defaults).</summary>
    public MeshletOptions? Meshlets { get; init; } = new();

    /// <inheritdoc/>
    public IReadOnlyList<string> Extensions => SourceExtensions;

    /// <inheritdoc/>
    public string ProductExtension => ".glb";

    /// <inheritdoc/>
    public string CacheKey => string.Create(CultureInfo.InvariantCulture,
        $"fbx/{Version};ufbx={FbxConverter.NativeVersion ?? "missing"};abi={YetiFbxNative.Abi};defaultRate={Options.DefaultFrameRate};meshlets={MeshletsKey}");

    private string MeshletsKey => Meshlets == null ? "off" : MeshletProcessor.IsAvailable ? new MeshletProcessor(Meshlets).CacheKey : "missing";

    /// <inheritdoc/>
    public ProcessResult Process(ImportContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var warnings = new List<string>();
        byte[] glb;
        try
        {
            glb = FbxConverter.ConvertToGlb(context.Source.Span, context.Settings, Options, warnings);
        }
        catch (InvalidDataException e)
        {
            throw new InvalidDataException($"{context.SourcePath}: {e.Message}", e);
        }
        var meshletNote = "";
        if (Meshlets != null && MeshletProcessor.IsAvailable)
        {
            if (GlbMeshlets.Embed(glb, Meshlets, warnings, out var note) is { } withMeshlets)
            {
                glb = withMeshlets;
                meshletNote = ", " + note;
            }
        }
        foreach (var w in warnings) context.Warn(w);
        return ProcessResult.Made(glb, string.Create(CultureInfo.InvariantCulture, $"GLB, {glb.Length} bytes{meshletNote}"));
    }
}
