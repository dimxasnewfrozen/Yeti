using System.Text;

namespace Yeti.Backend.Sdl3;

/// <summary>The shader language a compiled program is in: what <c>SDL_GetGPUShaderFormats</c> says the device takes.</summary>
internal enum Sdl3ShaderTarget
{
    /// <summary>SPIR-V for SDL's Vulkan driver (Windows, Linux).</summary>
    Spirv = 0,

    /// <summary>Metal Shading Language source for SDL's Metal driver (macOS, M21 MO1), translated from the SPIR-V by SPIRV-Cross.</summary>
    Msl = 1,

    /// <summary>
    /// M23 A5 (D-077): SPIR-V 1.6 for the native Vulkan device's full tier (<see cref="NativeShaderCompiler"/>): contract
    /// v2's fixed layout (the heap at set 0, the frame constants at set 1, push constants), nothing patched, no slot tables.
    /// </summary>
    Vulkan = 2,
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
/// <param name="StorageTextures">
/// M22: storage texture index → logical storage slot (ascending), read-only: bind the slot table's textures for these
/// slots with <c>SDL_Bind{Vertex,Fragment}StorageTextures(0, ...)</c>. <c>num_storage_textures</c> is its length.
/// </param>
/// <param name="StorageBuffers">M22: storage buffer index → logical slot (ascending), read-only, as <paramref name="StorageTextures"/>.</param>
internal sealed record Sdl3CompiledStage(byte[] Code, int[] SamplerUnits, int UniformBytes, string EntryPoint = Sdl3CompiledStage.SpirvEntryPoint,
    int[]? StorageTextures = null, int[]? StorageBuffers = null)
{
    /// <summary>Storage texture index → logical slot (never null).</summary>
    public int[] StorageTextureSlots => StorageTextures ?? [];

    /// <summary>Storage buffer index → logical slot (never null).</summary>
    public int[] StorageBufferSlots => StorageBuffers ?? [];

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

    /// <summary>
    /// The version of <see cref="Serialize"/>'s format (2: values validated on read, M20; 3: the target and entry points,
    /// M21; 4: storage slots and the workgroup size, M22).
    /// </summary>
    internal const int FormatVersion = 4;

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
            WriteReflection(w, Reflection);
        }
        return stream.ToArray();
    }

    /// <summary>Writes a reflection (shared with <see cref="Sdl3CompiledCompute"/>).</summary>
    internal static void WriteReflection(BinaryWriter w, ShaderReflection r)
    {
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
        w.Write(r.Storage.Count);
        foreach (var s in r.Storage)
        {
            w.Write(s.Name);
            w.Write(s.Slot);
            w.Write(s.Texture);
            w.Write(s.Writable);
        }
        w.Write(r.WorkgroupSize.X);
        w.Write(r.WorkgroupSize.Y);
        w.Write(r.WorkgroupSize.Z);
    }

    /// <summary>Reads <see cref="WriteReflection"/>'s bytes (<see cref="ShaderReflection.FromLayout"/> checks them).</summary>
    internal static ShaderReflection ReadReflection(BinaryReader r)
    {
        var blockSize = r.ReadInt32();
        if (blockSize < 0) throw new InvalidDataException($"A uniform block of {blockSize} bytes.");
        var members = new UniformMember[Count(r)];
        for (var i = 0; i < members.Length; i++)
            members[i] = new UniformMember(r.ReadString(), (UniformType)r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
        var samplers = new (string, int)[Count(r)];
        for (var i = 0; i < samplers.Length; i++) samplers[i] = (r.ReadString(), r.ReadInt32());
        var inputs = new VertexInput[Count(r)];
        for (var i = 0; i < inputs.Length; i++) inputs[i] = new VertexInput(r.ReadString(), r.ReadInt32());
        var storage = new StorageSlot[Count(r)];
        for (var i = 0; i < storage.Length; i++) storage[i] = new StorageSlot(r.ReadString(), r.ReadInt32(), r.ReadBoolean(), r.ReadBoolean());
        var size = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
        if (size.Item1 < 0 || size.Item2 < 0 || size.Item3 < 0) throw new InvalidDataException($"A workgroup size of {size}.");
        return ShaderReflection.FromLayout(members, blockSize, samplers, inputs, storage, size);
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
            if (target is not (Sdl3ShaderTarget.Spirv or Sdl3ShaderTarget.Msl or Sdl3ShaderTarget.Vulkan)) throw new InvalidDataException($"An unknown shader target ({(int)target}).");
            var vertex = ReadStage(r);
            var fragment = ReadStage(r);
            var reflection = ReadReflection(r);
            if (stream.Position != stream.Length) throw new InvalidDataException("Trailing bytes after a compiled SDL3 program.");
            Validate(vertex, target, reflection.BlockSize, "vertex");
            Validate(fragment, target, reflection.BlockSize, "fragment");
            return new Sdl3CompiledProgram(vertex, fragment, reflection, target);
        }
        catch (Exception e) when (e is EndOfStreamException or ArgumentException or IOException)
        {
            throw new InvalidDataException("A compiled SDL3 program is damaged: " + e.Message, e);
        }
    }

    /// <summary>Checks a read stage's values (see <see cref="Deserialize"/>).</summary>
    private static void Validate(Sdl3CompiledStage stage, Sdl3ShaderTarget target, int blockSize, string name)
    {
        ValidateCode(stage.Code, stage.EntryPoint, target, name);
        ValidateUnits(stage.SamplerUnits, name);
        ValidateSlots(stage.StorageTextureSlots, name + " storage texture");
        ValidateSlots(stage.StorageBufferSlots, name + " storage buffer");
        ValidateUniformBytes(stage.UniformBytes, blockSize, name);
    }

    /// <summary>The code is SPIR-V with its header and entry point <c>main</c>, or MSL with its entry point.</summary>
    internal static void ValidateCode(byte[] code, string entryPoint, Sdl3ShaderTarget target, string name)
    {
        if (target is Sdl3ShaderTarget.Spirv or Sdl3ShaderTarget.Vulkan)
        {
            if (code.Length < 20 || code.Length % 4 != 0 || BitConverter.ToUInt32(code, 0) != 0x07230203u)
                throw new InvalidDataException($"The {name} stage's SPIR-V has no SPIR-V header.");
            if (entryPoint != Sdl3CompiledStage.SpirvEntryPoint) throw new InvalidDataException($"The {name} stage's SPIR-V entry point is '{entryPoint}'.");
        }
        else if (entryPoint.Length == 0 || !Sdl3MslTranslator.LooksLikeMsl(code, entryPoint))
            throw new InvalidDataException($"The {name} stage isn't MSL with the entry point '{entryPoint}'.");
    }

    /// <summary>Sampler units are 0..15, ascending, at most <see cref="Sdl3ShaderCompiler.MaxSamplersPerStage"/>.</summary>
    internal static void ValidateUnits(int[] units, string name)
    {
        if (units.Length > Sdl3ShaderCompiler.MaxSamplersPerStage)
            throw new InvalidDataException($"The {name} stage has {units.Length} sampler slots.");
        for (var i = 0; i < units.Length; i++)
            if (units[i] is < 0 or > 15 || (i > 0 && units[i] <= units[i - 1]))
                throw new InvalidDataException($"The {name} stage's sampler units aren't 0..15 ascending ({string.Join(", ", units)}).");
    }

    /// <summary>Storage slots are 0..<see cref="StorageSlots.Count"/>-1, ascending, at most <see cref="StorageSlots.PerStage"/>.</summary>
    internal static void ValidateSlots(int[] slots, string name)
    {
        if (slots.Length > StorageSlots.PerStage) throw new InvalidDataException($"The {name} slots number {slots.Length}.");
        for (var i = 0; i < slots.Length; i++)
            if ((uint)slots[i] >= StorageSlots.Count || (i > 0 && slots[i] <= slots[i - 1]))
                throw new InvalidDataException($"The {name} slots aren't 0..{StorageSlots.Count - 1} ascending ({string.Join(", ", slots)}).");
    }

    /// <summary>A uniform byte count is a multiple of 16 within the block and the 4 KB SDL binds.</summary>
    internal static void ValidateUniformBytes(int bytes, int blockSize, string name)
    {
        var limit = Math.Min((blockSize + 15) & ~15, Sdl3ShaderCompiler.MaxStageUniformBytes);
        if (bytes < 0 || bytes % 16 != 0 || bytes > limit)
            throw new InvalidDataException($"The {name} stage pushes {bytes} uniform bytes (at most {limit}, in 16s).");
    }

    private static void WriteStage(BinaryWriter w, Sdl3CompiledStage stage)
    {
        w.Write(stage.Code.Length);
        w.Write(stage.Code);
        w.Write(stage.EntryPoint);
        WriteInts(w, stage.SamplerUnits);
        w.Write(stage.UniformBytes);
        WriteInts(w, stage.StorageTextureSlots);
        WriteInts(w, stage.StorageBufferSlots);
    }

    internal static void WriteInts(BinaryWriter w, int[] values)
    {
        w.Write(values.Length);
        foreach (var v in values) w.Write(v);
    }

    internal static int[] ReadInts(BinaryReader r)
    {
        var values = new int[Count(r)];
        for (var i = 0; i < values.Length; i++) values[i] = r.ReadInt32();
        return values;
    }

    private static Sdl3CompiledStage ReadStage(BinaryReader r)
    {
        var length = Count(r);
        var code = r.ReadBytes(length);
        if (code.Length != length) throw new InvalidDataException("Truncated shader code.");
        var entry = r.ReadString();
        var units = ReadInts(r);
        var uniformBytes = r.ReadInt32();
        var textures = ReadInts(r);
        var buffers = ReadInts(r);
        return new Sdl3CompiledStage(code, units, uniformBytes, entry, textures, buffers);
    }

    internal static byte[] ReadCode(BinaryReader r)
    {
        var length = Count(r);
        var code = r.ReadBytes(length);
        if (code.Length != length) throw new InvalidDataException("Truncated shader code.");
        return code;
    }

    internal static int Count(BinaryReader r)
    {
        var n = r.ReadInt32();
        if (n < 0 || n > 64 << 20) throw new InvalidDataException($"A count of {n}.");
        return n;
    }
}

/// <summary>
/// A compute shader compiled by <see cref="Sdl3ShaderCompiler.CompileCompute"/> (M22, D-076), ready for
/// <c>SDL_CreateGPUComputePipeline</c>: the code in SDL's compute layout (SPIR-V: set 0 samplers, then read-only storage
/// textures, then read-only storage buffers; set 1 read-write storage textures, then read-write storage buffers; set 2 the
/// uniform block. MSL: the same order in <c>[[texture]]</c> and <c>[[buffer]]</c>, uniforms first), each table's index
/// → logical unit or slot (ascending), and the reflection.
/// </summary>
/// <param name="Code">SPIR-V words as bytes, or MSL source.</param>
/// <param name="EntryPoint">The entry point (<c>main</c>, or <c>main0</c> in MSL).</param>
/// <param name="SamplerUnits">Sampler index → logical texture unit.</param>
/// <param name="ReadOnlyTextures">Read-only storage texture index → logical slot (<see cref="ICommandList.BindStorage"/>).</param>
/// <param name="ReadOnlyBuffers">Read-only storage buffer index → logical slot.</param>
/// <param name="ReadWriteTextures">Read-write storage texture index → logical slot (the compute pass's writes).</param>
/// <param name="ReadWriteBuffers">Read-write storage buffer index → logical slot.</param>
/// <param name="UniformBytes">Bytes of the block it reads (rounded up to 16); 0 = no uniform buffer.</param>
/// <param name="Reflection">Uniforms, samplers, storage and the workgroup size.</param>
/// <param name="Target">SPIR-V or MSL.</param>
internal sealed record Sdl3CompiledCompute(byte[] Code, string EntryPoint, int[] SamplerUnits, int[] ReadOnlyTextures, int[] ReadOnlyBuffers,
    int[] ReadWriteTextures, int[] ReadWriteBuffers, int UniformBytes, ShaderReflection Reflection, Sdl3ShaderTarget Target = Sdl3ShaderTarget.Spirv)
{
    private static ReadOnlySpan<byte> Magic => "YSCP"u8;

    /// <summary>The number of uniform buffers: 1 if it reads the block, else 0.</summary>
    public int NumUniformBuffers => UniformBytes > 0 ? 1 : 0;

    /// <summary>The compute shader as bytes (the disk cache's value format).</summary>
    public byte[] Serialize()
    {
        using var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(Magic);
            w.Write(Sdl3CompiledProgram.FormatVersion);
            w.Write((int)Target);
            w.Write(Code.Length);
            w.Write(Code);
            w.Write(EntryPoint);
            foreach (var table in (ReadOnlySpan<int[]>)[SamplerUnits, ReadOnlyTextures, ReadOnlyBuffers, ReadWriteTextures, ReadWriteBuffers])
                Sdl3CompiledProgram.WriteInts(w, table);
            w.Write(UniformBytes);
            Sdl3CompiledProgram.WriteReflection(w, Reflection);
        }
        return stream.ToArray();
    }

    /// <summary>Reads <see cref="Serialize"/>'s bytes back, checking every value as <see cref="Sdl3CompiledProgram.Deserialize"/> does.</summary>
    /// <exception cref="InvalidDataException">The bytes aren't a compute shader in this format, or a value is out of range.</exception>
    public static Sdl3CompiledCompute Deserialize(ReadOnlySpan<byte> bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes.ToArray(), writable: false);
            using var r = new BinaryReader(stream, Encoding.UTF8);
            if (!r.ReadBytes(4).AsSpan().SequenceEqual(Magic) || r.ReadInt32() != Sdl3CompiledProgram.FormatVersion)
                throw new InvalidDataException("Not a compiled SDL3 compute shader, or an older format.");
            var target = (Sdl3ShaderTarget)r.ReadInt32();
            if (target is not (Sdl3ShaderTarget.Spirv or Sdl3ShaderTarget.Msl or Sdl3ShaderTarget.Vulkan)) throw new InvalidDataException($"An unknown shader target ({(int)target}).");
            var code = Sdl3CompiledProgram.ReadCode(r);
            var entry = r.ReadString();
            var units = Sdl3CompiledProgram.ReadInts(r);
            var roTextures = Sdl3CompiledProgram.ReadInts(r);
            var roBuffers = Sdl3CompiledProgram.ReadInts(r);
            var rwTextures = Sdl3CompiledProgram.ReadInts(r);
            var rwBuffers = Sdl3CompiledProgram.ReadInts(r);
            var uniformBytes = r.ReadInt32();
            var reflection = Sdl3CompiledProgram.ReadReflection(r);
            if (stream.Position != stream.Length) throw new InvalidDataException("Trailing bytes after a compiled SDL3 compute shader.");
            Sdl3CompiledProgram.ValidateCode(code, entry, target, "compute");
            Sdl3CompiledProgram.ValidateUnits(units, "compute");
            Sdl3CompiledProgram.ValidateSlots(roTextures, "compute read-only storage texture");
            Sdl3CompiledProgram.ValidateSlots(roBuffers, "compute read-only storage buffer");
            Sdl3CompiledProgram.ValidateSlots(rwTextures, "compute read-write storage texture");
            Sdl3CompiledProgram.ValidateSlots(rwBuffers, "compute read-write storage buffer");
            Sdl3CompiledProgram.ValidateUniformBytes(uniformBytes, reflection.BlockSize, "compute");
            var (x, y, z) = reflection.WorkgroupSize;
            if (x < 1 || y < 1 || z < 1) throw new InvalidDataException($"A compute shader with workgroup size {x}×{y}×{z}.");
            return new Sdl3CompiledCompute(code, entry, units, roTextures, roBuffers, rwTextures, rwBuffers, uniformBytes, reflection, target);
        }
        catch (Exception e) when (e is EndOfStreamException or ArgumentException or IOException)
        {
            throw new InvalidDataException("A compiled SDL3 compute shader is damaged: " + e.Message, e);
        }
    }
}
