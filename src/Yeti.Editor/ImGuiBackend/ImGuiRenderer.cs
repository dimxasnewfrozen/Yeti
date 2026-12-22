// The vertex and fragment shaders are raylib 6.0's default shader (rlgl.h), so ImGui draws exactly as it did through
// rlImGui-cs and rlgl. Copyright (c) 2014-2026 Ramon Santamaria (@raysan5), zlib/libpng license (see Batch2D.cs for
// the full notice). The scissor arithmetic follows rlImGui-cs 3.2.0's EnableScissor (Copyright (c) 2021 Jeffery
// Myers, zlib license). Altered from the originals: translated to Yeti's GPU device.

using System.Numerics;
using System.Runtime.InteropServices;
using ImGuiNET;
using Yeti.Backend;
using Yeti.Graphics;

namespace Yeti.Editor;

/// <summary>One ImGui draw command as <see cref="ImGuiRenderer"/> reads it.</summary>
/// <param name="ClipRect">The clip rectangle (min x, min y, max x, max y) in display coordinates.</param>
/// <param name="TextureId">
/// The texture: a <see cref="GpuTexture"/> value (<see cref="ImGuiRenderer.TextureId"/>), 0 for white. For a
/// <paramref name="Callback"/>, the callback pointer instead.
/// </param>
/// <param name="VertexOffset">The first vertex of the command in its list (ImGui's <c>VtxOffset</c>).</param>
/// <param name="IndexOffset">The first index of the command in its list.</param>
/// <param name="ElementCount">Indices to draw.</param>
/// <param name="Callback">A user callback instead of triangles (the renderer skips it).</param>
internal readonly record struct ImGuiDrawCommand(Vector4 ClipRect, nint TextureId, int VertexOffset, int IndexOffset, int ElementCount, bool Callback = false);

/// <summary>A frame's ImGui draw data as <see cref="ImGuiRenderer"/> reads it (ImGui's own, or a test's).</summary>
internal interface IImGuiDrawData
{
    /// <summary>The top-left of the display, in display coordinates.</summary>
    Vector2 DisplayPos { get; }

    /// <summary>The display size, in display coordinates (logical pixels).</summary>
    Vector2 DisplaySize { get; }

    /// <summary>Framebuffer pixels per display unit.</summary>
    Vector2 FramebufferScale { get; }

    /// <summary>The number of draw lists.</summary>
    int ListCount { get; }

    /// <summary>The vertices of list <paramref name="list"/>, <see cref="ImGuiRenderer.VertexSize"/> bytes each (ImGui's <c>ImDrawVert</c>).</summary>
    ReadOnlySpan<byte> Vertices(int list);

    /// <summary>The 16-bit indices of list <paramref name="list"/>.</summary>
    ReadOnlySpan<ushort> Indices(int list);

    /// <summary>The number of commands in list <paramref name="list"/>.</summary>
    int CommandCount(int list);

    /// <summary>Command <paramref name="index"/> of list <paramref name="list"/>.</summary>
    ImGuiDrawCommand Command(int list, int index);
}

/// <summary>
/// Draws Dear ImGui on Yeti's GPU device (docs/design/backend-abstraction.md 4.4, D-073; replaces rlImGui-cs's
/// renderer): the font atlas is an RGBA8 texture; each frame every vertex and index goes into one
/// <see cref="ICommandList.Transient"/> slice each; one pipeline (raylib's default shader, alpha blending, no depth, no
/// culling); and each draw command gets a scissor (its clip rectangle × the framebuffer scale), its texture and a
/// <see cref="ICommandList.DrawIndexed"/>. Main thread only; allocation-free once warmed up.
/// </summary>
/// <remarks>
/// <para><b>Textures.</b> An <c>ImTextureID</c> is a <see cref="GpuTexture"/> handle's value (<see cref="TextureId"/>):
/// code that shows a texture in ImGui passes the device handle, never a backend id. 0 draws with the white texture,
/// as rlgl's "no texture" did.</para>
/// <para><b>Parity with rlImGui.</b> The vertices go to the GPU as ImGui made them (rlImGui's colour round trip through
/// floats returns every byte unchanged), with the same shader, projection, blend mode and scissor arithmetic, so the
/// triangles rasterize to the same pixels; only the draw calls are indexed instead of rlgl's expanded triangles.</para>
/// </remarks>
internal sealed class ImGuiRenderer : IDisposable
{
    /// <summary>The size of ImGui's <c>ImDrawVert</c>: position (2 floats), uv (2 floats), colour (RGBA8).</summary>
    public const int VertexSize = 20;

    private const string Vertex = """
        #version 330
        in vec3 vertexPosition;
        in vec2 vertexTexCoord;
        in vec4 vertexColor;
        out vec2 fragTexCoord;
        out vec4 fragColor;
        uniform mat4 mvp;
        void main()
        {
            fragTexCoord = vertexTexCoord;
            fragColor = vertexColor;
            gl_Position = mvp*vec4(vertexPosition, 1.0);
        }
        """;

    private const string Fragment = """
        #version 330
        in vec2 fragTexCoord;
        in vec4 fragColor;
        out vec4 finalColor;
        uniform sampler2D texture0;
        uniform vec4 colDiffuse;
        void main()
        {
            vec4 texelColor = texture(texture0, fragTexCoord);
            finalColor = texelColor*colDiffuse*fragColor;
        }
        """;

    /// <summary>
    /// <c>ImDrawVert</c> as it is: the 2D position feeds the shader's vec3 input (z reads 0), uv, and the colour as
    /// normalized bytes (ImGui packs R in the low byte, so the bytes are R, G, B, A in memory).
    /// </summary>
    internal static readonly VertexLayout Layout = new(new VertexStream(VertexSize, false,
        new VertexAttribute(AttributeLocations.Position, VertexFormat.Float2, 0),
        new VertexAttribute(AttributeLocations.TexCoord, VertexFormat.Float2, 8),
        new VertexAttribute(AttributeLocations.Color, VertexFormat.UByte4Norm, 16)));

    /// <summary>ImGui's <c>ImDrawCallback_ResetRenderState</c>.</summary>
    private const nint ResetRenderState = -8;

    private readonly IGpuDevice _device;
    private readonly GpuProgram _program;
    private readonly int _mvp, _colDiffuse;
    private readonly TextureBinding[] _binding = new TextureBinding[1];
    private readonly BufferSlice[] _vertexSlice = new BufferSlice[1];
    private readonly ImGuiDrawDataView _view = new();
    private int[] _vertexBase = new int[16], _indexBase = new int[16];
    private GpuPipeline _pipeline;
    private TargetFormats _formats;
    private int _samples = -1;
    private bool _pipelineV2;

    // M23b B5b: the v2 path on the native full tier: the list this render draws through (null: v1), the twin's records.
    private ICommandListV2? _list;
    private RecordArena? _arena;
    private byte[] _record = [];
    private readonly HeapUse[] _use = new HeapUse[1];
    private Vector4 _flip;

    /// <summary><c>YETI_DEBUG_NO_V2_EDITOR=1</c> keeps the editor's ImGui and asset-preview programs on the v1 path on the native device (M23b B5b, A/B runs).</summary>
    public const string NoV2Variable = "YETI_DEBUG_NO_V2_EDITOR";

    /// <summary>Creates the renderer on <paramref name="device"/>, compiling its shader.</summary>
    public ImGuiRenderer(IGpuDevice device)
    {
        _device = device;
        _program = GpuProgram.Compile(device, Vertex, Fragment, "", "imgui", out var log)
            ?? throw new InvalidOperationException("The ImGui shader failed to compile: " + log);
        _mvp = _program.Find("mvp", UniformType.Mat4);
        _colDiffuse = _program.Find("colDiffuse", UniformType.Vec4);
        AttachTwin(device, _program);
    }

    /// <summary>Draw calls made through the v2 twin (tests and stats).</summary>
    public int V2DrawCalls { get; private set; }

    /// <summary>
    /// M23b B5b: on the native full tier the ImGui program draws through a v2 twin: its text is raylib's default shader,
    /// Batch2D's, so the twin is Batch2D's default program's (its record family, generated from the same v1 text), and
    /// each texture's draws take one record (the projection, the colour and the texture's combined heap slot). Nothing on
    /// other tiers or with <see cref="NoV2Variable"/>; a twin that fails to compile leaves the program on v1.
    /// </summary>
    private static void AttachTwin(IGpuDevice device, GpuProgram program)
    {
        if (device is not IGpuDevice2 { Caps2.IsFull: true } device2 || LitInterface2.V2Off(NoV2Variable)) return;
        var family = Batch2D.DefaultFamily;
        var result = device2.CreateShader2(new ShaderDesc2(Batch2D.DefaultVertex2, Batch2D.DefaultFragment2, "imgui (v2)", LitInterface2.Defines("", false),
            family.Include));
        if (result.Ok) program.V2 = new V2Twin(result.Shader, V2ProgramKind.Plain, false, program, "", family);
    }

    /// <summary>The font atlas texture (null until <see cref="SetFontAtlas"/>).</summary>
    public GpuTexture FontAtlas { get; private set; }

    /// <summary>Draw calls issued so far (for tests and stats).</summary>
    public int DrawCalls { get; private set; }

    /// <summary>The <c>ImTextureID</c> that shows <paramref name="texture"/> in ImGui.</summary>
    public static nint TextureId(GpuTexture texture) => (nint)texture.Value;

    /// <summary>The device texture an <c>ImTextureID</c> stands for (null for 0).</summary>
    public static GpuTexture TextureOf(nint id) => new((uint)id);

    /// <summary>
    /// Replaces the font atlas with <paramref name="width"/>×<paramref name="height"/> RGBA8 <paramref name="pixels"/>
    /// (nearest, repeat: what raylib's <c>LoadTextureFromImage</c> gave rlImGui) and returns its <c>ImTextureID</c>.
    /// The old atlas is destroyed (after the frames using it). Uploads through the frame's command list inside a
    /// frame (outside passes), at load time otherwise.
    /// </summary>
    public nint SetFontAtlas(int width, int height, ReadOnlySpan<byte> pixels)
    {
        if (!FontAtlas.IsNull) _device.Destroy(FontAtlas);
        FontAtlas = _device.CreateTexture(new TextureDesc(width, height, TextureFormat.Rgba8, TextureUsage.Sampled, Name: "imgui font atlas"));
        _device.SetTextureSampler(FontAtlas, new SamplerDesc(Filter.Nearest, Filter.Nearest));
        var region = new TextureRegion(0, 0, width, height);
        if (_device.FrameCommands is { } cmd) cmd.UpdateTexture(FontAtlas, region, pixels);
        else _device.UploadTexture(FontAtlas, region, pixels);
        return TextureId(FontAtlas);
    }

    /// <summary>Builds ImGui's font atlas (the current context's fonts), uploads it and gives ImGui its id.</summary>
    public unsafe void RebuildFontAtlas()
    {
        var fonts = ImGui.GetIO().Fonts;
        fonts.GetTexDataAsRGBA32(out byte* pixels, out var width, out var height, out var bytesPerPixel);
        fonts.SetTexID(SetFontAtlas(width, height, new ReadOnlySpan<byte>(pixels, width * height * bytesPerPixel)));
    }

    /// <summary>
    /// The scissor for a clip rectangle, in GL window coordinates (bottom-left origin) of the framebuffer: rlImGui's
    /// arithmetic, including where it truncates, so the same pixels are cut.
    /// </summary>
    public static RectI Scissor(Vector4 clip, Vector2 displayPos, Vector2 displaySize, Vector2 scale)
    {
        var x = clip.X - displayPos.X;
        var y = clip.Y - displayPos.Y;
        var width = clip.Z - clip.X; // rlImGui subtracted the display position here too (wrong unless it is 0, as it always is without viewports)
        var height = clip.W - clip.Y;
        return new RectI((int)(x * scale.X), (int)((displaySize.Y - (int)(y + height)) * scale.Y), (int)(width * scale.X), (int)(height * scale.Y));
    }

    /// <summary>
    /// raylib's 2D projection for the display (rlOrtho, so the x and y terms are the floats raylib computed), with
    /// the depth range -1..1 so the shader's z of 0 lands mid-range.
    /// </summary>
    /// <remarks><paramref name="flipY"/> (M23 A6b): for a window drawn like an off-screen target (the native backend's), row 0 at the top.</remarks>
    public static Matrix4x4 Projection(Vector2 displayPos, Vector2 displaySize, bool flipY = false)
    {
        var ortho = flipY
            ? RlMath.Ortho(displayPos.X, displayPos.X + displaySize.X, displayPos.Y, displayPos.Y + displaySize.Y, -1.0, 1.0)
            : RlMath.Ortho(displayPos.X, displayPos.X + displaySize.X, displayPos.Y + displaySize.Y, displayPos.Y, -1.0, 1.0);
        return RlMath.Multiply(RlMatrix.Identity, RlMath.Multiply(RlMatrix.Identity, ortho)).ToNumerics();
    }

    /// <summary>Draws ImGui's draw data (after <c>ImGui.Render</c>) into the open pass <paramref name="pass"/> on <paramref name="cmd"/>.</summary>
    public void Render(ImDrawDataPtr data, ICommandList cmd, in RenderPassDesc pass, in RectI viewport)
    {
        _view.Data = data;
        Render(_view, cmd, pass, viewport);
    }

    /// <summary>Draws <paramref name="data"/> into the open pass <paramref name="pass"/> on <paramref name="cmd"/>.</summary>
    internal void Render(IImGuiDrawData data, ICommandList cmd, in RenderPassDesc pass, in RectI viewport)
    {
        var lists = data.ListCount;
        if (lists == 0 || data.DisplaySize.X <= 0 || data.DisplaySize.Y <= 0) return;
        if (_vertexBase.Length < lists)
        {
            _vertexBase = new int[Math.Max(lists, _vertexBase.Length * 2)];
            _indexBase = new int[_vertexBase.Length];
        }
        int vertices = 0, indices = 0;
        for (var l = 0; l < lists; l++)
        {
            _vertexBase[l] = vertices;
            _indexBase[l] = indices;
            vertices += data.Vertices(l).Length / VertexSize;
            indices += data.Indices(l).Length;
        }
        if (vertices == 0 || indices == 0) return;

        // Every list's vertices and indices into one transient slice each.
        _vertexSlice[0] = cmd.Transient(vertices * VertexSize, BufferUsage.Vertex, out var vertexBytes);
        var indexSlice = cmd.Transient(indices * sizeof(ushort), BufferUsage.Index, out var indexBytes);
        var indexData = MemoryMarshal.Cast<byte, ushort>(indexBytes);
        for (var l = 0; l < lists; l++)
        {
            data.Vertices(l).CopyTo(vertexBytes[(_vertexBase[l] * VertexSize)..]);
            data.Indices(l).CopyTo(indexData[_indexBase[l]..]);
        }

        var pos = data.DisplayPos;
        var size = data.DisplaySize;
        var scale = data.FramebufferScale;
        _list = _program.V2 != null && cmd is ICommandListV2 { DrawsV2: true } list ? list : null;
        // yetiFragCoord counts the window's rows from its bottom (the record's row flip, as Batch2D writes it).
        _flip = pass.IsSwapchain ? new Vector4(-1f, viewport.Y + viewport.Height, 0f, 0f) : new Vector4(1f, 0f, 0f, 0f);
        SetupState(cmd, pass, viewport, indexSlice, pos, size);
        RectI? scissor = null;
        var texture = default(GpuTexture);
        var bound = false;
        for (var l = 0; l < lists; l++)
        {
            var count = data.CommandCount(l);
            for (var i = 0; i < count; i++)
            {
                var c = data.Command(l, i);
                if (c.Callback)
                {
                    // User callbacks aren't run (the editor adds none); a reset restores the renderer's state.
                    if (c.TextureId == ResetRenderState)
                    {
                        SetupState(cmd, pass, viewport, indexSlice, pos, size);
                        scissor = null;
                        bound = false;
                    }
                    continue;
                }
                if (c.ElementCount <= 0) continue;
                var rect = Scissor(c.ClipRect, pos, size, scale);
                if (rect.Width <= 0 || rect.Height <= 0) continue; // nothing visible (and GL rejects negative sizes)
                if (_device.Conventions.WindowFlipY) rect = rect with { Y = viewport.Height - rect.Y - rect.Height }; // the same rows, from the top (A6b)
                if (scissor != rect)
                {
                    cmd.SetScissor(rect);
                    scissor = rect;
                }
                var t = c.TextureId == 0 ? _device.White : TextureOf(c.TextureId);
                if (!bound || t != texture)
                {
                    if (_list != null) RecordV2(cmd, _list, t);
                    else
                    {
                        _binding[0] = new TextureBinding(TextureUnits.Albedo, t);
                        cmd.BindTextures(_binding);
                    }
                    texture = t;
                    bound = true;
                }
                cmd.DrawIndexed(c.ElementCount, 1, _indexBase[l] + c.IndexOffset, _vertexBase[l] + c.VertexOffset);
                DrawCalls++;
                if (_list != null) V2DrawCalls++;
            }
        }
        cmd.SetScissor(null);
    }

    private void SetupState(ICommandList cmd, in RenderPassDesc pass, in RectI viewport, BufferSlice indexSlice, Vector2 pos, Vector2 size)
    {
        var formats = Batch2D.Formats(_device, pass, out var samples);
        var v2 = _list != null;
        if (_pipeline.IsNull || formats != _formats || samples != _samples || v2 != _pipelineV2)
        {
            // M23b B5b: the twin's pipeline is the v1 one with its shader, and raylib's winding as the device's v2 front face
            // sees it (as Batch2D's twin; nothing is culled either way).
            _pipeline = v2
                ? _list!.Device2.GetPipeline2(new PipelineDesc(_program.V2!.Shader, Layout, Primitive.Triangles, BlendState.Alpha, DepthState.None,
                    CullMode.None, false, ColorMask.All, formats, samples))
                : _device.GetPipeline(new PipelineDesc(_program.Handle, Layout, Primitive.Triangles, BlendState.Alpha, DepthState.None,
                    CullMode.None, true, ColorMask.All, formats, samples));
            _formats = formats;
            _samples = samples;
            _pipelineV2 = v2;
        }
        cmd.SetViewport(viewport);
        cmd.BindPipeline(_pipeline);
        cmd.BindVertexBuffers(0, _vertexSlice);
        cmd.BindIndexBuffer(indexSlice, IndexFormat.UInt16);
        var w = _program.Begin();
        w.Set(_mvp, Projection(pos, size, _device.Conventions.WindowFlipY));
        w.Set(_colDiffuse, new Vector4(1f, 1f, 1f, 1f));
        if (v2) _ = w.Done(); // the values stay in the block, which each record copies
        else cmd.PushUniforms(w.Done());
    }

    /// <summary>
    /// The v2 path's record for the draws of <paramref name="texture"/> (M23b B5b): the block's projection and colour, the
    /// row flip, the texture's combined heap slot; declared to the graph, which orders the pass after the texture's writers
    /// (the scene view and the asset preview are drawn in the same frame).
    /// </summary>
    private void RecordV2(ICommandList cmd, ICommandListV2 list, GpuTexture texture)
    {
        var twin = _program.V2!;
        var layout = twin.DrawInterface.Layout;
        var device2 = list.Device2;
        _arena ??= new RecordArena(layout.Size, BatchInterface2.RecordsPerSlice);
        if (_record.Length != layout.Size) _record = new byte[layout.Size];
        var record = _record.AsSpan();
        record.Clear();
        twin.Draw.Copy(_program.Block, record);
        MemoryMarshal.Write(record[layout.OffsetOf("yetiFragCoordFlip")..], in _flip);
        MemoryMarshal.Write(record[layout.OffsetOf("yetiTextures")..], (int)device2.CombinedHeapIndexOf(texture).Value); // texture0: slot 0
        _use[0] = HeapUse.Sampled(texture);
        list.UseHeap(_use);
        list.SetDrawRecord(_arena.Write(cmd, device2, _device.Frame, record).Slice);
    }

    /// <summary>Destroys the font atlas and the shader (after the frames using them).</summary>
    public void Dispose()
    {
        if (!FontAtlas.IsNull) _device.Destroy(FontAtlas);
        FontAtlas = default;
        _program.Release();
    }

    /// <summary>ImGui's draw data seen through <see cref="IImGuiDrawData"/> (one instance, re-pointed each frame).</summary>
    private sealed unsafe class ImGuiDrawDataView : IImGuiDrawData
    {
        public ImDrawDataPtr Data;

        public Vector2 DisplayPos => Data.DisplayPos;

        public Vector2 DisplaySize => Data.DisplaySize;

        public Vector2 FramebufferScale => Data.FramebufferScale;

        public int ListCount => Data.CmdListsCount;

        public ReadOnlySpan<byte> Vertices(int list)
        {
            var v = Data.CmdLists[list].VtxBuffer;
            return new ReadOnlySpan<byte>((void*)v.Data, v.Size * VertexSize);
        }

        public ReadOnlySpan<ushort> Indices(int list)
        {
            var i = Data.CmdLists[list].IdxBuffer;
            return new ReadOnlySpan<ushort>((void*)i.Data, i.Size);
        }

        public int CommandCount(int list) => Data.CmdLists[list].CmdBuffer.Size;

        public ImGuiDrawCommand Command(int list, int index)
        {
            var c = Data.CmdLists[list].CmdBuffer[index];
            var callback = c.UserCallback != IntPtr.Zero;
            return new ImGuiDrawCommand(c.ClipRect, callback ? c.UserCallback : c.TextureId, (int)c.VtxOffset, (int)c.IdxOffset, (int)c.ElemCount, callback);
        }
    }
}
