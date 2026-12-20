using System.Text;

namespace Yeti.Backend.Sdl3;

/// <summary>The shader language a compiled program is in: what <c>SDL_GetGPUShaderFormats</c> says the device takes.</summary>
internal enum Sdl3ShaderTarget
{
    /// <summary>SPIR-V for SDL's Vulkan driver (Windows, Linux).</summary>
    Spirv = 0,

    /// <summary>Metal Shading Language source for SDL's Metal driver (macOS, M21 MO1), translated from the SPIR-V by SPIRV-Cross.</summary>
    Msl = 1,
}

/// <summary>
/// One stage of a compiled program, ready for <c>SDL_CreateGPUShader</c>: SPIR-V (entry point <c>main</c>) or MSL
/// source (entry point <c>main0</c>, SPIRV-Cross's name for it), as the program's <see cref="Sdl3CompiledProgram.Target"/> says.
/// </summary>
/// <param name="Code">
/// The code SDL gets: for SPIR-V, the words as little-endian bytes with SDL's set and binding layout patched in; for MSL,
/// the UTF-8 source with SDL's Metal argument indices (sampler slot i at <c>[[texture(i)]]</c> and <c>[[sampler(i)]]</c>,
/// the uniform block at <c>[[buffer(0)]]</c>, vertex inputs through <c>[[stage_in]]</c>).
/// </param>
/// <param name="SamplerUnits">
/// Slot → logical texture unit: binding <c>i</c> of the stage's sampler set reads unit <c>SamplerUnits[i]</c>
/// (ascending; units several samplers share appear once). <c>num_samplers</c> is its length. At draw, bind the unit
/// table's entries for these units with <c>SDL_Bind{Vertex,Fragment}Samplers(0, ...)</c>.
/// </param>
/// <param name="UniformBytes">
/// How many bytes of the program's uniform block this stage reads (the end of its active range, rounded up to 16, at
/// most the block size): push that many from the start of the block to slot 0. 0 when the stage reads no uniforms
/// (<c>num_uniform_buffers</c> = 0).
/// </param>
/// <param name="EntryPoint">The entry point's name in <paramref name="Code"/>.</param>
internal sealed record Sdl3CompiledStage(byte[] Code, int[] SamplerUnits, int UniformBytes, string EntryPoint = Sdl3CompiledStage.SpirvEntryPoint)
{
    /// <summary>The entry point of SPIR-V stages.</summary>
    public const string SpirvEntryPoint = "main";

    /// <summary>The number of sampler slots (<c>num_samplers</c>).</summary>
    public int NumSamplers => SamplerUnits.Length;

    /// <summary>The number of uniform buffers (<c>num_uniform_buffers</c>): 1 if the stage reads the block, else 0.</summary>
    public int NumUniformBuffers => UniformBytes > 0 ? 1 : 0;
}

/// <summary>
/// A program compiled by <see cref="Sdl3ShaderCompiler"/>: both stages, and the reflection the device returns from
/// <c>CreateShader</c> (the block layout as SPIRV-Cross reports it, shared by both stages; samplers with their logical
/// units; vertex inputs with their locations), in the language <paramref name="Target"/> names. An MSL program has the
/// same slot tables, uniform byte counts and reflection as the SPIR-V it was translated from.
/// </summary>
internal sealed record Sdl3CompiledProgram(Sdl3CompiledStage Vertex, Sdl3CompiledStage Fragment, ShaderReflection Reflection,
    Sdl3ShaderTarget Target = Sdl3ShaderTarget.Spirv)
{
    private static ReadOnlySpan<byte> Magic => "YSPV"u8;

    /// <summary>The version of <see cref="Serialize"/>'s format (2: values validated on read, M20; 3: the target and entry points, M21).</summary>
    private const int FormatVersion = 3;

    /// <summary>The program as bytes (the cache's and the seed's value format).</summary>
    public byte[] Serialize()
    {
        using var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(Magic);
            w.Write(FormatVersion);
            w.Write((int)Target);
            WriteStage(w, Vertex);
            WriteStage(w, Fragment);
            var r = Reflection;
            w.Write(r.BlockSize);
            w.Write(r.Members.Count);
            foreach (var m in r.Members)
            {
                w.Write(m.Name);
                w.Write((int)m.Type);
                w.Write(m.ArrayLength);
                w.Write(m.Offset);
                w.Write(m.Stride);
            }
            w.Write(r.Textures.Count);
            foreach (var t in r.Textures)
            {
                w.Write(t.Name);
                w.Write(t.Count);
            }
            w.Write(r.Inputs.Count);
            foreach (var i in r.Inputs)
            {
                w.Write(i.Name);
                w.Write(i.Location);
            }
        }
        return stream.ToArray();
    }

    /// <summary>
    /// Reads <see cref="Serialize"/>'s bytes back, checking that every value is one the compiler could have written:
    /// SPIR-V with its magic number and header (or MSL text with its entry point), sampler units 0..15 ascending (at most
    /// <see cref="Sdl3ShaderCompiler.MaxSamplersPerStage"/>), and uniform byte counts that are multiples of 16 within the
    /// block and <see cref="Sdl3ShaderCompiler.MaxStageUniformBytes"/>. A damaged cache entry is then a miss, not a crash
    /// or a wrong binding later.
    /// </summary>
    /// <exception cref="InvalidDataException">The bytes aren't a program in this format, or a value is out of range.</exception>
    public static Sdl3CompiledProgram Deserialize(ReadOnlySpan<byte> bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes.ToArray(), writable: false);
            using var r = new BinaryReader(stream, Encoding.UTF8);
            if (!r.ReadBytes(4).AsSpan().SequenceEqual(Magic) || r.ReadInt32() != FormatVersion)
                throw new InvalidDataException("Not a compiled SDL3 program, or an older format.");
            var target = (Sdl3ShaderTarget)r.ReadInt32();
            if (target is not (Sdl3ShaderTarget.Spirv or Sdl3ShaderTarget.Msl)) throw new InvalidDataException($"An unknown shader target ({(int)target}).");
            var vertex = ReadStage(r);
            var fragment = ReadStage(r);
            var blockSize = r.ReadInt32();
            var members = new UniformMember[Count(r)];
            for (var i = 0; i < members.Length; i++)
                members[i] = new UniformMember(r.ReadString(), (UniformType)r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
            var samplers = new (string, int)[Count(r)];
            for (var i = 0; i < samplers.Length; i++) samplers[i] = (r.ReadString(), r.ReadInt32());
            var inputs = new VertexInput[Count(r)];
            for (var i = 0; i < inputs.Length; i++) inputs[i] = new VertexInput(r.ReadString(), r.ReadInt32());
            if (stream.Position != stream.Length) throw new InvalidDataException("Trailing bytes after a compiled SDL3 program.");
            if (blockSize < 0) throw new InvalidDataException($"A uniform block of {blockSize} bytes.");
            Validate(vertex, target, blockSize, "vertex");
            Validate(fragment, target, blockSize, "fragment");
            return new Sdl3CompiledProgram(vertex, fragment, ShaderReflection.FromLayout(members, blockSize, samplers, inputs), target);
        }
        catch (Exception e) when (e is EndOfStreamException or ArgumentException or IOException)
        {
            throw new InvalidDataException("A compiled SDL3 program is damaged: " + e.Message, e);
        }
    }

    /// <summary>Checks a read stage's values (see <see cref="Deserialize"/>).</summary>
    private static void Validate(Sdl3CompiledStage stage, Sdl3ShaderTarget target, int blockSize, string name)
    {
        var code = stage.Code;
        if (target == Sdl3ShaderTarget.Spirv)
        {
            if (code.Length < 20 || code.Length % 4 != 0 || BitConverter.ToUInt32(code, 0) != 0x07230203u)
                throw new InvalidDataException($"The {name} stage's SPIR-V has no SPIR-V header.");
            if (stage.EntryPoint != Sdl3CompiledStage.SpirvEntryPoint) throw new InvalidDataException($"The {name} stage's SPIR-V entry point is '{stage.EntryPoint}'.");
        }
        else if (stage.EntryPoint.Length == 0 || !Sdl3MslTranslator.LooksLikeMsl(code, stage.EntryPoint))
            throw new InvalidDataException($"The {name} stage isn't MSL with the entry point '{stage.EntryPoint}'.");
        var units = stage.SamplerUnits;
        if (units.Length > Sdl3ShaderCompiler.MaxSamplersPerStage)
            throw new InvalidDataException($"The {name} stage has {units.Length} sampler slots.");
        for (var i = 0; i < units.Length; i++)
            if (units[i] is < 0 or > 15 || (i > 0 && units[i] <= units[i - 1]))
                throw new InvalidDataException($"The {name} stage's sampler units aren't 0..15 ascending ({string.Join(", ", units)}).");
        var limit = Math.Min((blockSize + 15) & ~15, Sdl3ShaderCompiler.MaxStageUniformBytes);
        if (stage.UniformBytes < 0 || stage.UniformBytes % 16 != 0 || stage.UniformBytes > limit)
            throw new InvalidDataException($"The {name} stage pushes {stage.UniformBytes} uniform bytes (at most {limit}, in 16s).");
    }

    private static void WriteStage(BinaryWriter w, Sdl3CompiledStage stage)
    {
        w.Write(stage.Code.Length);
        w.Write(stage.Code);
        w.Write(stage.EntryPoint);
        w.Write(stage.SamplerUnits.Length);
        foreach (var unit in stage.SamplerUnits) w.Write(unit);
        w.Write(stage.UniformBytes);
    }

    private static Sdl3CompiledStage ReadStage(BinaryReader r)
    {
        var length = Count(r);
        var code = r.ReadBytes(length);
        if (code.Length != length) throw new InvalidDataException("Truncated shader code.");
        var entry = r.ReadString();
        var units = new int[Count(r)];
        for (var i = 0; i < units.Length; i++) units[i] = r.ReadInt32();
        return new Sdl3CompiledStage(code, units, r.ReadInt32(), entry);
    }

    private static int Count(BinaryReader r)
    {
        var n = r.ReadInt32();
        if (n < 0 || n > 64 << 20) throw new InvalidDataException($"A count of {n}.");
        return n;
    }
}
