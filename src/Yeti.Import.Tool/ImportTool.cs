using System.Globalization;
using Yeti.Import.Fbx;
using Yeti.Import.Meshlets;

namespace Yeti.Import.Tool;

/// <summary>
/// <c>yeti-import</c>: imports a published asset folder in place (<see cref="ImportPublisher"/>). Problems are printed in
/// MSBuild's canonical format (<c>path: error YI001: ...</c>), so the <c>Exec</c> in <c>Yeti.Build</c> reports them.
/// </summary>
internal static class ImportTool
{
    public const string Usage = """
        yeti-import <assets folder> [options]
          Imports a published asset folder in place: textures become BC-compressed KTX2, FBX models GLB, GLB models gain
          meshlets (YETI_meshlets, for the native Vulkan backend's mesh shaders); each product
          replaces its source, sidecars (*.import.json) are removed, and .yeti/imports.json maps sources to products.
        Options:
          --cache <folder>        the import cache (default: ./.yeti/import-cache)
          --compression bc|none   compress textures whose settings say auto (default none)
          --min-size <px>         auto textures smaller than this on a side stay uncompressed (default 64)
          --overrides <file>      per-asset settings from <YetiTexture> items: <path>TAB<key>=<value>;...
          --no-fbx                leave .fbx files as they are
          --no-meshlets           leave .glb files as they are (no meshlet stream)
          --parallel <n>          sources imported at once (default: the processor count)
          --verbose               list every asset
        Exit codes: 0 done, 1 an asset failed to import, 2 bad arguments.
        """;

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        string? assets = null, cache = null, overrides = null;
        bool compress = false, fbx = true, meshlets = true, verbose = false;
        int minSize = 64, parallel = Environment.ProcessorCount;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{arg} needs a value");
            try
            {
                switch (arg)
                {
                    case "--cache": cache = Next(); break;
                    case "--overrides": overrides = Next(); break;
                    case "--no-fbx": fbx = false; break;
                    case "--no-meshlets": meshlets = false; break;
                    case "--verbose": verbose = true; break;
                    case "--compression":
                        var c = Next().Trim().ToLowerInvariant();
                        compress = c switch { "bc" => true, "none" or "" => false, _ => throw new ArgumentException($"--compression is bc or none, not '{c}'") };
                        break;
                    case "--min-size":
                        if (!int.TryParse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture, out minSize) || minSize < 0)
                            throw new ArgumentException("--min-size is a number of pixels, 0 or more");
                        break;
                    case "--parallel":
                        if (!int.TryParse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parallel) || parallel < 1)
                            throw new ArgumentException("--parallel is 1 or more");
                        break;
                    case "-h" or "--help" or "-?":
                        output.WriteLine(Usage);
                        return 0;
                    default:
                        if (arg.StartsWith('-') || assets != null) throw new ArgumentException($"unknown argument '{arg}'");
                        assets = arg;
                        break;
                }
            }
            catch (ArgumentException e)
            {
                error.WriteLine($"yeti-import: error YI002: {e.Message}");
                error.WriteLine(Usage);
                return 2;
            }
        }
        if (assets == null)
        {
            error.WriteLine("yeti-import: error YI002: no assets folder given");
            error.WriteLine(Usage);
            return 2;
        }

        var root = Path.GetFullPath(assets);
        var pipeline = new ImportPipeline(cache != null ? new ImportCache(cache) : ImportCache.ForProject(Environment.CurrentDirectory))
            .Add(new ExtensionFilter(new TextureProcessor(new TextureProcessorOptions { Compress = compress, MinSize = minSize, Decoder = new RaylibTextureDecoder() }),
                RaylibTextureDecoder.Unsupported));
        if (fbx) pipeline.Add(new FbxProcessor());
        if (meshlets) pipeline.Add(new MeshletProcessor());
        var publisher = new ImportPublisher(pipeline) { Parallelism = parallel };
        if (overrides != null)
        {
            if (!File.Exists(overrides))
            {
                error.WriteLine($"{overrides}: error YI002: the overrides file doesn't exist");
                return 2;
            }
            foreach (var problem in publisher.ReadOverrides(overrides)) output.WriteLine($"{overrides}: warning YI003: {problem}");
        }

        // JPEG and TGA: the game can't load them either (RaylibTextureDecoder), so say so where the build shows it.
        if (Directory.Exists(root))
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                if (RaylibTextureDecoder.Unsupported.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    output.WriteLine($"{file}: warning YI004: JPEG and TGA ship as they are: neither yeti-import nor the game's raylib decoder reads them (raylib's build has them off); use PNG or BMP");

        PublishSummary summary;
        try
        {
            summary = publisher.Run(root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error.WriteLine($"{root}: error YI001: {e.Message}");
            return 1;
        }

        if (verbose)
        {
            foreach (var line in summary.Made) output.WriteLine("  " + line);
            foreach (var line in summary.Kept) output.WriteLine("  kept " + line);
        }
        foreach (var w in summary.Warnings) output.WriteLine(Canonical(root, w, "warning YI003"));
        foreach (var e in summary.Errors) error.WriteLine(Canonical(root, e, "error YI001"));
        output.WriteLine($"yeti-import: {summary} ({root})");
        return summary.Errors.Count > 0 ? 1 : 0;
    }

    /// <summary><c>rel: message</c> as <c>&lt;full path&gt;: &lt;kind&gt;: message</c>.</summary>
    private static string Canonical(string root, string entry, string kind)
    {
        var colon = entry.IndexOf(": ", StringComparison.Ordinal);
        return colon < 0 ? $"yeti-import: {kind}: {entry}" : $"{Path.Combine(root, entry[..colon])}: {kind}: {entry[(colon + 2)..]}";
    }
}
