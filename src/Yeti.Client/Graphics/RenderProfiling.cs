using Raylib_cs;
using Yeti.Diagnostics;

namespace Yeti.Graphics;

/// <summary>The render passes the profiler times.</summary>
internal enum RenderPassTiming
{
    Shadows,
    Scene,
    Post,
}

/// <summary>
/// Times the client's render passes for the <see cref="FrameProfiler"/>: CPU time always (while profiling), and GPU time
/// through OpenGL timer queries (<c>glQueryCounter</c> timestamps, core since GL 3.3) when the driver exposes them through
/// rlgl's procedure loader. Results are read back a few frames later, without stalling. Nothing at all while profiling
/// is off.
/// </summary>
internal sealed unsafe class RenderProfiler(FrameProfiler profiler)
{
    private const int PassCount = 3;
    private static readonly string[] CpuNames = ["Render.Shadows", "Render.Scene", "Render.PostProcess"];
    private static readonly string[] GpuNames = ["GPU.Shadows", "GPU.Scene", "GPU.PostProcess"];
    private readonly int[] _cpu = [-1, -1, -1];
    private readonly int[] _gpu = [-1, -1, -1];
    private readonly GpuTimer _timer = new();
    private int _gpuFrame = -1;

    /// <summary>Whether GPU timings are available (known after the first profiled frame).</summary>
    public bool GpuAvailable => _timer.Available;

    public bool Active => profiler.Enabled;

    public void BeginFrame()
    {
        if (!profiler.Enabled) return;
        if (_cpu[0] < 0)
            for (var i = 0; i < PassCount; i++)
            {
                _cpu[i] = profiler.Register(CpuNames[i], ProfilerCategory.Render);
                _gpu[i] = profiler.Register(GpuNames[i], ProfilerCategory.Gpu);
            }
        _gpuFrame = profiler.GpuTimings && _timer.Init() ? _timer.BeginFrame(this) : -1;
    }

    public void Begin(RenderPassTiming pass)
    {
        if (!profiler.Enabled || _cpu[0] < 0) return;
        profiler.Begin(_cpu[(int)pass]);
        if (_gpuFrame >= 0) _timer.Mark(pass, begin: true);
    }

    public void End(RenderPassTiming pass)
    {
        if (!profiler.Enabled || _cpu[0] < 0) return;
        if (_gpuFrame >= 0) _timer.Mark(pass, begin: false);
        profiler.End(_cpu[(int)pass]);
    }

    public void EndFrame()
    {
        if (_gpuFrame >= 0) _timer.EndFrame();
        _gpuFrame = -1;
    }

    internal void Report(RenderPassTiming pass, double milliseconds) => profiler.Record(_gpu[(int)pass], milliseconds);

    public void Unload() => _timer.Unload();

    /// <summary>
    /// GL timestamp queries in a ring of frames: each frame records up to <see cref="MaxMarks"/> begin/end timestamps;
    /// a frame's results are read once the GPU has them (checked from <see cref="Frames"/> frames later on).
    /// </summary>
    private sealed class GpuTimer
    {
        private const int Frames = 4, MaxMarks = 64;
        private const uint GlTimestamp = 0x8E28, GlQueryResult = 0x8866, GlQueryResultAvailable = 0x8867;

        private delegate* unmanaged<int, uint*, void> _genQueries, _deleteQueries;
        private delegate* unmanaged<uint, uint, void> _queryCounter;
        private delegate* unmanaged<uint, uint, int*, void> _getQueryObjectiv;
        private delegate* unmanaged<uint, uint, ulong*, void> _getQueryObjectui64v;
        private bool _tried;
        private readonly uint[] _queries = new uint[Frames * MaxMarks];
        private readonly byte[] _pass = new byte[Frames * MaxMarks];
        private readonly bool[] _begin = new bool[Frames * MaxMarks];
        private readonly int[] _count = new int[Frames];
        private readonly bool[] _pending = new bool[Frames];
        private readonly ulong[] _open = new ulong[PassCount];
        private readonly double[] _sum = new double[PassCount];
        private int _slot;
        private RenderProfiler? _owner;

        public bool Available { get; private set; }

        /// <summary>Loads the GL entry points once; false (CPU timings only) when any is missing.</summary>
        public bool Init()
        {
            if (_tried) return Available;
            _tried = true;
            try
            {
                if (Rlgl.GetVersion() < GlVersion.OpenGl33) return false;
                _genQueries = (delegate* unmanaged<int, uint*, void>)Proc("glGenQueries"u8);
                _deleteQueries = (delegate* unmanaged<int, uint*, void>)Proc("glDeleteQueries"u8);
                _queryCounter = (delegate* unmanaged<uint, uint, void>)Proc("glQueryCounter"u8);
                _getQueryObjectiv = (delegate* unmanaged<uint, uint, int*, void>)Proc("glGetQueryObjectiv"u8);
                _getQueryObjectui64v = (delegate* unmanaged<uint, uint, ulong*, void>)Proc("glGetQueryObjectui64v"u8);
                if (_genQueries == null || _deleteQueries == null || _queryCounter == null || _getQueryObjectiv == null || _getQueryObjectui64v == null)
                    return false;
                fixed (uint* ids = _queries) _genQueries(_queries.Length, ids);
                Available = _queries[0] != 0;
            }
            catch (Exception) when (!Available)
            {
                Available = false;
            }
            return Available;
        }

        private static void* Proc(ReadOnlySpan<byte> name)
        {
            // UTF-8 literals are null-terminated in memory.
            fixed (byte* p = name) return Rlgl.GetProcAddress((sbyte*)p);
        }

        public int BeginFrame(RenderProfiler owner)
        {
            _owner = owner;
            _slot = (_slot + 1) % Frames;
            // The slot about to be reused was recorded Frames frames ago: read it if the GPU is done, else drop it.
            if (_pending[_slot]) Collect(_slot);
            _pending[_slot] = false;
            _count[_slot] = 0;
            return _slot;
        }

        public void Mark(RenderPassTiming pass, bool begin)
        {
            var n = _count[_slot];
            if (n >= MaxMarks) return;
            Rlgl.DrawRenderBatchActive(); // what was batched before this point belongs to the previous span
            var index = _slot * MaxMarks + n;
            _queryCounter(_queries[index], GlTimestamp);
            _pass[index] = (byte)pass;
            _begin[index] = begin;
            _count[_slot] = n + 1;
        }

        public void EndFrame() => _pending[_slot] = _count[_slot] > 0;

        private void Collect(int slot)
        {
            var n = _count[slot];
            if (n == 0 || _owner == null) return;
            var last = _queries[slot * MaxMarks + n - 1];
            int available;
            _getQueryObjectiv(last, GlQueryResultAvailable, &available);
            if (available == 0) return; // still running after several frames: skip it rather than stall
            Array.Clear(_open);
            Array.Clear(_sum);
            for (var i = 0; i < n; i++)
            {
                var index = slot * MaxMarks + i;
                ulong time;
                _getQueryObjectui64v(_queries[index], GlQueryResult, &time);
                var pass = _pass[index];
                if (_begin[index]) _open[pass] = time;
                else if (_open[pass] != 0 && time >= _open[pass])
                {
                    _sum[pass] += (time - _open[pass]) / 1_000_000.0; // ns → ms
                    _open[pass] = 0;
                }
            }
            for (var p = 0; p < PassCount; p++)
                if (_sum[p] > 0) _owner.Report((RenderPassTiming)p, _sum[p]);
        }

        public void Unload()
        {
            if (!Available) return;
            fixed (uint* ids = _queries) _deleteQueries(_queries.Length, ids);
            Available = false;
        }
    }
}
