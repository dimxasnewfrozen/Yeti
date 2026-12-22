using System.Diagnostics;

namespace Yeti.Backend.Sdl3;

/// <summary>
/// Optional CPU timing of the device's frame. With the environment variable <c>YETI_SDL3_PROFILE</c> set to 1
/// (every 300 frames) or to a frame count, one "sdl3 profile" line goes to standard output per window. It gives the
/// average milliseconds per frame:
/// <list type="bullet">
/// <item>record: from <see cref="BeginFrame"/> to <see cref="EndFrame"/>, which is the engine's drawing plus the device's recording;</item>
/// <item><see cref="EndFrame"/>'s steps: the load flush, staging, replay, the swapchain acquire (a wait for the GPU or the present engine), and the blit and submit;</item>
/// <item>outside: from <see cref="EndFrame"/> to the next <see cref="BeginFrame"/> (update, events, the frame cap).</item>
/// </list>
/// The line also has the recorded commands per frame, resource creations and methods jitted, which show warm-up. Off
/// by default; when on, it costs a timestamp per step and allocates one string per window.
/// </summary>
internal sealed partial class Sdl3GpuDevice
{
    private static readonly int ProfileWindow =
        int.TryParse(Environment.GetEnvironmentVariable("YETI_SDL3_PROFILE"), out var frames) && frames > 0 ? (frames == 1 ? 300 : frames) : 0;

    private static readonly bool Profiling = ProfileWindow > 0;

    /// <summary>The parts of a frame's CPU time the profile separates.</summary>
    private enum ProfileStep
    {
        Record,
        Loads,
        Stage,
        Replay,
        Acquire,
        Submit,
        Outside,
        Count,
    }

    private readonly long[] _profileTicks = new long[(int)ProfileStep.Count];
    private readonly long[] _profileOps = new long[(int)Sdl3Op.PopGroup + 1];
    private long _profileMark, _profileEndFrame, _profileUniformBytes, _profileCreateTicks, _profileJitMethods;
    private int _profileFrames, _profileCreates;

    /// <summary>A timestamp for <see cref="ProfileCreated"/> (0 unless profiling).</summary>
    private static long ProfileNow() => Profiling ? Stopwatch.GetTimestamp() : 0;

    /// <summary>Adds the time since <paramref name="start"/> to the resource-creation total (pipelines, shaders, textures).</summary>
    private void ProfileCreated(long start)
    {
        if (!Profiling) return;
        _profileCreateTicks += Stopwatch.GetTimestamp() - start;
        _profileCreates++;
    }

    /// <summary>Adds the time since the last mark to <paramref name="step"/> and marks now.</summary>
    private void ProfileLap(ProfileStep step)
    {
        if (!Profiling) return;
        var now = Stopwatch.GetTimestamp();
        _profileTicks[(int)step] += now - _profileMark;
        _profileMark = now;
    }

    /// <summary>At <see cref="BeginFrame"/>'s end: the time since the last <see cref="EndFrame"/> was outside the device.</summary>
    private void ProfileFrameBegun()
    {
        if (!Profiling) return;
        var now = Stopwatch.GetTimestamp();
        if (_profileEndFrame != 0) _profileTicks[(int)ProfileStep.Outside] += now - _profileEndFrame;
        _profileMark = now;
    }

    /// <summary>At <see cref="EndFrame"/>'s end: counts the frame's commands and prints the window's averages.</summary>
    private void ProfileFrameEnded()
    {
        if (!Profiling) return;
        foreach (var c in _frame.Commands) _profileOps[(int)c.Op]++;
        _profileUniformBytes += _frame.UniformBytes;
        if (++_profileFrames >= ProfileWindow)
        {
            var ms = 1000.0 / Stopwatch.Frequency / _profileFrames;
            double T(ProfileStep s) => _profileTicks[(int)s] * ms;
            double N(Sdl3Op op) => (double)_profileOps[(int)op] / _profileFrames;
            var total = 0.0;
            for (var s = ProfileStep.Record; s < ProfileStep.Count; s++) total += T(s);
            var jitted = System.Runtime.JitInfo.GetCompiledMethodCount();
            Console.WriteLine(FormattableString.Invariant(
                $"sdl3 profile: frame {total:F3} ms = record {T(ProfileStep.Record):F3} + loads {T(ProfileStep.Loads):F3} + stage {T(ProfileStep.Stage):F3} + replay {T(ProfileStep.Replay):F3} + acquire {T(ProfileStep.Acquire):F3} + submit {T(ProfileStep.Submit):F3} + outside {T(ProfileStep.Outside):F3}; per frame {N(Sdl3Op.Draw) + N(Sdl3Op.DrawIndexed):F0} draws, {N(Sdl3Op.BeginPass):F0} passes, {N(Sdl3Op.BindPipeline):F0} pipelines, {N(Sdl3Op.BindVertex):F0} vertex, {N(Sdl3Op.BindIndex):F0} index, {N(Sdl3Op.VertexSamplers) + N(Sdl3Op.FragmentSamplers):F0} sampler binds, {N(Sdl3Op.PushUniforms):F0} uniform pushes ({(double)_profileUniformBytes / _profileFrames / 1024:F1} KB), {N(Sdl3Op.Viewport) + N(Sdl3Op.Scissor):F0} viewport/scissor; {(double)_profileCreates / _profileFrames:F2} creations ({_profileCreateTicks * ms:F3} ms); {jitted - _profileJitMethods} methods jitted"));
            _profileJitMethods = jitted;
            Array.Clear(_profileTicks);
            Array.Clear(_profileOps);
            _profileUniformBytes = _profileCreateTicks = 0;
            _profileFrames = _profileCreates = 0;
        }
        _profileEndFrame = Stopwatch.GetTimestamp();
    }
}
