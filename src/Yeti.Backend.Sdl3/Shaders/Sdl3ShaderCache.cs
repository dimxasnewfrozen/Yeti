using System.Security.Cryptography;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// The SDL3 shader cache (docs/design/sdl3-backend.md 3.3): compiled programs keyed by <see cref="Key"/>, looked up in
/// the <see cref="Seed"/> of the engine's default programs first, then in a per-user <see cref="Directory"/> (one file
/// per program). Any read error is a miss; write errors are ignored (the program was compiled anyway).
/// </summary>
internal sealed class Sdl3ShaderCache
{
    // An entry: the magic, the key, a SHA-256 of the value, the value (Sdl3CompiledProgram.Serialize).
    private static ReadOnlySpan<byte> Magic => "YSC2"u8;

    private const int HashBytes = 32;

    /// <summary>A cache over <paramref name="directory"/> (null: no disk cache) and <paramref name="seed"/> (null: none).</summary>
    public Sdl3ShaderCache(string? directory, Sdl3ShaderSeed? seed)
    {
        Directory = directory;
        Seed = seed;
    }

    /// <summary>A cache over <paramref name="directory"/> and the seed embedded in this assembly.</summary>
    public Sdl3ShaderCache(string? directory)
        : this(directory, Sdl3ShaderSeed.Embedded)
    {
    }

    /// <summary>The per-user directory, or null for none.</summary>
    public string? Directory { get; }

    /// <summary>The seed consulted first, or null.</summary>
    public Sdl3ShaderSeed? Seed { get; }

    /// <summary>
    /// The default per-user directory for an app: <c>&lt;local app data&gt;/Yeti/&lt;app&gt;/shader-cache</c> (the
    /// same place SDL_GetPrefPath picks on Windows; <c>~/.local/share</c> on Linux). A device setting may override it.
    /// </summary>
    public static string DefaultDirectory(string app)
    {
        var safe = string.Concat(app.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (safe.Length == 0) safe = "app";
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "Yeti", safe, "shader-cache");
    }

    /// <summary>
    /// The cache key of a program in <paramref name="target"/>'s language: SHA-256 (hex) over the target and its
    /// options, both preprocessed sources (so the defines), the compiler options, the Glslang.NET and SPIRV-Cross versions
    /// and <see cref="Sdl3ShaderCompiler.ShaderAbi"/>.
    /// </summary>
    public static string Key(in ShaderDesc desc, Sdl3ShaderTarget target = Sdl3ShaderTarget.Spirv) =>
        Convert.ToHexString(SHA256.HashData(Sdl3ShaderCompiler.KeyBytes(desc, target)));

    /// <summary>The cache key of a compute shader (M22): SHA-256 (hex) over its own prefix, the target, the source and the compiler.</summary>
    public static string ComputeKey(in ComputeShaderDesc desc, Sdl3ShaderTarget target = Sdl3ShaderTarget.Spirv) =>
        Convert.ToHexString(SHA256.HashData(Sdl3ShaderCompiler.ComputeKeyBytes(desc, target)));

    /// <summary>The program stored under <paramref name="key"/>, from the seed or the disk.</summary>
    public bool TryGet(string key, out Sdl3CompiledProgram program, out Sdl3ShaderOrigin origin)
    {
        if (Seed != null && Seed.TryGet(key, out program))
        {
            origin = Sdl3ShaderOrigin.Seed;
            return true;
        }
        origin = Sdl3ShaderOrigin.Disk;
        program = null!;
        try
        {
            if (!TryRead(key, out var value)) return false;
            program = Sdl3CompiledProgram.Deserialize(value);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>The compute shader stored under <paramref name="key"/> on disk (M22; the seed has none).</summary>
    public bool TryGetCompute(string key, out Sdl3CompiledCompute shader)
    {
        shader = null!;
        try
        {
            if (!TryRead(key, out var value)) return false;
            shader = Sdl3CompiledCompute.Deserialize(value);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>Stores a compute shader under <paramref name="key"/> on disk (atomically). False if it couldn't.</summary>
    public bool PutCompute(string key, Sdl3CompiledCompute shader) => Write(key, shader.Serialize());

    /// <summary>An entry's value bytes, checked against its key and hash; false on any read error or damage.</summary>
    private bool TryRead(string key, out byte[] value)
    {
        value = [];
        if (Directory == null) return false;
        try
        {
            var bytes = File.ReadAllBytes(PathOf(key));
            var keyBytes = Convert.FromHexString(key);
            var header = Magic.Length + keyBytes.Length + HashBytes;
            if (bytes.Length < header || !bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic)
                || !bytes.AsSpan(Magic.Length, keyBytes.Length).SequenceEqual(keyBytes))
                return false;
            var stored = bytes.AsSpan(header);
            if (!SHA256.HashData(stored).AsSpan().SequenceEqual(bytes.AsSpan(Magic.Length + keyBytes.Length, HashBytes)))
                return false; // damaged on disk: a miss, recompiled and rewritten
            value = stored.ToArray();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Stores <paramref name="program"/> under <paramref name="key"/> on disk (atomically). False if it couldn't.</summary>
    public bool Put(string key, Sdl3CompiledProgram program) => Write(key, program.Serialize());

    private bool Write(string key, byte[] value)
    {
        if (Directory == null) return false;
        var path = PathOf(key);
        var temp = path + "." + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            using (var file = File.Create(temp))
            {
                file.Write(Magic);
                file.Write(Convert.FromHexString(key));
                file.Write(SHA256.HashData(value));
                file.Write(value);
            }
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception e2) when (e2 is IOException or UnauthorizedAccessException)
            {
                // Best effort.
            }
            return false;
        }
    }

    /// <summary>Deletes the disk entry under <paramref name="key"/> (one SDL rejected); the seed is left alone. False if it couldn't.</summary>
    public bool Remove(string key)
    {
        if (Directory == null) return false;
        try
        {
            File.Delete(PathOf(key));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private string PathOf(string key) => Path.Combine(Directory!, key + ".spvprog");
}
