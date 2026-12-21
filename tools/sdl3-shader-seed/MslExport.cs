using System.Text;
using Yeti.Backend.Sdl3;

namespace Yeti.Tools.Sdl3ShaderSeed;

/// <summary>
/// <c>--msl &lt;dir&gt;</c> (M21 MO2): every engine program (<see cref="EnginePrograms.All"/>) and the SDL3 device's
/// clear programs, compiled and translated to MSL exactly as the Metal device does, with SDL's argument indices
/// checked (<see cref="Sdl3MslTranslator.CheckIndices(Sdl3CompiledProgram)"/>), written as <c>&lt;name&gt;.vert.metal</c> and
/// <c>&lt;name&gt;.frag.metal</c>; M22: the device self-test's compute shaders and the engine's kernels (S6) as <c>&lt;name&gt;.comp.metal</c>. On macOS
/// CI, Xcode's <c>metal</c> compiles each file. Exit 0, or 1 on any failure.
/// </summary>
internal static class MslExport
{
    public static int Run(string directory)
    {
        Directory.CreateDirectory(directory);
        var programs = Yeti.Backend.Sdl3.Sdl3ShaderSeed.ToMsl(EnginePrograms.All(), EnginePrograms.Include);
        programs.Add(Yeti.Backend.Sdl3.Sdl3ShaderSeed.StorageToMsl()); // M22: storage read in a fragment stage
        var v2 = Yeti.Backend.Sdl3.Sdl3ShaderSeed.V2ToMsl(); // M23 A5: contract v2's portable yeti.glsl
        programs.AddRange(v2.Programs);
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
        var computes = Yeti.Backend.Sdl3.Sdl3ShaderSeed.ComputeToMsl(EnginePrograms.Kernels(), EnginePrograms.Include);
        computes.AddRange(v2.Kernels);
        foreach (var (name, shader, log) in computes)
        {
            if (shader == null)
            {
                Console.Error.WriteLine($"error: {name}: {log}");
                failed++;
                continue;
            }
            var file = FileName(name);
            File.WriteAllBytes(Path.Combine(directory, file + ".comp.metal"), shader.Code);
            Console.WriteLine($"{name}: {file}.comp.metal ({shader.SamplerUnits.Length} samplers, {shader.ReadWriteBuffers.Length + shader.ReadWriteTextures.Length} writes)");
        }
        Console.WriteLine($"Translated {programs.Count + computes.Count - failed} of {programs.Count + computes.Count} programs to MSL in {Path.GetFullPath(directory)}.");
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
