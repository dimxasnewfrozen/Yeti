using System.Text;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// One stage of a compiled program, ready for <c>SDL_CreateGPUShader</c> (SPIR-V, entry point <c>main</c>).
/// </summary>
/// <param name="Spirv">The SPIR-V words as little-endian bytes, with SDL's set and binding layout patched in.</param>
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
internal sealed record Sdl3CompiledStage(byte[] Spirv, int[] SamplerUnits, int UniformBytes)
{
    /// <summary>The number of sampler slots (<c>num_samplers</c>).</summary>
    public int NumSamplers => SamplerUnits.Length;

    /// <summary>The number of uniform buffers (<c>num_uniform_buffers</c>): 1 if the stage reads the block, else 0.</summary>
    public int NumUniformBuffers => UniformBytes > 0 ? 1 : 0;
}

/// <summary>
/// A program compiled by <see cref="Sdl3ShaderCompiler"/>: both stages, and the reflection the device returns from
/// <c>CreateShader</c> (the block layout as SPIRV-Cross reports it, shared by both stages; samplers with their logical
/// units; vertex inputs with their locations).
/// </summary>
internal sealed record Sdl3CompiledProgram(Sdl3CompiledStage Vertex, Sdl3CompiledStage Fragment, ShaderReflection Reflection)
{
    private static ReadOnlySpan<byte> Magic => "YSPV"u8;

    /// <summary>The version of <see cref="Serialize"/>'s format (2: values validated on read, M20).</summary>
    private const int FormatVersion = 2;

    /// <summary>The program as bytes (the cache's and the seed's value format).</summary>
    public byte[] Serialize()
    {
        using var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(Magic);
            w.Write(FormatVersion);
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
    /// SPIR-V with its magic number and header, sampler units 0..15 ascending (at most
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
            Validate(vertex, blockSize, "vertex");
            Validate(fragment, blockSize, "fragment");
            return new Sdl3CompiledProgram(vertex, fragment, ShaderReflection.FromLayout(members, blockSize, samplers, inputs));
        }
        catch (Exception e) when (e is EndOfStreamException or ArgumentException or IOException)
        {
            throw new InvalidDataException("A compiled SDL3 program is damaged: " + e.Message, e);
        }
    }

    /// <summary>Checks a read stage's values (see <see cref="Deserialize"/>).</summary>
    private static void Validate(Sdl3CompiledStage stage, int blockSize, string name)
    {
        var spirv = stage.Spirv;
        if (spirv.Length < 20 || BitConverter.ToUInt32(spirv, 0) != 0x07230203u)
            throw new InvalidDataException($"The {name} stage's SPIR-V has no SPIR-V header.");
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
        w.Write(stage.Spirv.Length);
        w.Write(stage.Spirv);
        w.Write(stage.SamplerUnits.Length);
        foreach (var unit in stage.SamplerUnits) w.Write(unit);
        w.Write(stage.UniformBytes);
    }

    private static Sdl3CompiledStage ReadStage(BinaryReader r)
    {
        var length = Count(r);
        var spirv = r.ReadBytes(length);
        if (spirv.Length != length || length % 4 != 0) throw new InvalidDataException("Truncated SPIR-V.");
        var units = new int[Count(r)];
        for (var i = 0; i < units.Length; i++) units[i] = r.ReadInt32();
        return new Sdl3CompiledStage(spirv, units, r.ReadInt32());
    }

    private static int Count(BinaryReader r)
    {
        var n = r.ReadInt32();
        if (n < 0 || n > 64 << 20) throw new InvalidDataException($"A count of {n}.");
        return n;
    }
}
