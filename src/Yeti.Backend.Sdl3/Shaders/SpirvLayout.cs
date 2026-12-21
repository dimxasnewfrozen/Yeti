using System.Text;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// The rule that explicit layout decorations (<c>ArrayStride</c>, <c>MatrixStride</c>, member <c>Offset</c>) belong
/// only to types in interface storage (M23 A7b, D-077; <c>VUID-StandaloneSpirv-None-10684</c>, which the validation
/// layers' spirv-val checks at <c>vkCreateShaderModule</c>): Function and Private variables from SPIR-V 1.4, Workgroup
/// variables in any version (without <c>WorkgroupMemoryExplicitLayoutKHR</c>).
/// <para>
/// The glslang Yeti ships reuses an array type it already made for a block member (with its <c>ArrayStride</c>) for any
/// later array of the same element type and length, so a local array (<c>const vec3 tints[4]</c>, terrain's
/// <c>float w[8]</c>) can end up with a block's layout whenever a uniform or storage block has an array of that shape
/// (the lighting block's <c>vec3 dirColor[MAX_DIRECTIONAL]</c>, at whatever light limits the game sets), and the same
/// for shared memory (<c>shared uint sums[256]</c> next to a storage block's <c>uint[256]</c>).
/// <see cref="Fix(uint[])"/> repairs that in the module: such a <c>Function</c> variable gets an undecorated copy of its type,
/// and its whole-value loads and stores convert with <c>OpCopyLogical</c> (SPIR-V 1.4), so nothing else changes.
/// <see cref="Find"/> reports what is left, for tests.
/// </para>
/// </summary>
internal static class SpirvLayout
{
    private const int OpCapability = 17, OpSource = 3, OpName = 5, OpMemberName = 6, OpString = 7, OpLine = 8, OpExtInst = 12, OpEntryPoint = 15, OpExecutionMode = 16, OpConstant = 43, OpSpecConstant = 50,
        OpVectorShuffle = 79, OpCompositeExtract = 81, OpCompositeInsert = 82, OpSwitch = 251, OpTypeArray = 28, OpTypeRuntimeArray = 29, OpTypeStruct = 30, OpTypePointer = 32, OpConstantComposite = 44,
        OpConstantNull = 46, OpFunction = 54, OpVariable = 59, OpLoad = 61, OpStore = 62, OpAccessChain = 65, OpInBoundsAccessChain = 66, OpDecorate = 71,
        OpMemberDecorate = 72, OpCopyLogical = 400;
    private const uint ArrayStride = 6, MatrixStride = 7, Offset = 35;
    private const uint StorageFunction = 7, StoragePrivate = 6, StorageWorkgroup = 4;
    private const uint WorkgroupMemoryExplicitLayout = 4428; // the capability that allows laid-out Workgroup variables
    private const uint Spirv14 = 0x00010400;

    /// <summary>What a module declares, as far as the layout rule needs it.</summary>
    private sealed class Module
    {
        public readonly HashSet<uint> LaidOut = [];
        public readonly Dictionary<uint, int> Definitions = []; // type, constant and variable ids: their instruction's word offset
        public readonly Dictionary<uint, uint> Pointees = [];
        public readonly Dictionary<uint, string> Names = [];
        public readonly List<(uint Id, uint Pointer, int At)> Locals = [];
        public readonly List<(int At, int Count)> Instructions = [];
        public int FirstFunction = -1;
        public bool ExplicitWorkgroup;
        public bool Truncated; // an instruction runs past the end (or has no length): the module isn't rewritten
        public uint Version;

        public Module(ReadOnlySpan<uint> words)
        {
            Version = words[1];
            for (var i = 5; i < words.Length;)
            {
                var count = (int)(words[i] >> 16);
                var op = (int)(words[i] & 0xFFFF);
                if (count == 0 || i + count > words.Length)
                {
                    Truncated = true;
                    break;
                }
                Instructions.Add((i, count));
                var w = words.Slice(i, count);
                switch (op)
                {
                    case OpName when count > 2:
                        Names[w[1]] = Literal(w[2..]);
                        break;
                    case OpDecorate when count > 2 && (w[2] == ArrayStride || w[2] == MatrixStride):
                    case OpMemberDecorate when count > 3 && (w[3] == Offset || w[3] == MatrixStride):
                        LaidOut.Add(w[1]);
                        break;
                    case OpTypeArray or OpTypeRuntimeArray or OpTypeStruct when count > 1:
                        Definitions[w[1]] = i;
                        break;
                    case OpTypePointer when count > 3:
                        Pointees[w[1]] = w[3];
                        break;
                    case OpConstantComposite or OpConstantNull when count > 2:
                        Definitions[w[2]] = i;
                        break;
                    case OpFunction when FirstFunction < 0:
                        FirstFunction = i;
                        break;
                    case OpVariable when count > 3 && (w[3] == StorageFunction || w[3] == StoragePrivate || w[3] == StorageWorkgroup):
                        Locals.Add((w[2], w[1], i));
                        break;
                    case OpCapability when count > 1 && w[1] == WorkgroupMemoryExplicitLayout:
                        ExplicitWorkgroup = true;
                        break;
                }
                i += count;
            }
        }

        /// <summary>
        /// Whether the rule covers a variable in <paramref name="storage"/>: Function and Private from SPIR-V 1.4 (the
        /// validation layers accept them laid out before), Workgroup unless the module declares
        /// <c>WorkgroupMemoryExplicitLayoutKHR</c>.
        /// </summary>
        public bool Covers(uint storage) => storage == StorageWorkgroup ? !ExplicitWorkgroup : Version >= Spirv14;

        /// <summary>Whether <paramref name="type"/> carries an explicit layout, itself or inside.</summary>
        public bool HasLayout(ReadOnlySpan<uint> words, uint type, int depth = 0)
        {
            if (depth > 16) return false;
            if (LaidOut.Contains(type)) return true;
            if (!Definitions.TryGetValue(type, out var at)) return false;
            var op = (int)(words[at] & 0xFFFF);
            var count = (int)(words[at] >> 16);
            if (op is OpTypeArray or OpTypeRuntimeArray) return HasLayout(words, words[at + 2], depth + 1);
            if (op == OpTypeStruct)
                for (var k = 2; k < count; k++)
                    if (HasLayout(words, words[at + k], depth + 1)) return true;
            return false;
        }
    }

    /// <summary>What breaks the rule in <paramref name="words"/> (one line per variable), or null when nothing does.</summary>
    public static string? Find(ReadOnlySpan<uint> words)
    {
        if (words.Length < 5) return null;
        var module = new Module(words);
        StringBuilder? found = null;
        foreach (var (id, pointer, at) in module.Locals)
        {
            if (!module.Covers(words[at + 3]) || !module.Pointees.TryGetValue(pointer, out var type) || !module.HasLayout(words, type)) continue;
            found ??= new StringBuilder();
            found.Append(words[at + 3] == StorageWorkgroup ? "a Workgroup" : words[at + 3] == StoragePrivate ? "a Private" : "a Function").Append(" variable '").Append(module.Names.GetValueOrDefault(id, "%" + id)).Append("' has a type with an explicit layout (%")
                .Append(type).AppendLine("): VUID-StandaloneSpirv-None-10684");
        }
        return found?.ToString().TrimEnd();
    }

    /// <summary>
    /// <paramref name="words"/> with every variable the rule covers (see <see cref="Find"/>) whose type carries an explicit
    /// layout moved to an undecorated copy of that type (its initializer copied with it; its whole-value loads and stores
    /// converted with <c>OpCopyLogical</c>, SPIR-V 1.4), or the same array when there is none or a variable is used in a way
    /// this doesn't handle (then <see cref="Find"/> still reports it). Before SPIR-V 1.4 that is Workgroup arrays (shared
    /// memory the same size as a storage block's array), which are only read and written through access chains.
    /// </summary>
    public static uint[] Fix(uint[] words) => Fix(words, out _);

    /// <summary><see cref="Fix(uint[])"/>, with why a module was left alone although it breaks the rule (null otherwise).</summary>
    public static uint[] Fix(uint[] words, out string? unfixed)
    {
        unfixed = null;
        if (words.Length < 5) return words;
        var module = new Module(words);
        if (module.Truncated)
        {
            // Rewriting would write back only the whole instructions: a shorter module than the one given.
            unfixed = "the instruction stream is truncated";
            return words;
        }
        if (module.FirstFunction < 0) return words;
        var targets = new List<(uint Id, uint Type, int At)>();
        var insertAt = module.FirstFunction; // new types go before the first moved global variable, or the first function
        foreach (var (id, pointer, at) in module.Locals)
        {
            if (!module.Covers(words[at + 3]) || !module.Pointees.TryGetValue(pointer, out var type) || !module.HasLayout(words, type)) continue;
            targets.Add((id, type, at));
            if (words[at + 3] != StorageFunction) insertAt = Math.Min(insertAt, at);
        }
        if (targets.Count == 0) return words;
        var copyLogical = module.Version >= Spirv14;

        var bound = words[3];
        var globals = new List<uint>();                  // new types and constants, inserted before the first function
        var copies = new Dictionary<uint, uint>();        // a laid-out type -> its undecorated copy
        var pointers = new Dictionary<(uint, uint), uint>(); // (an undecorated copy, a storage class) -> its pointer type
        var constants = new Dictionary<uint, uint>();     // an initializer -> its copy
        var variableType = new Dictionary<uint, (uint Copy, uint Original)>(); // a moved variable -> (its copy's type, the original type)

        uint Copy(uint type)
        {
            if (!module.HasLayout(words, type)) return type;
            if (copies.TryGetValue(type, out var copy)) return copy;
            var at = module.Definitions[type];
            var op = (int)(words[at] & 0xFFFF);
            var count = (int)(words[at] >> 16);
            if (op is not (OpTypeArray or OpTypeStruct)) throw new NotSupportedException();
            var operands = new uint[count - 2];
            for (var k = 2; k < count; k++) operands[k - 2] = words[at + k];
            if (op == OpTypeArray) operands[0] = Copy(operands[0]);
            else
                for (var k = 0; k < operands.Length; k++) operands[k] = Copy(operands[k]);
            copy = bound++;
            Emit(globals, op, [copy, .. operands]);
            copies[type] = copy;
            return copy;
        }

        // 1. Check every use first: anything other than whole loads, whole stores, access chains to unlaid-out elements and
        //    an entry point's interface list (every global variable from SPIR-V 1.4; the id stays) leaves the module as it is.
        var targetIds = new HashSet<uint>();
        foreach (var t in targets) targetIds.Add(t.Id);
        foreach (var (at, count) in module.Instructions)
        {
            var op = (int)(words[at] & 0xFFFF);
            if (op is OpSource or OpString or OpLine or OpName or OpMemberName or OpExecutionMode or OpConstant or OpSpecConstant or OpDecorate or OpMemberDecorate)
                continue; // debug info, decorations and literals
            if (op == OpEntryPoint) continue; // the execution model, the function, the name, then interface ids: a moved variable keeps its id
            for (var k = 1; k < count; k++)
            {
                if (!targetIds.Contains(words[at + k]) || IsLiteral(op, k)) continue;
                var ok = (op == OpVariable && k == 2) || (copyLogical && op == OpLoad && k == 3) || (copyLogical && op == OpStore && k == 1)
                    || (op is OpAccessChain or OpInBoundsAccessChain && k == 3 && module.Pointees.TryGetValue(words[at + 1], out var element)
                        && !module.HasLayout(words, element));
                if (ok) continue;
                unfixed = $"%{words[at + k]} is used by opcode {op}";
                return words;
            }
        }
        try
        {
            foreach (var (id, type, at) in targets)
            {
                var copy = Copy(type);
                var storage = words[at + 3];
                if (!pointers.TryGetValue((copy, storage), out var pointer))
                {
                    pointer = bound++;
                    Emit(globals, OpTypePointer, [pointer, storage, copy]);
                    pointers[(copy, storage)] = pointer;
                }
                variableType[id] = (copy, type);
                if ((int)(words[at] >> 16) > 4 && !constants.ContainsKey(words[at + 4]))
                {
                    var initializer = words[at + 4];
                    if (!module.Definitions.TryGetValue(initializer, out var c))
                    {
                        unfixed = $"%{id} has the initializer %{initializer}, not a constant composite";
                        return words;
                    }
                    var op = (int)(words[c] & 0xFFFF);
                    var count = (int)(words[c] >> 16);
                    // A composite's constituents keep their types, so only an array of unlaid-out elements is copied.
                    if (op == OpConstantComposite && ((words[module.Definitions[type]] & 0xFFFF) != OpTypeArray || module.HasLayout(words, words[module.Definitions[type] + 2])))
                    {
                        unfixed = $"%{id} has a composite initializer with laid-out constituents";
                        return words;
                    }
                    var clone = bound++;
                    var operands = new uint[count - 1];
                    operands[0] = copy;
                    operands[1] = clone;
                    for (var k = 3; k < count; k++) operands[k - 1] = words[c + k];
                    Emit(globals, op, operands);
                    constants[initializer] = clone;
                }
            }
        }
        catch (NotSupportedException)
        {
            unfixed = "a laid-out type that is not an array or a struct";
            return words;
        }

        // 2. Rewrite: the new types and constants before the first moved global or function; each moved variable, load and
        //    store retyped.
        var output = new List<uint>(words.Length + globals.Count + 16);
        for (var k = 0; k < 5; k++) output.Add(words[k]);
        foreach (var (at, count) in module.Instructions)
        {
            if (at == insertAt) output.AddRange(globals);
            var op = (int)(words[at] & 0xFFFF);
            if (op == OpVariable && variableType.TryGetValue(words[at + 2], out var moved))
            {
                output.Add(words[at]);
                output.Add(pointers[(moved.Copy, words[at + 3])]);
                output.Add(words[at + 2]);
                output.Add(words[at + 3]);
                if (count > 4) output.Add(constants[words[at + 4]]);
                continue;
            }
            if (op == OpLoad && variableType.TryGetValue(words[at + 3], out moved))
            {
                // OpLoad %copy %tmp %var; OpCopyLogical %original %result %tmp
                var tmp = bound++;
                Emit(output, OpLoad, [moved.Copy, tmp, words[at + 3], .. words.AsSpan(at + 4, count - 4)]);
                Emit(output, OpCopyLogical, [moved.Original, words[at + 2], tmp]);
                continue;
            }
            if (op == OpStore && variableType.TryGetValue(words[at + 1], out moved))
            {
                // OpCopyLogical %copy %tmp %value; OpStore %var %tmp
                var tmp = bound++;
                Emit(output, OpCopyLogical, [moved.Copy, tmp, words[at + 2]]);
                Emit(output, OpStore, [words[at + 1], tmp, .. words.AsSpan(at + 3, count - 3)]);
                continue;
            }
            for (var k = 0; k < count; k++) output.Add(words[at + k]);
        }
        output[3] = bound;
        return [.. output];
    }

    /// <summary>Whether operand word <paramref name="k"/> of an instruction with opcode <paramref name="op"/> is a literal, not an id.</summary>
    private static bool IsLiteral(int op, int k) => op switch
    {
        OpExtInst => k == 4,
        OpVectorShuffle => k >= 5,
        OpCompositeExtract => k >= 4,
        OpCompositeInsert => k >= 5,
        OpSwitch => k >= 3 && k % 2 == 1,
        _ => false,
    };

    private static void Emit(List<uint> to, int op, ReadOnlySpan<uint> operands)
    {
        to.Add(((uint)(operands.Length + 1) << 16) | (uint)op);
        foreach (var o in operands) to.Add(o);
    }

    private static string Literal(ReadOnlySpan<uint> words)
    {
        var b = new StringBuilder();
        foreach (var word in words)
            for (var k = 0; k < 4; k++)
            {
                var c = (char)((word >> (8 * k)) & 0xFF);
                if (c == '\0') return b.ToString();
                b.Append(c);
            }
        return b.ToString();
    }
}
