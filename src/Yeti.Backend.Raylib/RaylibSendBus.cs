using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Rl = Raylib_cs.Raylib;
using RlSound = Raylib_cs.Sound;

namespace Yeti.Backend.Raylib;

/// <summary>
/// The send bus on raudio (M21): a sub-mix that only the voices with a send level feed, processed once per device block
/// and added into the final mix (<see cref="IAudioBackend.AttachSendProcessor"/>).
/// </summary>
/// <remarks>
/// <para>raudio has two processor hooks. A stream processor runs on one stream's samples before its volume and pan, and
/// gets no user data; the mixed processor runs on the final mix after every stream is mixed. So a voice with a send gets
/// a stream processor that only reads: it adds its samples, times the voice's volume and send level, into the send
/// buffer and leaves them unchanged. Each tap is a different function (<see cref="Taps"/> of them), which is how a tap
/// knows its voice. The mixed processor then hands the send buffer and the mix to the send processor and clears the send
/// buffer for the next block. Within a block raudio reads each stream in order, in one or more chunks, so each tap keeps
/// a cursor that the mixed processor resets.</para>
/// <para>More than <see cref="Taps"/> voices with a send at once: the extra ones stay dry. The send is taken before pan,
/// since a reverb's input is mono anyway. raudio's device is process-wide, and so is this bus.</para>
/// </remarks>
internal static unsafe class RaylibSendBus
{
    /// <summary>The most voices that can feed the send bus at once.</summary>
    public const int Taps = 64;

    /// <summary>The most frames per device block the send buffer holds; longer blocks send only their start.</summary>
    public const int MaxFrames = 16384;

    private static readonly delegate* unmanaged[Cdecl]<void*, uint, void>[] TapFunctions =
    [
        &Tap0,
        &Tap1,
        &Tap2,
        &Tap3,
        &Tap4,
        &Tap5,
        &Tap6,
        &Tap7,
        &Tap8,
        &Tap9,
        &Tap10,
        &Tap11,
        &Tap12,
        &Tap13,
        &Tap14,
        &Tap15,
        &Tap16,
        &Tap17,
        &Tap18,
        &Tap19,
        &Tap20,
        &Tap21,
        &Tap22,
        &Tap23,
        &Tap24,
        &Tap25,
        &Tap26,
        &Tap27,
        &Tap28,
        &Tap29,
        &Tap30,
        &Tap31,
        &Tap32,
        &Tap33,
        &Tap34,
        &Tap35,
        &Tap36,
        &Tap37,
        &Tap38,
        &Tap39,
        &Tap40,
        &Tap41,
        &Tap42,
        &Tap43,
        &Tap44,
        &Tap45,
        &Tap46,
        &Tap47,
        &Tap48,
        &Tap49,
        &Tap50,
        &Tap51,
        &Tap52,
        &Tap53,
        &Tap54,
        &Tap55,
        &Tap56,
        &Tap57,
        &Tap58,
        &Tap59,
        &Tap60,
        &Tap61,
        &Tap62,
        &Tap63,
    ];

    private static readonly float[] Buffer = new float[MaxFrames * 2];
    private static readonly int[] Cursor = new int[Taps];
    private static readonly float[] Current = new float[Taps];
    private static readonly float[] Target = new float[Taps]; // written by the main thread (single floats: atomic)
    private static readonly Lock Gate = new();
    private static readonly Dictionary<nint, TapState> ByVoice = []; // by raudio buffer: unique across every App's backend
    private static readonly Stack<int> Free = new(Enumerable.Range(0, Taps).Reverse());
    private static delegate* unmanaged[Cdecl]<float*, float*, uint, void> _process;
    private static volatile bool _hooked;

    private struct TapState
    {
        public int Slot;
        public RlSound Sound;
        public float Level, Volume;
    }

    /// <summary>Voices feeding the bus now.</summary>
    public static int Feeding
    {
        get
        {
            lock (Gate) return ByVoice.Count;
        }
    }

    /// <summary>Sets a voice's send level (0 removes its tap); <paramref name="volume"/> is the voice's volume.</summary>
    public static void SetLevel(RlSound sound, float level, float volume)
    {
        var voice = Key(sound);
        if (voice == 0) return;
        lock (Gate)
        {
            var has = ByVoice.TryGetValue(voice, out var tap);
            if (!(level > 0f))
            {
                if (has) Remove(voice, tap);
                return;
            }
            if (!has)
            {
                if (!Free.TryPop(out var slot)) return; // all taps in use: this voice stays dry
                tap = new TapState { Slot = slot, Sound = sound };
                Current[slot] = 0f; // fades in over its first chunk
                Cursor[slot] = 0;
                Target[slot] = level * volume;
                Rl.AttachAudioStreamProcessor(sound.Stream, TapFunctions[slot]);
            }
            tap.Level = level;
            tap.Volume = volume;
            Target[tap.Slot] = level * volume;
            ByVoice[voice] = tap;
        }
    }

    /// <summary>The voice's volume changed: its send follows.</summary>
    public static void SetVolume(RlSound sound, float volume)
    {
        var voice = Key(sound);
        lock (Gate)
        {
            if (!ByVoice.TryGetValue(voice, out var tap)) return;
            tap.Volume = volume;
            Target[tap.Slot] = tap.Level * volume;
            ByVoice[voice] = tap;
        }
    }

    /// <summary>The voice is going away: its tap is removed first.</summary>
    public static void Release(RlSound sound)
    {
        var voice = Key(sound);
        lock (Gate)
            if (ByVoice.TryGetValue(voice, out var tap)) Remove(voice, tap);
    }

    /// <summary>Hooks <paramref name="process"/> on the bus (one at a time; the last one set wins).</summary>
    public static void Attach(delegate* unmanaged[Cdecl]<float*, float*, uint, void> process)
    {
        lock (Gate)
        {
            _process = process;
            if (_hooked) return;
            Array.Clear(Buffer);
            Array.Clear(Cursor);
            Rl.AttachAudioMixedProcessor(&Mix);
            _hooked = true;
        }
    }

    /// <summary>Removes the bus's processor; the taps stay (their voices keep their send levels) but feed nothing.</summary>
    public static void Detach(delegate* unmanaged[Cdecl]<float*, float*, uint, void> process)
    {
        lock (Gate)
        {
            if (!_hooked || (nint)_process != (nint)process) return; // only the processor that is hooked
            Rl.DetachAudioMixedProcessor(&Mix);
            _hooked = false;
            _process = null;
        }
    }

    private static nint Key(RlSound sound) => (nint)sound.Stream.Buffer;

    private static void Remove(nint voice, in TapState tap)
    {
        Rl.DetachAudioStreamProcessor(tap.Sound.Stream, TapFunctions[tap.Slot]);
        Target[tap.Slot] = 0f;
        ByVoice.Remove(voice);
        Free.Push(tap.Slot);
    }

    /// <summary>
    /// A tap: adds <paramref name="frames"/> stereo frames, gliding from the last gain to the target, into the send
    /// buffer at the slot's cursor. Reads only: the voice's own samples are left as they are.
    /// </summary>
    private static void Tap(int slot, void* buffer, uint frames)
    {
        if (!_hooked) return;
        var at = Cursor[slot];
        var n = Math.Min((int)frames, MaxFrames - at);
        Cursor[slot] = at + (int)frames;
        if (n <= 0) return;
        var input = (float*)buffer;
        var from = Current[slot];
        var to = Target[slot];
        var step = (to - from) / n;
        var gain = from;
        var send = Buffer.AsSpan(2 * at, 2 * n);
        for (var i = 0; i < n; i++)
        {
            gain += step;
            send[2 * i] += input[2 * i] * gain;
            send[2 * i + 1] += input[2 * i + 1] * gain;
        }
        Current[slot] = to;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Mix(void* mix, uint frames)
    {
        try
        {
            var process = _process;
            var n = Math.Min((int)frames, MaxFrames);
            fixed (float* send = Buffer)
                if (process != null && n > 0) process(send, (float*)mix, (uint)n);
            Array.Clear(Buffer, 0, 2 * n);
            Array.Clear(Cursor);
        }
        catch
        {
            // Never let an exception cross into native code.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap0(void* b, uint f) => Tap(0, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap1(void* b, uint f) => Tap(1, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap2(void* b, uint f) => Tap(2, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap3(void* b, uint f) => Tap(3, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap4(void* b, uint f) => Tap(4, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap5(void* b, uint f) => Tap(5, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap6(void* b, uint f) => Tap(6, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap7(void* b, uint f) => Tap(7, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap8(void* b, uint f) => Tap(8, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap9(void* b, uint f) => Tap(9, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap10(void* b, uint f) => Tap(10, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap11(void* b, uint f) => Tap(11, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap12(void* b, uint f) => Tap(12, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap13(void* b, uint f) => Tap(13, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap14(void* b, uint f) => Tap(14, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap15(void* b, uint f) => Tap(15, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap16(void* b, uint f) => Tap(16, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap17(void* b, uint f) => Tap(17, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap18(void* b, uint f) => Tap(18, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap19(void* b, uint f) => Tap(19, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap20(void* b, uint f) => Tap(20, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap21(void* b, uint f) => Tap(21, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap22(void* b, uint f) => Tap(22, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap23(void* b, uint f) => Tap(23, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap24(void* b, uint f) => Tap(24, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap25(void* b, uint f) => Tap(25, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap26(void* b, uint f) => Tap(26, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap27(void* b, uint f) => Tap(27, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap28(void* b, uint f) => Tap(28, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap29(void* b, uint f) => Tap(29, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap30(void* b, uint f) => Tap(30, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap31(void* b, uint f) => Tap(31, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap32(void* b, uint f) => Tap(32, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap33(void* b, uint f) => Tap(33, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap34(void* b, uint f) => Tap(34, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap35(void* b, uint f) => Tap(35, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap36(void* b, uint f) => Tap(36, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap37(void* b, uint f) => Tap(37, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap38(void* b, uint f) => Tap(38, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap39(void* b, uint f) => Tap(39, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap40(void* b, uint f) => Tap(40, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap41(void* b, uint f) => Tap(41, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap42(void* b, uint f) => Tap(42, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap43(void* b, uint f) => Tap(43, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap44(void* b, uint f) => Tap(44, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap45(void* b, uint f) => Tap(45, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap46(void* b, uint f) => Tap(46, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap47(void* b, uint f) => Tap(47, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap48(void* b, uint f) => Tap(48, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap49(void* b, uint f) => Tap(49, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap50(void* b, uint f) => Tap(50, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap51(void* b, uint f) => Tap(51, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap52(void* b, uint f) => Tap(52, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap53(void* b, uint f) => Tap(53, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap54(void* b, uint f) => Tap(54, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap55(void* b, uint f) => Tap(55, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap56(void* b, uint f) => Tap(56, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap57(void* b, uint f) => Tap(57, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap58(void* b, uint f) => Tap(58, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap59(void* b, uint f) => Tap(59, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap60(void* b, uint f) => Tap(60, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap61(void* b, uint f) => Tap(61, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap62(void* b, uint f) => Tap(62, b, f);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] private static void Tap63(void* b, uint f) => Tap(63, b, f);
}
