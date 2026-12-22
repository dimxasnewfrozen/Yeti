namespace Yeti.Graphics;

/// <summary>
/// The compile flags of a shader variant (docs/design/backend-abstraction.md 3.1 item 4): together with the source
/// asset and the frozen light-limit defines they are the compile key. The SDL3 and Vulkan caches store one SPIR-V blob
/// per key.
/// </summary>
[Flags]
internal enum ShaderVariant
{
    /// <summary>The shader as written: a screen shader, or a surface shader's lit program.</summary>
    None = 0,

    /// <summary><c>#define SHADOW_PASS 1</c>: a surface shader's own <c>.vert</c> with the depth-only fragment shader.</summary>
    Shadow = 1,

    /// <summary><c>#define YETI_SKINNING 1</c>: GPU skinning through <c>yetiDeform</c>.</summary>
    Skinned = 2,
}

/// <summary>
/// The compiled variants of one shader asset, keyed by <see cref="ShaderVariant"/>. A variant is compiled the first
/// time it is asked for; a failure is remembered (as null) so it isn't retried until the asset reloads.
/// </summary>
internal sealed class ShaderVariantCache
{
    private readonly Dictionary<ShaderVariant, GpuProgram?> _variants = [];

    /// <summary>The number of variants tried so far (compiled or failed).</summary>
    public int Count => _variants.Count;

    /// <summary>Whether <paramref name="key"/> was tried.</summary>
    public bool Tried(ShaderVariant key) => _variants.ContainsKey(key);

    /// <summary>The variant if it was tried and compiled.</summary>
    public bool TryGet(ShaderVariant key, out GpuProgram program)
    {
        if (_variants.TryGetValue(key, out var p) && p != null)
        {
            program = p;
            return true;
        }
        program = null!;
        return false;
    }

    /// <summary>The variant, compiling it with <paramref name="compile"/> the first time; null if it failed (then or before).</summary>
    public GpuProgram? GetOrCompile(ShaderVariant key, Func<GpuProgram?> compile)
    {
        if (!_variants.TryGetValue(key, out var program))
        {
            program = compile();
            _variants[key] = program;
        }
        return program;
    }

    /// <summary>Records a variant compiled elsewhere (or a failure, as null), replacing what was there.</summary>
    public void Set(ShaderVariant key, GpuProgram? program) => _variants[key] = program;

    /// <summary>Calls <paramref name="release"/> for every compiled variant and forgets them all (failures included).</summary>
    public void Clear(Action<GpuProgram> release)
    {
        foreach (var program in _variants.Values)
            if (program != null) release(program);
        _variants.Clear();
    }
}
