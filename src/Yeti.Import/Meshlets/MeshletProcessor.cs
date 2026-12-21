using System.Globalization;

namespace Yeti.Import.Meshlets;

/// <summary>
/// The import processor that adds the meshlet stream to GLB models (D-077 A7): <c>tree.glb</c> becomes
/// <c>tree.glb.glb</c>, the same model plus the <c>YETI_meshlets</c> extension (<see cref="GlbMeshlets"/>), which the
/// native Vulkan backend draws with mesh shaders or GPU-culled indirect draws. Every other backend ignores the extension.
/// Register it with <c>pipeline.Add(new MeshletProcessor())</c>; <c>yeti-import</c> does unless given <c>--no-meshlets</c>.
/// </summary>
/// <remarks>
/// meshoptimizer v1.3 (MIT) builds the meshlets through Yeti's native wrapper (<c>yeti_meshopt</c>), at import time only.
/// A model whose primitives are all smaller than <see cref="MeshletOptions.MinTriangles"/>, or whose buffer is external,
/// ships as it is. Models without the stream still load everywhere; on the native full tier the renderer builds simpler
/// meshlets for them at load (D-077 A7 addendum).
/// </remarks>
public sealed class MeshletProcessor : IAssetProcessor
{
    /// <summary>The processor version, part of every model's cache key. Bump it when the output changes.</summary>
    public const int Version = 1;

    private static readonly string[] SourceExtensions = [".glb"];

    /// <summary>Creates the processor with meshlet limits (the defaults when null).</summary>
    public MeshletProcessor(MeshletOptions? options = null)
    {
        Options = options ?? new MeshletOptions();
        Options.Validate();
    }

    /// <summary>The meshlet limits.</summary>
    public MeshletOptions Options { get; }

    /// <summary>Whether meshoptimizer's native library (<c>yeti_meshopt</c>) is built and loadable here.</summary>
    public static bool IsAvailable => MeshletBuilder.IsAvailable;

    /// <inheritdoc/>
    public IReadOnlyList<string> Extensions => SourceExtensions;

    /// <inheritdoc/>
    public string ProductExtension => ".glb";

    /// <inheritdoc/>
    public string CacheKey => string.Create(CultureInfo.InvariantCulture,
        $"meshlets/{Version};format={GlbMeshlets.FormatVersion};meshopt={MeshletBuilder.NativeVersion?.ToString(CultureInfo.InvariantCulture) ?? "missing"};abi={YetiMeshoptNative.Abi};{Options.Key}");

    /// <inheritdoc/>
    public ProcessResult Process(ImportContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!MeshletBuilder.IsAvailable)
            throw new DllNotFoundException("yeti_meshopt (meshoptimizer v1.3) isn't built: run native/meshoptimizer/build.ps1 (Windows) or build.sh (Linux/macOS)");
        var warnings = new List<string>();
        byte[]? glb;
        string note;
        try
        {
            glb = GlbMeshlets.Embed(context.Source.Span, Options, warnings, out note);
        }
        catch (InvalidDataException e)
        {
            throw new InvalidDataException($"{context.SourcePath}: {e.Message}", e);
        }
        foreach (var w in warnings) context.Warn(w);
        return glb is null ? ProcessResult.UseSource(note) : ProcessResult.Made(glb, note);
    }
}
