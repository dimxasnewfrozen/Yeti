// sdl3-shader-seed: writes or checks the SDL3 backend's shader seed (M20 S1, D-074; docs/design/sdl3-backend.md 3.3).
//
//   dotnet run --project tools/sdl3-shader-seed                 compile the engine's default programs and write
//                                                               src/Yeti.Backend.Sdl3/Shaders/engine.shaderseed
//   dotnet run --project tools/sdl3-shader-seed -- --verify     compile them and compare with the checked-in seed:
//                                                               exit 1 and list the differences if it is stale
//   --seed <path>                                               another seed file (default: the repo's)
//   dotnet run --project tools/sdl3-shader-seed -- --msl <dir>  translate every engine program (and the device's clear
//                                                               programs) to MSL for SDL's Metal driver, one
//                                                               <name>.vert.metal / <name>.frag.metal pair each, and
//                                                               check SDL's Metal argument indices; the macOS CI job
//                                                               then compiles them with Xcode's metal (M21 MO2)
//
// Run it after changing an engine shader, the light-limit defaults, the preprocessor or the SDL3 toolchain (and bump
// Sdl3ShaderCompiler.ShaderAbi when the toolchain's output changes). Exit codes: 0 ok, 1 stale or failed, 2 usage.

using Yeti.Backend.Sdl3;
using Yeti.Tools.Sdl3ShaderSeed;

var verify = false;
string? path = null, msl = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--verify": verify = true; break;
        case "--seed" when i + 1 < args.Length: path = args[++i]; break;
        case "--msl" when i + 1 < args.Length: msl = args[++i]; break;
        default:
            Console.Error.WriteLine($"Unknown argument '{args[i]}'. Usage: sdl3-shader-seed [--verify] [--seed <path>] | --msl <dir>");
            return 2;
    }
}

if (msl != null) return MslExport.Run(msl);

if (path == null)
{
    var root = FindRoot(Directory.GetCurrentDirectory()) ?? FindRoot(AppContext.BaseDirectory);
    if (root == null)
    {
        Console.Error.WriteLine("Yeti.slnx not found above the working directory; pass --seed <path>.");
        return 2;
    }
    path = Path.Combine(root, Sdl3ShaderSeed.RepoPath);
}

var errors = new List<string>();
var seed = Sdl3ShaderSeed.Build(EnginePrograms.All(), EnginePrograms.Include, errors);
foreach (var e in errors) Console.Error.WriteLine("error: " + e);
if (errors.Count > 0) return 1;

if (!verify)
{
    File.WriteAllBytes(path, seed.ToBytes());
    Console.WriteLine($"Wrote {seed.Count} programs ({new FileInfo(path).Length:N0} bytes) to {path}.");
    return 0;
}

if (!File.Exists(path))
{
    Console.Error.WriteLine($"No seed at {path}: run tools/sdl3-shader-seed without --verify.");
    return 1;
}
var differences = Sdl3ShaderSeed.Compare(Sdl3ShaderSeed.FromBytes(File.ReadAllBytes(path)), seed);
if (differences.Count == 0)
{
    Console.WriteLine($"The seed is up to date ({seed.Count} programs).");
    return 0;
}
Console.Error.WriteLine($"The seed at {path} is stale; run tools/sdl3-shader-seed to update it:");
foreach (var d in differences) Console.Error.WriteLine("  " + d);
return 1;

static string? FindRoot(string start)
{
    for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "Yeti.slnx"))) return dir.FullName;
    return null;
}
