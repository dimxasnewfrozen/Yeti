using System.Globalization;

namespace Yeti.Import.Fbx;

/// <summary>
/// The import processor for FBX models: <c>hero.fbx</c> becomes <c>hero.fbx.glb</c> through <see cref="FbxConverter"/>,
/// so a published game loads glTF only and ships no FBX code. Register it with
/// <c>pipeline.Add(new FbxProcessor())</c>. The sidecar's <c>frameRate</c> and <c>scale</c> apply.
/// </summary>
public sealed class FbxProcessor : IAssetProcessor
{
    /// <summary>The processor version, part of every model's cache key. Bump it when the output changes.</summary>
    public const int Version = 1;

    private static readonly string[] SourceExtensions = [".fbx"];

    /// <summary>Creates the processor with conversion limits (the defaults when null).</summary>
    public FbxProcessor(FbxImportOptions? options = null) => Options = options ?? new FbxImportOptions();

    /// <summary>The conversion limits.</summary>
    public FbxImportOptions Options { get; }

    /// <inheritdoc/>
    public IReadOnlyList<string> Extensions => SourceExtensions;

    /// <inheritdoc/>
    public string ProductExtension => ".glb";

    /// <inheritdoc/>
    public string CacheKey => string.Create(CultureInfo.InvariantCulture,
        $"fbx/{Version};ufbx={FbxConverter.NativeVersion ?? "missing"};abi={YetiFbxNative.Abi};defaultRate={Options.DefaultFrameRate}");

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
        foreach (var w in warnings) context.Warn(w);
        return ProcessResult.Made(glb, string.Create(CultureInfo.InvariantCulture, $"GLB, {glb.Length} bytes"));
    }
}
