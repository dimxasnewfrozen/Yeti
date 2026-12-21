// sdl3-shader-seed: writes or checks the SDL3 backend's shader seed (M20 S1, D-074; docs/design/sdl3-backend.md 3.3).
//
//   dotnet run --project tools/sdl3-shader-seed                 compile the engine's default programs and write
//                                                               src/Yeti.Backend.Sdl3/Shaders/engine.shaderseed, and
//                                                               the full tier's v2 programs (M23 A6) and the engine's
//                                                               v1 programs in the native conventions (A6b) into
//                                                               src/Yeti.Backend.Sdl3/Shaders/native.shaderseed
//   dotnet run --project tools/sdl3-shader-seed -- --verify     compile them and compare with the checked-in seeds:
//                                                               exit 1 and list the differences if one is stale
//   --seed <path>                                               another SDL3 seed file (default: the repo's)
//   --native-seed <path>                                        another native seed file (default: the repo's)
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
string? path = null, nativePath = null, msl = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--verify": verify = true; break;
        case "--seed" when i + 1 < args.Length: path = args[++i]; break;
        case "--native-seed" when i + 1 < args.Length: nativePath = args[++i]; break;
        case "--msl" when i + 1 < args.Length: msl = args[++i]; break;
        default:
            Console.Error.WriteLine($"Unknown argument '{args[i]}'. Usage: sdl3-shader-seed [--verify] [--seed <path>] [--native-seed <path>] | --msl <dir>");
            return 2;
    }
}

if (msl != null) return MslExport.Run(msl);

if (path == null || nativePath == null)
{
    var root = FindRoot(Directory.GetCurrentDirectory()) ?? FindRoot(AppContext.BaseDirectory);
    if (root == null)
    {
        Console.Error.WriteLine("Yeti.slnx not found above the working directory; pass --seed <path> and --native-seed <path>.");
        return 2;
    }
    path ??= Path.Combine(root, Sdl3ShaderSeed.RepoPath);
    nativePath ??= Path.Combine(root, Sdl3ShaderSeed.NativeRepoPath);
}

var errors = new List<string>();
var seed = Sdl3ShaderSeed.Build(EnginePrograms.All(), EnginePrograms.Include, errors);
// M23 A6: the full tier's programs (NativeShaderCompiler); A6b: and the engine's v1 programs in the native conventions.
var native = Sdl3ShaderSeed.BuildNative(EnginePrograms.Native(), errors, EnginePrograms.All(), EnginePrograms.Include);
foreach (var e in errors) Console.Error.WriteLine("error: " + e);
if (errors.Count > 0) return 1;

var code = 0;
foreach (var (what, file, built) in new[] { ("seed", path, seed), ("native seed", nativePath, native) })
{
    if (!verify)
    {
        File.WriteAllBytes(file, built.ToBytes());
        Console.WriteLine($"Wrote {built.Count} programs ({new FileInfo(file).Length:N0} bytes) to {file}.");
        continue;
    }
    if (!File.Exists(file))
    {
        Console.Error.WriteLine($"No {what} at {file}: run tools/sdl3-shader-seed without --verify.");
        code = 1;
        continue;
    }
    var differences = Sdl3ShaderSeed.Compare(Sdl3ShaderSeed.FromBytes(File.ReadAllBytes(file)), built);
    if (differences.Count == 0)
    {
        Console.WriteLine($"The {what} is up to date ({built.Count} programs).");
        continue;
    }
    Console.Error.WriteLine($"The {what} at {file} is stale; run tools/sdl3-shader-seed to update it:");
    foreach (var d in differences) Console.Error.WriteLine("  " + d);
    code = 1;
}
return code;

static string? FindRoot(string start)
{
    for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "Yeti.slnx"))) return dir.FullName;
    return null;
}
