using System.Text;
using Yeti.Backend.Sdl3;

namespace Yeti.Tools.Sdl3ShaderSeed;

/// <summary>
/// <c>--msl &lt;dir&gt;</c> (M21 MO2): every engine program (<see cref="EnginePrograms.All"/>) and the SDL3 device's
/// clear programs, compiled and translated to MSL exactly as the Metal device does, with SDL's argument indices
/// checked (<see cref="Sdl3MslTranslator.CheckIndices"/>), written as <c>&lt;name&gt;.vert.metal</c> and
/// <c>&lt;name&gt;.frag.metal</c>. On macOS CI, Xcode's <c>metal</c> compiles each file. Exit 0, or 1 on any failure.
/// </summary>
internal static class MslExport
{
    public static int Run(string directory)
    {
        Directory.CreateDirectory(directory);
        var programs = Yeti.Backend.Sdl3.Sdl3ShaderSeed.ToMsl(EnginePrograms.All(), EnginePrograms.Include);
        var failed = 0;
        foreach (var (name, program, log) in programs)
        {
            if (program == null)
            {
                Console.Error.WriteLine($"error: {name}: {log}");
                failed++;
                continue;
            }
            var file = FileName(name);
            File.WriteAllBytes(Path.Combine(directory, file + ".vert.metal"), program.Vertex.Code);
            File.WriteAllBytes(Path.Combine(directory, file + ".frag.metal"), program.Fragment.Code);
            Console.WriteLine($"{name}: {file}.vert.metal ({program.Vertex.NumSamplers} samplers, {program.Vertex.UniformBytes} uniform bytes), "
                + $"{file}.frag.metal ({program.Fragment.NumSamplers} samplers, {program.Fragment.UniformBytes} uniform bytes)");
        }
        Console.WriteLine($"Translated {programs.Count - failed} of {programs.Count} programs to MSL in {Path.GetFullPath(directory)}.");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>A file name for a program name: letters and digits kept, anything else '_'.</summary>
    public static string FileName(string name)
    {
        var b = new StringBuilder(name.Length);
        foreach (var c in name) b.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        return b.ToString().Trim('_');
    }
}
