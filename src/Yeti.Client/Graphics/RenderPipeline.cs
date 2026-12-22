using System.Numerics;
using System.Runtime.CompilerServices;
using Yeti.Client;

namespace Yeti.Graphics;

/// <summary>
/// One thing to draw this frame, gathered from the world by a <see cref="RenderableKind"/>. Sorting and culling only
/// look at this struct; the kind keeps whatever it needs to draw the item in its own payload array.
/// </summary>
internal struct RenderItem
{
    /// <summary>Layer (5 bits) | order (32 bits, float made sortable) | batch key (27 bits: kind 7 | texture 20).</summary>
    public ulong SortKey;

    /// <summary>Gather index, the tie-breaker that keeps equal keys in a stable order.</summary>
    public int Sequence;

    /// <summary>Index of the <see cref="RenderableKind"/> in the pipeline.</summary>
    public int Kind;

    /// <summary>Index into the kind's payload.</summary>
    public int Payload;

    /// <summary><c>1u &lt;&lt; layer</c>, tested against the camera's layer mask.</summary>
    public uint LayerBit;

    /// <summary>World-space bounding box, for culling.</summary>
    public Vector2 Min, Max;
}

/// <summary>The frame's gathered items. Reused across frames.</summary>
internal sealed class RenderQueue
{
    private RenderItem[] _items = new RenderItem[256];

    public int Count { get; private set; }

    public ReadOnlySpan<RenderItem> Items => _items.AsSpan(0, Count);

    public void Clear() => Count = 0;

    /// <summary>Adds an item. <paramref name="batch"/> groups items that can share GPU state (e.g. a texture id), 0..2^20-1.</summary>
    public void Add(int kind, int payload, in DrawOrder order, uint batch, Vector2 min, Vector2 max)
    {
        if (Count == _items.Length) Array.Resize(ref _items, _items.Length * 2);
        var layer = Math.Clamp(order.Layer, 0, 31);
        _items[Count] = new RenderItem
        {
            SortKey = MakeSortKey(layer, order.Order, ((uint)kind << 20) | (batch & 0xFFFFF)),
            Sequence = Count,
            Kind = kind,
            Payload = payload,
            LayerBit = 1u << layer,
            Min = min,
            Max = max,
        };
        Count++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong MakeSortKey(int layer, float order, uint batch)
    {
        // Map the float's bits so unsigned comparison matches float order (negatives flipped, positives sign-set).
        var bits = BitConverter.SingleToUInt32Bits(float.IsNaN(order) ? 0f : order + 0f);
        bits = (bits & 0x80000000u) != 0 ? ~bits : bits | 0x80000000u;
        return ((ulong)(uint)layer << 59) | ((ulong)bits << 27) | (batch & 0x7FFFFFFu);
    }
}

/// <summary>Sorts by key, then by gather order. A struct comparer, so sorting neither boxes nor allocates.</summary>
internal readonly struct RenderItemComparer : IComparer<RenderItem>
{
    public int Compare(RenderItem x, RenderItem y)
    {
        var c = x.SortKey.CompareTo(y.SortKey);
        return c != 0 ? c : x.Sequence.CompareTo(y.Sequence);
    }
}

/// <summary>Per-camera state passed to <see cref="RenderableKind.Draw"/>.</summary>
internal readonly struct RenderContext
{
    /// <summary>World-space bounds of the camera's viewport, for kinds that cull inside an item (tile layers).</summary>
    public readonly Vector2 ViewMin, ViewMax;

    /// <summary>Scaled seconds since start (<see cref="Time.Elapsed"/>), for animated content.</summary>
    public readonly double Time;

    public RenderContext(Vector2 viewMin, Vector2 viewMax, double time)
    {
        ViewMin = viewMin;
        ViewMax = viewMax;
        Time = time;
    }
}

/// <summary>
/// A kind of renderable (tile layers, rectangles, circles, sprites, text). Each frame the pipeline calls
/// <see cref="Gather"/> once, then, per camera, <see cref="Draw"/> for each run of consecutive sorted items of this kind.
/// </summary>
/// <remarks>
/// The kind's id is part of the batch key, so at equal layer and order, kinds draw in registration order.
/// </remarks>
internal abstract class RenderableKind
{
    /// <summary>This kind's index in the pipeline, stored in <see cref="RenderItem.Kind"/>. Set on registration.</summary>
    public int Id { get; internal set; }

    /// <summary>Called once when registered (at startup, the window exists), to create queries and find resources.</summary>
    public abstract void Attach(App app);

    /// <summary>Appends this frame's items to <paramref name="queue"/> (world space, from <c>RenderMatrix</c>).</summary>
    public abstract void Gather(RenderQueue queue);

    /// <summary>Draws a sorted run of this kind's items; the camera transform is already applied.</summary>
    public abstract void Draw(ReadOnlySpan<RenderItem> run, in RenderContext context);
}

/// <summary>A <see cref="RenderableKind"/> that keeps a reused payload array of <typeparamref name="TPayload"/>.</summary>
internal abstract class RenderableKind<TPayload> : RenderableKind
    where TPayload : struct
{
    private TPayload[] _payload = new TPayload[256];
    private int _count;

    protected ref readonly TPayload Payload(int index) => ref _payload[index];

    /// <summary>Forgets last frame's payload (and drops its references, if it has any).</summary>
    protected void ClearPayload()
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<TPayload>()) Array.Clear(_payload, 0, _count);
        _count = 0;
    }

    protected int AddPayload(in TPayload payload)
    {
        if (_count == _payload.Length) Array.Resize(ref _payload, _payload.Length * 2);
        _payload[_count] = payload;
        return _count++;
    }
}

/// <summary>
/// Draws the world through each camera, 2D and 3D in one order, in <see cref="Phase.Render"/>: gathers every registered
/// <see cref="RenderableKind"/> once, then per 2D camera culls by layer mask and view bounds, sorts, draws, and replays
/// the world-space <see cref="Graphics.Draw"/> commands. 3D cameras are drawn by <see cref="Renderer3D"/>, which gathers
/// once per frame if any 3D camera exists.
/// </summary>
/// <remarks>
/// Game hooks (<see cref="RenderPipeline"/>) run at each <see cref="RenderStage"/> of every camera, and game kinds
/// (<see cref="Renderable2D"/>) sort with the built-in ones. Cameras with a <see cref="RenderTarget"/> come first and draw off-screen (each target is cleared once per frame
/// before its first camera). A camera with an active <see cref="PostProcess"/> draws into an HDR buffer that
/// <see cref="PostProcessor"/> then resolves into the camera's output.
/// </remarks>
internal sealed class RenderSystem(Cameras cameras, Draw draw, IReadOnlyList<RenderableKind> kinds, Renderer3D? renderer3D,
    Window window, WindowConfig config, RenderTargets targets, PostProcessor post, RenderPipeline pipeline,
    RenderProfiler? profiling = null, Batch2D? batch2D = null) : GameSystem
{
    private readonly RenderQueue _queue = new();
    private readonly Batch2D _batch = batch2D ?? new Batch2D();
    private RenderItem[] _visible = new RenderItem[256];
    private CameraView[] _views = new CameraView[4];
    private RenderableKind[] _kinds = [];
    private int[] _clearedTargets = new int[4];
    private int _pipelineVersion = -1;

    protected override void OnAttach()
    {
        _kinds = [];
        foreach (var kind in kinds) AddKind(kind);
        SyncCustomKinds();
        renderer3D?.Attach(App);
    }

    private void AddKind(RenderableKind kind)
    {
        if (_kinds.Length >= 127) throw new InvalidOperationException("At most 127 kinds of 2D renderables can be registered.");
        Array.Resize(ref _kinds, _kinds.Length + 1);
        kind.Id = _kinds.Length - 1;
        _kinds[^1] = kind;
        kind.Attach(App);
    }

    /// <summary>Adds kinds the game registered on <see cref="RenderPipeline"/> since the last frame.</summary>
    private void SyncCustomKinds()
    {
        if (_pipelineVersion == pipeline.Version) return;
        _pipelineVersion = pipeline.Version;
        foreach (var custom in pipeline.Renderables2D)
            if (Array.IndexOf(_kinds, custom) < 0) AddKind(custom);
    }

    protected override void OnUpdate()
    {
        renderer3D?.Shader.Stats.Reset();
        profiling?.BeginFrame(); // M18 phase B: pass timings while the frame profiler is on
        try
        {
            RenderCameras();
        }
        finally
        {
            profiling?.EndFrame();
        }
    }

    private void RenderCameras()
    {
        SyncCustomKinds();
        _queue.Clear();
        foreach (var kind in _kinds)
            kind.Gather(_queue);
        post.BeginFrame();

        var viewCount = cameras.Collect(ref _views);
        BeginMotion(viewCount); // M22 S4: before the 3D kinds gather, so they remember last frame's transforms only when needed
        renderer3D?.EvictContactDepth();
        var gathered3D = false;
        var cleared = 0;
        var background = window.SceneClearColor ?? config.ClearColor;
        for (var v = 0; v < viewCount; v++)
        {
            ref readonly var view = ref _views[v];
            if (view.ViewportWidth <= 0 || view.ViewportHeight <= 0) continue;
            if (view.Is3D)
            {
                if (renderer3D == null) continue;
                if (!gathered3D)
                {
                    renderer3D.Gather();
                    gathered3D = true;
                    UploadMotion();
                    renderer3D.UpdateRayTracing(); // M23b B1: the acceleration structures, once for the world, before any camera
                    renderer3D.PrepareEnvironment(_views.AsSpan(0, viewCount), draw); // M22 S2: the IBL and probe bakes, before any camera
                }
                profiling?.Begin(RenderPassTiming.Shadows);
                renderer3D.RenderShadows(view); // its own atlas passes: before the camera's
                profiling?.End(RenderPassTiming.Shadows);
            }

            // The output: the window, or the camera's target, cleared on its first use this frame by the first pass
            // drawn on it (M19 S8: a load operation, not a pass of its own).
            RenderSurface output;
            Color? firstClear = null;
            if (view.HasTarget)
            {
                if (!targets.TryGet(view.TargetId, out var target)) continue;
                output = RenderSurface.Target(target, target.Width, target.Height);
                if (Array.IndexOf(_clearedTargets, view.TargetId, 0, cleared) < 0)
                {
                    if (cleared == _clearedTargets.Length) Array.Resize(ref _clearedTargets, cleared * 2);
                    _clearedTargets[cleared++] = view.TargetId;
                    firstClear = view.ClearColor ?? background;
                }
            }
            else
            {
                output = RenderSurface.Window(window);
            }

            var settings = default(PostProcess);
            var processed = view.Entity.IsAlive && view.Entity.TryGet(out settings) && post.IsActive(settings, view.Is3D);
            if (!processed && view.Is3D && !view.HasTarget && renderer3D!.NeedsSceneDepth && post.Available)
            {
                // M18: decals read the scene depth, which the window's framebuffer can't give: draw through the buffer
                // with every effect off (Decals.WindowCamerasUsePostBuffer, on by default, turns this off).
                settings = new PostProcess();
                processed = true;
            }
            var drawn = view; // M22 S4: jittered by temporal anti-aliasing (the shadows above and the screen stages keep the camera's own)
            if (processed && post.Begin(output, view.ClearColor ?? background, settings, ref drawn, out var scene, out var temporal))
            {
                DrawAny(drawn, scene, temporal); // its first pass clears the scene buffer
                ScreenStage(RenderStage.BeforePostProcess, view, scene.WithClear(null));
                profiling?.Begin(RenderPassTiming.Post);
                post.End(settings, output.WithClear(firstClear), drawn);
                profiling?.End(RenderPassTiming.Post);
                if (pipeline.HasPasses(RenderStage.AfterPostProcess)) ScreenStage(RenderStage.AfterPostProcess, view, output);
                if (view.Is3D) renderer3D!.DrawRayTracingDebug(view, output, _batch); // M23b B1: YETI_DEBUG_RT_VIEW
                if (view.Is3D) renderer3D!.DrawVariableRateDebug(view, output, _batch); // M23b B4: YETI_DEBUG_VRS_VIEW
                continue;
            }
            DrawAny(view, output.WithClear(firstClear));
            ScreenStage(RenderStage.BeforePostProcess, view, output);
            ScreenStage(RenderStage.AfterPostProcess, view, output);
            if (view.Is3D) renderer3D!.DrawRayTracingDebug(view, output, _batch);
            if (view.Is3D) renderer3D!.DrawVariableRateDebug(view, output, _batch);
        }
    }

    private void DrawAny(in CameraView view, in RenderSurface surface, in TemporalFrame temporal = default)
    {
        profiling?.Begin(RenderPassTiming.Scene);
        if (view.Is3D) renderer3D!.DrawView(view, surface, draw, temporal);
        else DrawView(view, surface);
        profiling?.End(RenderPassTiming.Scene);
    }

    /// <summary>
    /// M22 S4: starts the motion vectors' frame, active when some 3D camera runs temporal anti-aliasing or screen-space
    /// reflections (otherwise the kinds skip their per-entity history: no cost while both are off).
    /// </summary>
    private void BeginMotion(int viewCount)
    {
        if (post.Motion is not { } motion) return;
        var active = false;
        for (var v = 0; v < viewCount && !active; v++)
        {
            ref readonly var view = ref _views[v];
            if (view.Is3D && view.Entity.IsAlive && view.Entity.TryGet<PostProcess>(out var p)) active = post.WantsMotion(p);
        }
        motion.BeginFrame(active);
        if (!active) return;
        // Each such camera's view goes into the motion data first (its last view-projection, its reflections).
        for (var v = 0; v < viewCount; v++)
        {
            ref readonly var view = ref _views[v];
            if (view.Is3D && view.Entity.IsAlive && view.Entity.TryGet<PostProcess>(out var p) && post.WantsMotion(p)) post.PrepareTemporal(p, view);
        }
    }

    /// <summary>M22 S4: after the 3D gather (which adds the moved draws' last matrices), uploads the frame's motion data, outside any pass.</summary>
    private void UploadMotion()
    {
        if (post.Motion is { Active: true } motion && GpuInterop.HasDevice && GpuInterop.Commands(GpuInterop.Device) is { } cmd)
            motion.Upload(cmd, GpuInterop.Device);
    }

    /// <summary>Runs the game's hooks for a screen-space stage, clipped to the camera's viewport.</summary>
    private void ScreenStage(RenderStage stage, in CameraView view, in RenderSurface surface)
    {
        if (!pipeline.HasPasses(stage)) return;
        // One 2D section on the surface (M19 S6: Batch2D on the device), clipped to the camera's viewport.
        _batch.Begin(Batch2D.ForSurface(surface));
        if (!view.FullWindow) _batch.SetScissor(surface.GlRect(view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight));
        var pass = pipeline.Pass;
        pass.BeginScreen(view, surface, stage);
        try
        {
            pipeline.RunPasses(stage, pass); // logs a throwing hook and goes on
        }
        finally
        {
            pass.End();
            _batch.End();
        }
    }

    private void DrawView(in CameraView view, in RenderSurface surface)
    {
        // The camera's 2D section (M19 S6): raylib's BeginScissorMode, clear rectangle and BeginMode2D, on Batch2D.
        _batch.Begin(Batch2D.ForSurface(surface));
        if (!view.FullWindow) _batch.SetScissor(surface.GlRect(view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight));
        if (view.ClearColor is { } clear)
            Shapes2D.Rectangle(_batch, view.ViewportX, view.ViewportY, view.ViewportWidth, view.ViewportHeight, clear);
        if (!view.IsScreen) _batch.SetModelview(RlMath.CameraMatrix2D(view.Offset, view.Target, view.Rotation * (180f / MathF.PI), view.Zoom));

        view.WorldBounds(out var min, out var max);
        var pass = pipeline.Pass;
        pass.Begin2D(view, surface, min, max, RenderStage.BeforeScene);
        try
        {
            DrawScene2D(view, pass, min, max);
        }
        finally
        {
            // A throwing custom renderable mustn't leave the pass active or the section open for the next camera.
            pass.End();
            _batch.End();
        }
    }

    /// <summary>The 2D cull test: the item's layer is in <paramref name="layerMask"/> and its bounds touch the view's world bounds.</summary>
    internal static bool IsVisible(in RenderItem item, uint layerMask, Vector2 min, Vector2 max) =>
        (item.LayerBit & layerMask) != 0
        && !(item.Max.X < min.X || item.Min.X > max.X || item.Max.Y < min.Y || item.Min.Y > max.Y);

    private void DrawScene2D(in CameraView view, RenderPass pass, Vector2 min, Vector2 max)
    {
        pipeline.RunPasses(RenderStage.BeforeScene, pass);

        // Cull.
        var items = _queue.Items;
        if (_visible.Length < items.Length) _visible = new RenderItem[Math.Max(items.Length, _visible.Length * 2)];
        var count = 0;
        foreach (ref readonly var item in items)
        {
            if (IsVisible(item, view.LayerMask, min, max)) _visible[count++] = item;
        }

        // Sort and draw runs of the same kind.
        var context = new RenderContext(min, max, App.Time.Elapsed);
        var visible = _visible.AsSpan(0, count);
        visible.Sort(new RenderItemComparer());
        var start = 0;
        for (var i = 1; i <= count; i++)
        {
            if (i < count && visible[i].Kind == visible[start].Kind) continue;
            _kinds[visible[start].Kind].Draw(visible[start..i], context);
            start = i;
        }

        draw.Execute();
        pipeline.RunPasses(RenderStage.AfterScene, pass);
    }
}

/// <summary>Replays <see cref="Draw.Screen"/> in <see cref="Phase.RenderUI"/>, unless <see cref="Draw.SuppressScreen"/> is set.</summary>
internal sealed class ScreenDrawSystem(Draw draw, Batch2D batch, Window window) : GameSystem
{
    protected override void OnUpdate()
    {
        if (draw.SuppressScreen || draw.Screen.Count == 0) return;
        batch.Begin(Batch2D.ForSurface(RenderSurface.Window(window)));
        try
        {
            draw.Screen.Execute();
        }
        finally
        {
            batch.End();
        }
    }
}
