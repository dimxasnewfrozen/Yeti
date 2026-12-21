namespace Yeti.Backend.Vulkan;

/// <summary>
/// Fragment outputs a pass has no attachment for (M23 A7b, D-077). The engine's programs write the G-buffer-lite outputs
/// (motion at location 1, surface at 2: <c>YETI_GBUFFER</c> in the v2 twins, the defaults <c>ShaderPreprocessor</c>
/// injects into v1 programs) in every pass, and passes without the G-buffer have one colour attachment. Vulkan discards
/// such writes, but the validation layers warn about each draw (<c>Inside the fragment shader, it writes to output
/// Location 1 but there is no VkRenderingInfo::pColorAttachments[1]</c>). The native device therefore builds, per program
/// and colour count, a fragment module whose outputs at or past that count are <c>Private</c> variables: the same code
/// with the writes landing nowhere, so what is drawn is unchanged. SDL3 is not affected (it never sees this).
/// </summary>
internal static class FragmentOutputs
{
    private const int OpEntryPoint = 15, OpTypePointer = 32, OpVariable = 59, OpDecorate = 71, OpAccessChain = 65, OpInBoundsAccessChain = 66,
        OpPtrAccessChain = 67;
    private const uint Location = 30, StorageOutput = 3, StoragePrivate = 6;

    /// <summary>The number of colour locations <paramref name="words"/> writes (the highest <c>Location</c> of an output, plus one); 0 for none.</summary>
    public static int Count(ReadOnlySpan<uint> words)
    {
        var (outputs, locations) = Scan(words);
        var count = 0;
        foreach (var id in outputs)
            if (locations.TryGetValue(id, out var location)) count = Math.Max(count, (int)location + 1);
        return count;
    }

    /// <summary>
    /// <paramref name="words"/> with every output at location <paramref name="colorCount"/> or above made a <c>Private</c>
    /// variable (its decorations dropped; out of the entry point's interface before SPIR-V 1.4, which lists only inputs
    /// and outputs there), or null when there is none or one is written through an access chain (left as it is).
    /// </summary>
    public static uint[]? Prune(ReadOnlySpan<uint> words, int colorCount)
    {
        if (words.Length < 5) return null;
        var (outputs, locations) = Scan(words);
        var pruned = new HashSet<uint>();
        foreach (var id in outputs)
            if (locations.TryGetValue(id, out var location) && location >= colorCount) pruned.Add(id);
        if (pruned.Count == 0) return null;

        // Pointer types: each pruned variable's Output pointer, and a Private pointer to the same type (existing or new).
        var pointers = new Dictionary<uint, (uint Storage, uint Type, int At)>();
        var variablePointer = new Dictionary<uint, uint>();
        for (var i = 5; i < words.Length;)
        {
            var count = (int)(words[i] >> 16);
            if (count == 0 || i + count > words.Length) return null;
            var op = (int)(words[i] & 0xFFFF);
            if (op == OpTypePointer && count > 3) pointers[words[i + 1]] = (words[i + 2], words[i + 3], i);
            else if (op == OpVariable && count > 3 && pruned.Contains(words[i + 2])) variablePointer[words[i + 2]] = words[i + 1];
            else if (op is OpAccessChain or OpInBoundsAccessChain or OpPtrAccessChain && count > 3 && pruned.Contains(words[i + 3])) return null;
            i += count;
        }
        var bound = words[3];
        var privateOf = new Dictionary<uint, uint>();     // pointee type -> Private pointer type
        foreach (var (id, (storage, type, _)) in pointers)
            if (storage == StoragePrivate) privateOf.TryAdd(type, id);
        var inserts = new Dictionary<int, List<uint>>();   // after the Output pointer at this word: a new Private pointer
        var retype = new Dictionary<uint, uint>();        // pruned variable -> its Private pointer type
        foreach (var (variable, pointer) in variablePointer)
        {
            var (_, type, at) = pointers[pointer];
            if (!privateOf.TryGetValue(type, out var privatePointer))
            {
                privatePointer = bound++;
                privateOf[type] = privatePointer;
                if (!inserts.TryGetValue(at, out var list)) inserts[at] = list = [];
                list.AddRange([(4u << 16) | OpTypePointer, privatePointer, StoragePrivate, type]);
            }
            retype[variable] = privatePointer;
        }

        var keepInInterface = words[1] >= 0x00010400;
        var output = new List<uint>(words.Length + 8);
        for (var k = 0; k < 5; k++) output.Add(words[k]);
        for (var i = 5; i < words.Length;)
        {
            var count = (int)(words[i] >> 16);
            var op = (int)(words[i] & 0xFFFF);
            var w = words.Slice(i, count);
            if (op == OpDecorate && pruned.Contains(w[1]))
            {
                // Location, Index, Component...: none belongs on a Private variable.
            }
            else if (op == OpVariable && retype.TryGetValue(w[2], out var privatePointer))
            {
                output.Add(w[0]);
                output.Add(privatePointer);
                output.Add(w[2]);
                output.Add(StoragePrivate);
                for (var k = 4; k < count; k++) output.Add(w[k]);
            }
            else if (op == OpEntryPoint && !keepInInterface)
            {
                var start = output.Count;
                output.Add(0);
                var interfaceAt = 3 + LiteralWords(w[3..]);
                for (var k = 1; k < count; k++)
                    if (k < interfaceAt || !pruned.Contains(w[k])) output.Add(w[k]);
                output[start] = ((uint)(output.Count - start) << 16) | OpEntryPoint;
            }
            else
                for (var k = 0; k < count; k++) output.Add(w[k]);
            if (inserts.TryGetValue(i, out var extra)) output.AddRange(extra);
            i += count;
        }
        output[3] = bound;
        return [.. output];
    }

    /// <summary>The ids of the module's <c>Output</c> variables and the <c>Location</c> decorations.</summary>
    private static (List<uint> Outputs, Dictionary<uint, uint> Locations) Scan(ReadOnlySpan<uint> words)
    {
        var outputs = new List<uint>();
        var locations = new Dictionary<uint, uint>();
        for (var i = 5; i < words.Length;)
        {
            var count = (int)(words[i] >> 16);
            if (count == 0 || i + count > words.Length) break;
            var op = (int)(words[i] & 0xFFFF);
            if (op == OpDecorate && count > 3 && words[i + 2] == Location) locations[words[i + 1]] = words[i + 3];
            else if (op == OpVariable && count > 3 && words[i + 3] == StorageOutput) outputs.Add(words[i + 2]);
            i += count;
        }
        return (outputs, locations);
    }

    /// <summary>How many words a null-terminated literal string at the start of <paramref name="words"/> takes.</summary>
    private static int LiteralWords(ReadOnlySpan<uint> words)
    {
        for (var k = 0; k < words.Length; k++)
            if ((words[k] >> 24) == 0) return k + 1;
        return words.Length;
    }
}
