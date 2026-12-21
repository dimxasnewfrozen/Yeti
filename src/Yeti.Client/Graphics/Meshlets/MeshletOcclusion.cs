using System.Numerics;
using Yeti.Backend;

namespace Yeti.Graphics;

/// <summary>
/// Two-pass Hi-Z occlusion culling for meshlet draws (M23b B0, D-077; yeti_meshlet.glsl, meshlet.task), per camera view
/// (a key the renderer gives each camera). Each view keeps a visibility buffer, one word per meshlet per instance of each
/// meshlet draw, in the order the draws come (the same order frame to frame, normally; a changed order only costs
/// culling, since both passes read the same word), and a Hi-Z pyramid of the view's own depth.
/// <list type="number">
/// <item>The early pass of a draw (where it is recorded) draws the meshlets drawn last frame that pass the frustum and cone
/// tests, or all of them when the view has no history (its first frame, a new buffer, a camera cut).</item>
/// <item>At the end of the camera's opaque work (<see cref="MeshDraw.FinishOcclusion"/>) the camera's section ends, the
/// pyramid is built from this frame's depth with GPU foliage's Hi-Z kernels (the farthest linear view depth of 4×4 blocks,
/// then 2×2 reductions; reverse-Z aware through <c>yetiDepth</c>), and a new section replays every early draw as a late
/// pass: each meshlet is tested against the pyramid, its visibility stored for next frame, and the visible ones the early
/// pass didn't draw are drawn.</item>
/// </list>
/// Every meshlet that passes the tests draws exactly once, in the frame it becomes visible, so nothing pops. Depth-only
/// atlases (shadows) and draws that don't write depth keep the one-pass path. Full tier with mesh shaders only.
/// </summary>
internal sealed class MeshletOcclusion
{
    /// <summary>Depth texels per side of a level-0 Hi-Z texel (GPU foliage's block).</summary>
    public const int Block = 4;

    /// <summary>The most Hi-Z levels (push words 17..27; 11 levels cover 4 × 2^10 = 4096 pixels per side).</summary>
    public const int MaxLevels = 11;

    /// <summary>The first push word of the occlusion state (yeti_meshlet.glsl).</summary>
    public const int VisibilityWord = 8, BaseWord = 10, LevelsWord = 11, SizeWord = 12, ScaleWord = 13, CountersWord = 15, LevelWord = 17;

    /// <summary>The compute fallback's push words (meshlet_cull.comp): the arguments' address, the draw's count word, its first command's word.</summary>
    public const int ArgsWord = 28, CountWord = 30, CommandWord = 31;

    /// <summary>The statistics counters (yeti_meshlet.glsl's YETI_MESHLET_DRAWN and the rest).</summary>
    public const int Counters = 5;

    /// <summary>The smallest visibility buffer (words).</summary>
    public const int MinCapacity = 16384;

    internal static readonly string[] KernelFiles = ["foliage_hiz_depth.comp", "foliage_hiz_reduce.comp"];
    private static readonly string[] LevelNames = MakeNames();
    private static readonly byte[] Zeros = new byte[Counters * 4];

    private readonly Dictionary<int, View> _views = [];
    private Kernel? _depth, _reduce;
    private bool _failed;
    private IGpuDevice? _device;
    private GpuBuffer _counters;
    private long _countersFrame = -1;

    /// <summary>Called with a message when the Hi-Z kernels fail to compile (occlusion then stays off).</summary>
    public Action<string>? Warning { get; set; }

    /// <summary>The views with state (tests).</summary>
    internal int ViewCount => _views.Count;

    /// <summary>Hi-Z pyramids built (tests and stats).</summary>
    public int Builds { get; private set; }

    /// <summary>The statistics counters' buffer (with <see cref="MeshletRendering.GpuStatistics"/>), or none.</summary>
    public GpuBuffer CountersBuffer => _counters;

    /// <summary>One camera view's history and pyramid.</summary>
    internal sealed class View(int key)
    {
        public readonly int Key = key;
        public GpuBuffer Visibility;
        public ulong Address;
        public int Capacity, Used, Wanted;
        public long Frame = long.MinValue;
        public bool History;
        public Vector3 Eye, Forward;
        public readonly GpuTexture[] HiZ = new GpuTexture[MaxLevels];
        public int Levels, Width0, Height0;
        public RectI Viewport;
        public bool Tested; // this frame's late pass has a pyramid (BuildHiZ), or tests nothing
        public Matrix4x4 Projection; // raylib order, as drawn
    }

    /// <summary>
    /// The view <paramref name="key"/> begins drawing on <paramref name="device"/> this frame with the depth texture
    /// <paramref name="depth"/> and <paramref name="view"/>: its state, ready for <see cref="Allocate"/>; null when it can't
    /// cull (no kernels, a depth texture the kernels can't read, the key already drawn this frame).
    /// </summary>
    public View? Begin(IGpuDevice device, IGpuDevice2 device2, ICommandList cmd, int key, GpuTexture depth, in ViewState view, MeshletRendering settings)
    {
        if (_failed || depth.IsNull) return null;
        if (_device != null && !ReferenceEquals(_device, device)) Unload();
        _device = device;
        var desc = device.Describe(depth);
        if ((desc.Usage & TextureUsage.Sampled) == 0 || desc.SampleCount > 1 || view.Viewport.Width <= 0 || view.Viewport.Height <= 0
            || view.Viewport.X < 0 || view.Viewport.Y < 0 || view.Viewport.X + view.Viewport.Width > desc.Width || view.Viewport.Y + view.Viewport.Height > desc.Height)
            return null;
        if (_depth == null && !Compile(device)) return null;
        if (!_views.TryGetValue(key, out var v)) _views.Add(key, v = new View(key));
        var frame = device.Frame;
        if (v.Frame == frame) return null; // the same key twice in a frame: the second draws without occlusion
        var (eye, forward) = EyeOf(view.View);
        // History: last frame drew this view with the same buffer, and the camera didn't cut.
        v.History = v.Frame == frame - 1 && !v.Visibility.IsNull && v.Wanted <= v.Capacity
            && !TemporalMath.IsCut(v.Eye, v.Forward, eye, forward, settings.CutDistance, settings.CutAngle);
        if (v.Visibility.IsNull || v.Wanted > v.Capacity)
        {
            if (!v.Visibility.IsNull) device.Destroy(v.Visibility);
            v.Capacity = Math.Max(MinCapacity, v.Wanted + v.Wanted / 4);
            v.Visibility = device.CreateBuffer(new BufferDesc(v.Capacity * 4, BufferUsage.Storage, Name: "meshlet visibility"));
            v.Address = device2.DeviceAddressOf(v.Visibility);
            v.History = false;
        }
        v.Frame = frame;
        v.Eye = eye;
        v.Forward = forward;
        v.Used = v.Wanted = 0;
        v.Tested = false;
        v.Viewport = view.Viewport;
        v.Projection = view.Projection;
        if (settings.GpuStatistics && _countersFrame != frame)
        {
            if (_counters.IsNull) _counters = device.CreateBuffer(new BufferDesc(Counters * 4, BufferUsage.Storage, Name: "meshlet counters"));
            cmd.UpdateBuffer(_counters, 0, Zeros);
            _countersFrame = frame;
        }
        return v;
    }

    /// <summary>
    /// Takes <paramref name="words"/> visibility words for one draw from <paramref name="view"/> (its meshlets × its
    /// instances): false when the buffer is full this frame (the draw then skips occlusion; the buffer grows next frame).
    /// </summary>
    public static bool Allocate(View view, long words, out int first)
    {
        first = view.Used;
        view.Wanted = (int)Math.Min(int.MaxValue / 2, view.Wanted + words);
        if (view.Used + words > view.Capacity) return false;
        view.Used += (int)words;
        return true;
    }

    /// <summary>The camera's eye and forward direction from a view matrix (raylib order, rigid).</summary>
    internal static (Vector3 Eye, Vector3 Forward) EyeOf(in Matrix4x4 view)
    {
        var t = new Vector3(view.M14, view.M24, view.M34);
        var eye = -new Vector3(view.M11 * t.X + view.M21 * t.Y + view.M31 * t.Z, view.M12 * t.X + view.M22 * t.Y + view.M32 * t.Z,
            view.M13 * t.X + view.M23 * t.Y + view.M33 * t.Z);
        return (eye, -new Vector3(view.M31, view.M32, view.M33)); // the view's -Z row, in the world
    }

    /// <summary>The level count and level-0 size of a viewport's pyramid: 4×4 blocks, halved until one texel.</summary>
    public static (int Levels, int Width0, int Height0) Pyramid(int width, int height)
    {
        int w0 = (width + Block - 1) / Block, h0 = (height + Block - 1) / Block;
        var levels = 1;
        while ((w0 >> (levels - 1)) > 1 || (h0 >> (levels - 1)) > 1) levels++;
        return (Math.Min(levels, MaxLevels), w0, h0);
    }

    /// <summary>
    /// Builds <paramref name="view"/>'s pyramid from <paramref name="depth"/> (this frame's depth so far, outside any render
    /// pass): one compute pass per level, the graph's barriers between them.
    /// </summary>
    public void BuildHiZ(ICommandList cmd, View view, GpuTexture depth)
    {
        view.Tested = true;
        var device = _device!;
        var vp = view.Viewport;
        var (levels, w0, h0) = Pyramid(vp.Width, vp.Height);
        if (levels != view.Levels || w0 != view.Width0 || h0 != view.Height0 || view.HiZ[0].IsNull)
        {
            FreeHiZ(view);
            (view.Levels, view.Width0, view.Height0) = (levels, w0, h0);
            for (var k = 0; k < levels; k++)
            {
                var (w, h) = LevelSize(view, k);
                view.HiZ[k] = device.CreateTexture(new TextureDesc(w, h, TextureFormat.R32F, TextureUsage.Storage, Name: LevelNames[k]));
            }
        }
        var kernel = _depth!;
        var reduce = _reduce!;
        var v2 = kernel.V2 != null && reduce.V2 != null && cmd is ICommandListV2 { DrawsV2: true } list ? list : null; // M23b B5a
        ReadOnlySpan<StorageBinding> level0 = [StorageBinding.Of(0, view.HiZ[0])];
        cmd.BeginComputePass(level0, LevelNames[0]);
        var unit = kernel.Reflection.FindTexture("sceneDepth");
        if (v2 == null)
        {
            cmd.BindComputePipeline(kernel.Pipeline);
            if (unit >= 0) cmd.BindTextures([new TextureBinding(unit, depth)]);
        }
        Matrix4x4.Invert(Matrix4x4.Transpose(view.Projection), out var inverse);
        var u = kernel.Begin();
        u.Set(kernel.Find("source"), vp.X, vp.Y, vp.Width, vp.Height);
        u.Set(kernel.Find("size"), w0, h0);
        u.Set(kernel.Find("inverseProjection"), Matrix4x4.Transpose(inverse));
        u.Set(kernel.Find("block"), Block);
        u.Set(kernel.Find("nearest"), 0);
        if (v2 != null)
            kernel.V2!.Dispatch(cmd, v2, kernel.Block, [new TextureBinding(unit, depth)], level0, level0, (w0 + 7) / 8, (h0 + 7) / 8, 1, device.Frame);
        else
        {
            cmd.PushUniforms(u.Done());
            cmd.Dispatch((w0 + 7) / 8, (h0 + 7) / 8);
        }
        cmd.EndComputePass();
        Span<StorageBinding> storage = stackalloc StorageBinding[2];
        for (var k = 1; k < levels; k++)
        {
            var (sw, sh) = LevelSize(view, k - 1);
            var (w, h) = LevelSize(view, k);
            storage[0] = StorageBinding.Of(0, view.HiZ[k]);
            storage[1] = StorageBinding.Of(1, view.HiZ[k - 1]);
            cmd.BeginComputePass(storage[..1], LevelNames[k]);
            var r = reduce.Begin();
            r.Set(reduce.Find("sourceSize"), sw, sh);
            r.Set(reduce.Find("size"), w, h);
            r.Set(reduce.Find("nearest"), 0);
            if (v2 != null) reduce.V2!.Dispatch(cmd, v2, reduce.Block, [], storage, storage[..1], (w + 7) / 8, (h + 7) / 8, 1, device.Frame);
            else
            {
                cmd.BindComputePipeline(reduce.Pipeline);
                cmd.BindStorage(storage[1..]);
                cmd.PushUniforms(r.Done());
                cmd.Dispatch((w + 7) / 8, (h + 7) / 8);
            }
            cmd.EndComputePass();
        }
        Builds++;
    }

    /// <summary>Level <paramref name="k"/>'s size.</summary>
    public static (int Width, int Height) LevelSize(View view, int k) => (Math.Max(1, view.Width0 >> k), Math.Max(1, view.Height0 >> k));

    /// <summary>
    /// The push words of a draw's occlusion (8..16; and with <paramref name="late"/> the pyramid, 11..31): the visibility
    /// buffer's address and the draw's first word, the counters' address, and the levels.
    /// </summary>
    public void Push(Span<uint> words, View view, int first, bool late, IGpuDevice2 device2)
    {
        words[VisibilityWord] = (uint)view.Address;
        words[VisibilityWord + 1] = (uint)(view.Address >> 32);
        words[BaseWord] = (uint)first;
        var counters = _counters.IsNull ? 0 : device2.DeviceAddressOf(_counters);
        words[CountersWord] = (uint)counters;
        words[CountersWord + 1] = (uint)(counters >> 32);
        if (!late) return;
        if (!view.Tested)
        {
            words[LevelsWord] = 0; // no pyramid: nothing is occluded (OcclusionMinMeshlets)
            return;
        }
        words[LevelsWord] = (uint)view.Levels;
        words[SizeWord] = (uint)view.Width0 | (uint)view.Height0 << 16;
        words[ScaleWord] = BitConverter.SingleToUInt32Bits(view.Viewport.Width / (float)Block);
        words[ScaleWord + 1] = BitConverter.SingleToUInt32Bits(view.Viewport.Height / (float)Block);
        for (var k = 0; k < view.Levels; k++) words[LevelWord + k] = device2.HeapIndexOf(view.HiZ[k]).Value;
    }

    /// <summary>The heap resources a late pass reads (the levels) and writes (the visibility, the counters), for <see cref="ICommandListV2.UseHeap"/>.</summary>
    public int Uses(View view, bool late, Span<HeapUse> uses)
    {
        var n = 0;
        uses[n++] = late ? HeapUse.ReadWrite(view.Visibility) : HeapUse.Read(view.Visibility);
        if (!_counters.IsNull) uses[n++] = HeapUse.ReadWrite(_counters);
        if (late && view.Tested)
            for (var k = 0; k < view.Levels; k++) uses[n++] = HeapUse.Sampled(view.HiZ[k]);
        return n;
    }

    /// <summary>
    /// The counters of the last frame that counted (<see cref="MeshletRendering.GpuStatistics"/>): drawn early (or in one
    /// pass), drawn late, hidden by the Hi-Z, outside the frustum, facing away. Waits for the GPU; outside a frame only.
    /// </summary>
    public long[]? ReadCounters()
    {
        if (_device == null || _counters.IsNull) return null;
        var bytes = _device.ReadBufferForTests(_counters, 0, Counters * 4);
        var result = new long[Counters];
        for (var i = 0; i < Counters; i++) result[i] = BitConverter.ToUInt32(bytes, i * 4);
        return result;
    }

    private bool Compile(IGpuDevice device)
    {
        var programs = new Kernel[KernelFiles.Length];
        for (var i = 0; i < KernelFiles.Length; i++)
        {
            var result = device.CreateComputeShader(new ComputeShaderDesc(GpuFoliage.PrepareKernel(KernelFiles[i], device.Conventions), KernelFiles[i]));
            if (!result.Ok)
            {
                foreach (var p in programs) p?.Release(device);
                _failed = true;
                Warning?.Invoke($"The meshlet Hi-Z kernel {KernelFiles[i]} failed to compile; meshlets draw without occlusion culling. {result.Log}");
                return false;
            }
            programs[i] = new Kernel(result.Shader, result.Reflection!, device.GetComputePipeline(new ComputePipelineDesc(result.Shader)));
            // M23b B5a: on the native device's full tier the pyramid's kernels dispatch through their v2 twins.
            programs[i].V2 = KernelTwin.Create(device, KernelFiles[i], programs[i].Reflection, null, GpuFoliage.NoV2Variable);
        }
        (_depth, _reduce) = (programs[0], programs[1]);
        return true;
    }

    private void FreeHiZ(View view)
    {
        for (var k = 0; k < view.HiZ.Length; k++)
        {
            if (!view.HiZ[k].IsNull) _device?.Destroy(view.HiZ[k]);
            view.HiZ[k] = default;
        }
        view.Levels = view.Width0 = view.Height0 = 0;
    }

    /// <summary>Frees every GPU resource (shutdown, or another device).</summary>
    public void Unload()
    {
        if (_device != null)
        {
            foreach (var v in _views.Values)
            {
                FreeHiZ(v);
                if (!v.Visibility.IsNull) _device.Destroy(v.Visibility);
            }
            if (!_counters.IsNull) _device.Destroy(_counters);
            _depth?.Release(_device);
            _reduce?.Release(_device);
        }
        _views.Clear();
        _counters = default;
        _countersFrame = -1;
        _depth = _reduce = null;
        _device = null;
        _failed = false;
    }

    private static string[] MakeNames()
    {
        var names = new string[MaxLevels];
        for (var k = 0; k < MaxLevels; k++) names[k] = "meshlet hi-z " + k.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return names;
    }

    /// <summary>A compiled kernel with its uniform block.</summary>
    private sealed class Kernel(GpuShader shader, ShaderReflection reflection, GpuComputePipeline pipeline)
    {
        private readonly byte[] _block = new byte[Math.Max(16, reflection.BlockSize)];

        public ShaderReflection Reflection { get; } = reflection;
        public GpuComputePipeline Pipeline { get; } = pipeline;

        public int Find(string name) => Reflection.Find(name);

        public UniformWriter Begin() => new(shader, Reflection, _block);

        /// <summary>The uniform values as last written (what the v2 twin's record copies).</summary>
        public ReadOnlySpan<byte> Block => _block;

        /// <summary>The kernel's v2 twin on the full tier (M23b B5a), or null.</summary>
        public KernelTwin? V2 { get; set; }

        public void Release(IGpuDevice device)
        {
            if (!shader.IsNull) device.Destroy(shader);
            V2?.Release(device);
        }
    }
}
