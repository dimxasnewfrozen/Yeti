using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Yeti.Import;

/// <summary>
/// The publish step of the import pipeline (docs/design/shipping-essentials.md 3.3, caller 1): imports every source
/// asset in a <b>published</b> asset folder, puts each product next to its source's place (<c>rock.png</c> becomes
/// <c>rock.png.ktx2</c>), deletes the source and the sidecars, and writes the redirect manifest
/// <c>.yeti/imports.json</c> that <c>ImportRedirects</c> in Yeti.Core reads. Used by the <c>yeti-import</c> tool, which
/// <c>Yeti.Build</c>'s <c>YetiImportAssets</c> target runs before packing.
/// </summary>
/// <remarks>
/// Settings per asset: the pipeline's defaults, then the asset's MSBuild item metadata (<see cref="Overrides"/>), then
/// its sidecar. A source that stays as it is (no product) also loses a stale product from an earlier publish to the same
/// folder. Products come from <see cref="ImportPipeline.Cache"/>, so a second publish encodes nothing.
/// </remarks>
internal sealed class ImportPublisher(ImportPipeline pipeline)
{
    /// <summary>The manifest's path relative to the asset folder (the same constant as Core's <c>ImportRedirects</c>).</summary>
    public const string ManifestPath = ".yeti/imports.json";

    /// <summary>The manifest format version.</summary>
    public const int ManifestVersion = 1;

    /// <summary>Per-asset settings from MSBuild item metadata, by path relative to the asset folder (forward slashes), as sidecar JSON.</summary>
    public Dictionary<string, byte[]> Overrides { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many sources are imported at once (default: the processor count).</summary>
    public int Parallelism { get; init; } = Environment.ProcessorCount;

    /// <summary>Imports the published asset folder <paramref name="assetRoot"/> in place.</summary>
    public PublishSummary Run(string assetRoot)
    {
        var root = Path.GetFullPath(assetRoot);
        var summary = new PublishSummary();
        if (!Directory.Exists(root)) return summary;

        var files = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = Relative(root, file);
            if (rel.StartsWith(".yeti/", StringComparison.Ordinal)) continue; // the manifest and editor files
            files.Add(rel);
        }
        files.Sort(StringComparer.Ordinal);

        var sidecars = files.Where(f => f.EndsWith(ImportSettings.SidecarSuffix, StringComparison.OrdinalIgnoreCase)).ToList();
        var sources = files.Where(f => !f.EndsWith(ImportSettings.SidecarSuffix, StringComparison.OrdinalIgnoreCase) && pipeline.FindProcessor(f) != null).ToList();

        var results = new ConcurrentDictionary<string, Outcome>(StringComparer.Ordinal);
        Parallel.ForEach(sources, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Parallelism) }, rel =>
            results[rel] = ImportOne(root, rel));

        var redirects = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var rel in sources)
        {
            var outcome = results[rel];
            foreach (var w in outcome.Warnings) summary.Warnings.Add($"{rel}: {w}");
            var processor = pipeline.FindProcessor(rel)!;
            var full = Path.Combine(root, rel);
            var productRel = ImportPipeline.ProductName(rel, processor);
            var productFull = Path.Combine(root, productRel);
            if (outcome.Error != null)
            {
                summary.Errors.Add($"{rel}: {outcome.Error}");
                continue;
            }
            if (outcome.Result?.ProductPath is not { } product)
            {
                // Ships as it is; a product left by an earlier publish to this folder would be dead weight.
                if (File.Exists(productFull)) File.Delete(productFull);
                summary.Kept.Add($"{rel}: {outcome.Result?.Note ?? outcome.Skipped}");
                continue;
            }
            File.Copy(product, productFull, overwrite: true);
            File.Delete(full);
            redirects[rel] = productRel;
            summary.Made.Add($"{rel} -> {Path.GetFileName(productRel)}" + (outcome.Result.FromCache ? " (cached)" : $" ({outcome.Result.Note})"));
            if (outcome.Result.FromCache) summary.Cached++;
        }

        // Sidecars are build input: they never ship.
        foreach (var rel in sidecars) File.Delete(Path.Combine(root, rel));
        WriteManifest(root, redirects);
        summary.Redirects = redirects;
        return summary;
    }

    private Outcome ImportOne(string root, string rel)
    {
        var full = Path.Combine(root, rel);
        var warnings = new List<string>();
        try
        {
            var settings = pipeline.Defaults;
            if (Overrides.TryGetValue(rel, out var metadata)) settings = ImportSettings.ParseSidecar(metadata, settings, warnings);
            var sidecar = ImportSettings.SidecarPath(full);
            if (File.Exists(sidecar)) settings = ImportSettings.ParseSidecar(File.ReadAllBytes(sidecar), settings, warnings);
            var result = pipeline.Import(full, settings);
            warnings.AddRange(result.Warnings);
            return new Outcome(result, null, null, warnings);
        }
        catch (DllNotFoundException e)
        {
            // A processor's native library is missing (FBX without yeti_fbx): the source ships, and the build says so.
            warnings.Add($"not imported, it ships as it is: {e.Message}");
            return new Outcome(null, "its processor's native library is missing", null, warnings);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Processors name the file in their messages; the summary names it once.
            var message = e.Message.StartsWith(full + ": ", StringComparison.Ordinal) ? e.Message[(full.Length + 2)..] : e.Message;
            return new Outcome(null, null, message, warnings);
        }
    }

    /// <summary>Writes <c>.yeti/imports.json</c>, or deletes a stale one when nothing is redirected.</summary>
    internal static void WriteManifest(string root, IReadOnlyDictionary<string, string> redirects)
    {
        var path = Path.Combine(root, ManifestPath);
        if (redirects.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            var folder = Path.GetDirectoryName(path)!;
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteNumber("version", ManifestVersion);
            json.WriteStartObject("redirects");
            foreach (var (source, product) in redirects.OrderBy(p => p.Key, StringComparer.Ordinal)) json.WriteString(source, product);
            json.WriteEndObject();
            json.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        File.WriteAllBytes(path, stream.ToArray());
    }

    /// <summary>
    /// Reads the overrides file <c>Yeti.Build</c> writes from <c>&lt;YetiTexture&gt;</c> items: one line per asset,
    /// <c>&lt;path relative to the asset folder&gt;\t&lt;key&gt;=&lt;value&gt;;...</c> with the sidecar keys
    /// (<c>compression</c>, <c>srgb</c>, <c>mips</c>, <c>usage</c>, <c>quality</c>). <c>compression=bc</c> means "compressed, the
    /// format chosen by usage" (BC7, BC5 for normal maps, BC4 for masks) even when the project's compression is off.
    /// </summary>
    /// <returns>Problems with the file; the lines that are fine still apply.</returns>
    public List<string> ReadOverrides(string path)
    {
        var problems = new List<string>();
        var number = 0;
        foreach (var raw in File.ReadAllLines(path))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var tab = line.IndexOf('\t', StringComparison.Ordinal);
            if (tab <= 0)
            {
                problems.Add($"{Path.GetFileName(path)}({number}): expected '<path><TAB><key>=<value>;...'");
                continue;
            }
            var rel = line[..tab].Trim().Replace('\\', '/');
            var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in line[(tab + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = pair.IndexOf('=', StringComparison.Ordinal);
                if (eq <= 0) continue;
                var value = pair[(eq + 1)..].Trim();
                if (value.Length > 0) values[pair[..eq].Trim()] = value;
            }
            if (values.Count == 0) continue;
            Overrides[rel] = ToSidecarJson(values);
        }
        return problems;
    }

    /// <summary>Item metadata as sidecar JSON: booleans as JSON booleans, <c>compression=bc</c> resolved by usage.</summary>
    internal static byte[] ToSidecarJson(IReadOnlyDictionary<string, string> values)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            foreach (var (key, value) in values)
            {
                var name = key.ToLowerInvariant();
                if (name is "srgb" or "mips" && bool.TryParse(value, out var flag)) json.WriteBoolean(name, flag);
                else if (name == "compression" && value.Equals("bc", StringComparison.OrdinalIgnoreCase))
                {
                    var usage = values.FirstOrDefault(p => p.Key.Equals("usage", StringComparison.OrdinalIgnoreCase)).Value;
                    json.WriteString(name, usage?.ToLowerInvariant() switch { "normal" => "bc5", "mask" => "bc4", _ => "bc7" });
                }
                else if (name is "framerate" or "scale" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    json.WriteNumber(name, number);
                else json.WriteString(name, value);
            }
            json.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static string Relative(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

    private sealed record Outcome(ImportResult? Result, string? Skipped, string? Error, List<string> Warnings);
}

/// <summary>What <see cref="ImportPublisher.Run"/> did.</summary>
internal sealed class PublishSummary
{
    /// <summary>Sources replaced by products (<c>path -> product (note)</c>).</summary>
    public List<string> Made { get; } = [];

    /// <summary>How many of <see cref="Made"/> came from the cache.</summary>
    public int Cached { get; set; }

    /// <summary>Sources that ship as they are, with the reason.</summary>
    public List<string> Kept { get; } = [];

    /// <summary>Problems that didn't stop the import.</summary>
    public List<string> Warnings { get; } = [];

    /// <summary>Sources that couldn't be imported; the publish should fail.</summary>
    public List<string> Errors { get; } = [];

    /// <summary>The manifest's entries.</summary>
    public IReadOnlyDictionary<string, string> Redirects { get; set; } = new Dictionary<string, string>();

    /// <summary>A one-line summary.</summary>
    public override string ToString()
    {
        var b = new StringBuilder();
        b.Append(CultureInfo.InvariantCulture, $"{Made.Count} imported ({Cached} from the cache), {Kept.Count} kept as they are");
        if (Warnings.Count > 0) b.Append(CultureInfo.InvariantCulture, $", {Warnings.Count} warning(s)");
        if (Errors.Count > 0) b.Append(CultureInfo.InvariantCulture, $", {Errors.Count} error(s)");
        return b.ToString();
    }
}
