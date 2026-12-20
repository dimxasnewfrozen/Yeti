using System.Globalization;
using Yeti.Tools.CompareShots;

// compare-shots <expected> <actual> [--tolerance [N]] [--max-fraction F] [--diff <dir>]
//   expected/actual: two PNG files, or two folders (every *.png in <expected> is compared with the same name in <actual>).
//   default           exact: an image passes only when it is identical (raylib against raylib)
//   --tolerance       (no number) the cross-backend rule (D-074, docs/design/sdl3-backend.md 7.2), for SDL3 against
//                     raylib on one machine: at most 0.5 % of pixels differ by more than 3 LSB in a channel, the mean
//                     absolute difference is at most 0.5 LSB, and no 8x8 block has more than 25 % of its pixels over
//                     3 LSB. Prints the three numbers per image.
//   --tolerance N     largest per-channel difference allowed (0..255), with --max-fraction F: the largest fraction of
//                     pixels allowed to differ at all (default 0). The M19 text/ImGui allowance was --tolerance 1
//                     --max-fraction 0.001
//   --diff <dir>      write <name>.diff.png for every image that differs (red = changed, brighter = bigger; with the
//                     cross-backend rule, changes within 3 LSB are dark blue)
// Prints the max and mean difference per image. Exit 0 when every image passes, 1 when any fails, 2 on bad arguments.
var positional = new List<string>();
var tolerance = 0;
var maxFraction = 0.0;
CrossBackendRule? rule = null;
string? diffDir = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--tolerance" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var n):
            tolerance = n;
            i++;
            break;
        case "--tolerance": rule = CrossBackendRule.Default; break;
        case "--max-fraction" when i + 1 < args.Length: maxFraction = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--diff" when i + 1 < args.Length: diffDir = args[++i]; break;
        default: positional.Add(args[i]); break;
    }
}
if (positional.Count != 2)
{
    Console.Error.WriteLine("usage: compare-shots <expected.png|dir> <actual.png|dir> [--tolerance [N]] [--max-fraction F] [--diff <dir>]");
    return 2;
}

var pairs = new List<(string Name, string Expected, string Actual)>();
if (Directory.Exists(positional[0]))
{
    foreach (var file in Directory.GetFiles(positional[0], "*.png").Order(StringComparer.Ordinal))
    {
        var name = Path.GetFileName(file);
        if (name.EndsWith(".diff.png", StringComparison.OrdinalIgnoreCase)) continue;
        pairs.Add((name, file, Path.Combine(positional[1], name)));
    }
}
else
{
    pairs.Add((Path.GetFileName(positional[0]), positional[0], positional[1]));
}
if (diffDir != null) Directory.CreateDirectory(diffDir);

var failed = 0;
double worstMean = 0;
var worstMax = 0;
var inv = CultureInfo.InvariantCulture;
Console.WriteLine(rule is { } r0
    ? string.Create(inv, $"cross-backend rule: over {r0.Threshold} LSB <= {r0.MaxOverFraction * 100} %, mean <= {r0.MaxMean} LSB, worst 8x8 block over {r0.Threshold} LSB <= {r0.MaxBlockFraction * 100} %")
    : string.Create(inv, $"tolerance {tolerance}, max fraction {maxFraction}"));
foreach (var (name, expectedPath, actualPath) in pairs)
{
    if (!File.Exists(actualPath))
    {
        Console.WriteLine($"FAIL {name}: missing in actual ({actualPath})");
        failed++;
        continue;
    }
    var expected = Png.Load(expectedPath);
    var actual = Png.Load(actualPath);
    var diffImage = diffDir != null && expected.Width == actual.Width && expected.Height == actual.Height
        ? new RgbaImage(expected.Width, expected.Height, new byte[expected.Pixels.Length])
        : null;
    var diff = ShotComparer.Compare(expected, actual, diffImage, rule?.Threshold ?? 0);
    var ok = rule is { } r ? diff.Passes(r) : diff.Passes(tolerance, maxFraction);
    if (!ok) failed++;
    if (!diff.SameSize)
    {
        Console.WriteLine($"FAIL {name}: size {expected.Width}x{expected.Height} vs {actual.Width}x{actual.Height}");
        continue;
    }
    worstMax = Math.Max(worstMax, diff.MaxDifference);
    worstMean = Math.Max(worstMean, diff.MeanDifference);
    Console.WriteLine(rule is { } rr
        ? string.Create(inv,
            $"{(ok ? "ok  " : "FAIL")} {name}: over {rr.Threshold} LSB {diff.OverThresholdFraction * 100:F3} %, mean {diff.MeanDifference:F4}, worst block {diff.WorstBlockFraction * 100:F1} % (max {diff.MaxDifference}, {diff.DifferentFraction * 100:F3} % differ)")
        : string.Create(inv,
            $"{(ok ? "ok  " : "FAIL")} {name}: max {diff.MaxDifference}, mean {diff.MeanDifference:F4}, {diff.DifferentPixels} of {diff.Pixels} pixels differ ({diff.DifferentFraction * 100:F3} %)"));
    if (diffImage != null && diff.DifferentPixels > 0)
        Png.Save(Path.Combine(diffDir!, Path.GetFileNameWithoutExtension(name) + ".diff.png"), diffImage);
}
Console.WriteLine(string.Create(inv, $"{pairs.Count - failed} of {pairs.Count} passed; worst max {worstMax}, worst mean {worstMean:F4}"));
return failed == 0 ? 0 : 1;
