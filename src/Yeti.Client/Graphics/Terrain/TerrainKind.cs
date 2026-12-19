using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Raylib_cs;
using Yeti.Assets;
using Yeti.Backend;
using Yeti.Terrains;
using Yeti.Transforms;
using GlSamplers = Yeti.Backend.Raylib.GlSamplers;
using RlMaterial = Raylib_cs.Material;
using RlShader = Raylib_cs.Shader;

namespace Yeti.Graphics;

/// <summary>
/// Draws <see cref="Terrain"/>s (M18): one item per chunk, so the 3D renderer culls chunks against the camera and every
/// shadow tile on their own. Chunks share one vertex grid and one index buffer per chunk size (every level and seam
/// variant, see <see cref="TerrainLod"/>); heights come from a float texture read in the vertex shader, so an edit only
/// re-uploads the changed chunks' texels. The surface shader includes the engine's lighting, so terrains get every
/// light, the cascades, local shadows and fog. Allocates nothing per frame once its buffers have grown.
/// </summary>
internal sealed unsafe class TerrainKind : RenderableKind3D<TerrainKind.Item>
{
    internal struct Item
    {
        public int Terrain;
        public int Chunk;
    }

    private const int UniformFloat = 0, UniformVec2 = 1, UniformVec3 = 2, UniformVec4 = 3, UniformInt = 4, GlFloat = 0x1406;

    // Texture units: heights, two splat planes, eight albedo maps (3..10); with at most 4 layers the normal maps take 7..10.
    private const int HeightUnit = 0, Splat0Unit = 1, Splat1Unit = 2, AlbedoUnit = 3, NormalUnit = 7, LastUnit = 10;

    private App _app = null!;
    private AssetServer _assets = null!;
    private Textures _textures = null!;
    private Shaders _shaders = null!;
    private Lighting _lighting = null!;
    private RenderPipeline _pipeline = null!;
    private LitShader _lit = null!;
    private Query<Terrain, RenderMatrix> _query = null!;
    private readonly List<TerrainGpu> _terrains = [];
    private TerrainInstance[] _instances = new TerrainInstance[4];
    private int _instanceCount;
    private readonly List<ChunkMesh> _meshes = [];
    private readonly Dictionary<uint, TerrainProgram> _programs = [];
    private readonly Dictionary<int, int> _prepared = []; // layer texture id -> the asset revision its mipmaps were made for
    private RlShader _builtIn, _builtInDepth;
    private int _frame;
    private float[] _heightScratch = [];
    private byte[] _splatScratch = [];
    private readonly Vector4[] _tints = new Vector4[TerrainData.MaxLayers];
    private readonly Vector4[] _params = new Vector4[TerrainData.MaxLayers];

    /// <summary>The settings, shared with the game (a resource).</summary>
    public TerrainRendering Settings { get; init; } = new();

    /// <summary>The GPU copies of terrain data drawn this frame: one per <see cref="TerrainData"/>, shared by every entity using it.</summary>
    internal int TerrainCount => _terrains.Count;

    /// <summary>The terrain entities drawn this frame (each with its own origin, layer and shadow settings).</summary>
    internal int InstanceCount => _instanceCount;

    /// <summary>Tests: keep GPU copies without creating or uploading GL objects (no window).</summary>
    internal bool SkipGpu { get; init; }

    /// <summary>The origin of instance <paramref name="index"/> this frame (tests).</summary>
    internal Vector3 InstanceOrigin(int index) => _instances[index].Origin;

    /// <summary>Whether instances <paramref name="a"/> and <paramref name="b"/> share one GPU copy (tests).</summary>
    internal bool SharesGpu(int a, int b) => ReferenceEquals(_instances[a].Gpu, _instances[b].Gpu);

    /// <summary>One terrain entity this frame: the shared GPU copy of its data, and what is per entity.</summary>
    private struct TerrainInstance
    {
        public TerrainGpu Gpu;
        public Vector3 Origin;
        public int Layer;
        public bool ReceiveShadows, CastShadows;
    }

    /// <summary>The GPU copy of one <see cref="TerrainData"/> (heights, splat, layer textures), keyed by the data.</summary>
    private sealed class TerrainGpu
    {
        public TerrainData Data = null!;
        public int Frame;
        public GpuTexture HeightTexture, Splat0Texture, Splat1Texture; // on the device (S4)
        public uint Height, Splat0, Splat1; // their GL ids, bound by the raylib-era draw below (transitional, S7d)
        public int[] HeightRevisions = [], SplatRevisions = [];
        public int LayersRevision = -1;
        public readonly Texture[] Albedo = new Texture[TerrainData.MaxLayers];
        public readonly Texture[] Normal = new Texture[TerrainData.MaxLayers];
        public readonly string[] AlbedoPath = new string[TerrainData.MaxLayers];
        public readonly string[] NormalPath = new string[TerrainData.MaxLayers];
        public ChunkMesh Mesh = null!;
        public float MinY, MaxY;
    }

    private sealed class ChunkMesh
    {
        public int ChunkSize;
        public TerrainIndexTable Table = null!;
        public GpuBuffer Vertices, Indices; // the chunk grid's position stream and 16-bit indices, on the device (S4)
        public uint Vao; // raylib's VAO over them (transitional, S7d)
    }

    /// <summary>Uniform locations of one terrain program (lit or depth).</summary>
    private sealed class TerrainProgram
    {
        public readonly int View, Projection, Height, Chunk, Origin, Cell, Samples, Splat0, Splat1, LayerTint, LayerParams, LayerCount,
            UseNormals, Blend, SplatScale, SplatSize, BaseColor;
        public readonly int[] Albedo = new int[TerrainData.MaxLayers], Normal = new int[4];

        public TerrainProgram(RlShader s)
        {
            View = Raylib.GetShaderLocation(s, "matView");
            Projection = Raylib.GetShaderLocation(s, "matProjection");
            Height = Raylib.GetShaderLocation(s, "terrainHeight");
            Chunk = Raylib.GetShaderLocation(s, "terrainChunk");
            Origin = Raylib.GetShaderLocation(s, "terrainOrigin");
            Cell = Raylib.GetShaderLocation(s, "terrainCell");
            Samples = Raylib.GetShaderLocation(s, "terrainSamples");
            Splat0 = Raylib.GetShaderLocation(s, "terrainSplat0");
            Splat1 = Raylib.GetShaderLocation(s, "terrainSplat1");
            LayerTint = Raylib.GetShaderLocation(s, "layerTint");
            LayerParams = Raylib.GetShaderLocation(s, "layerParams");
            LayerCount = Raylib.GetShaderLocation(s, "layerCount");
            UseNormals = Raylib.GetShaderLocation(s, "useNormals");
            Blend = Raylib.GetShaderLocation(s, "terrainBlend");
            SplatScale = Raylib.GetShaderLocation(s, "terrainSplatScale");
            SplatSize = Raylib.GetShaderLocation(s, "terrainSplatSize");
            BaseColor = Raylib.GetShaderLocation(s, "terrainBaseColor");
            for (var i = 0; i < Albedo.Length; i++) Albedo[i] = Raylib.GetShaderLocation(s, "layerAlbedo" + i);
            for (var i = 0; i < Normal.Length; i++) Normal[i] = Raylib.GetShaderLocation(s, "layerNormal" + i);
        }
    }

    public override void Attach(App app, LitShader shader)
    {
        _app = app;
        _lit = shader;
        _assets = app.Resources.Get<AssetServer>();
        _textures = app.Resources.Get<Textures>();
        _shaders = app.Resources.Get<Shaders>();
        _lighting = app.Resources.Get<Lighting>();
        _pipeline = app.Resources.Get<RenderPipeline>();
        _query = app.World.Query<Terrain, RenderMatrix>();
    }

    // ---------------------------------------------------------------- gather

    public override void Gather(RenderQueue3D queue)
    {
        ClearPayload();
        _frame++;
        _instanceCount = 0;
        if (Settings.Enabled)
            foreach (var chunk in _query.Chunks)
            {
                var terrains = chunk.Span1;
                var matrices = chunk.Span2;
                for (var i = 0; i < terrains.Length; i++)
                {
                    ref readonly var terrain = ref terrains[i];
                    if (!terrain.Data.TryGet(_assets, out var data)) continue;
                    var gpu = Sync(data);
                    if (gpu == null) continue;
                    // The GPU copy is per data; origin, layer and shadows are per entity, so two entities sharing one
                    // asset draw twice, each at its own corner.
                    if (_instanceCount == _instances.Length) Array.Resize(ref _instances, _instances.Length * 2);
                    _instances[_instanceCount++] = new TerrainInstance
                    {
                        Gpu = gpu,
                        Origin = matrices[i].Value.Translation,
                        Layer = Math.Clamp(terrain.RenderLayer, 0, 31),
                        ReceiveShadows = terrain.ReceiveShadows,
                        CastShadows = terrain.CastShadows,
                    };
                }
            }
        // Free the GPU copies of data no entity draws any more, then add the chunks (payloads name instances by index).
        for (var i = _terrains.Count - 1; i >= 0; i--)
            if (_terrains[i].Frame != _frame) Free(i);
        for (var i = 0; i < _instanceCount; i++)
        {
            ref readonly var instance = ref _instances[i];
            AddChunks(queue, i, instance.Gpu.Data, instance.Origin, instance.Layer, instance.CastShadows);
        }
    }

    /// <summary>
    /// Queues one item per chunk of terrain instance <paramref name="index"/> on <paramref name="layer"/>: an ordinary opaque
    /// item, so the renderer's layer mask, frustum, per-layer distance culling (<see cref="Camera3D.LayerCullDistances"/>)
    /// and decal receiving (<see cref="Decals.ReceiverLayers"/>) apply to each chunk like to any mesh. No GPU work.
    /// </summary>
    internal void AddChunks(RenderQueue3D queue, int index, TerrainData data, Vector3 origin, int layer, bool castShadows)
    {
        var size = data.ChunkWorldSize;
        for (var cz = 0; cz < data.ChunksZ; cz++)
            for (var cx = 0; cx < data.ChunksX; cx++)
            {
                data.GetChunkHeightRange(cx, cz, out var lo, out var hi);
                var center = origin + new Vector3((cx + 0.5f) * size.X, (lo + hi) * 0.5f, (cz + 0.5f) * size.Y);
                var half = new Vector3(size.X * 0.5f, (hi - lo) * 0.5f, size.Y * 0.5f);
                var payload = AddPayload(new Item { Terrain = index, Chunk = cz * data.ChunksX + cx });
                queue.Add(Id, payload, layer, (ulong)(uint)index << 32 | (uint)payload, false, center, half.Length(), castShadows);
            }
    }

    /// <summary>Finds or creates the GPU copy of <paramref name="data"/> and uploads what changed. Null if it can't draw.</summary>
    private TerrainGpu? Sync(TerrainData data)
    {
        TerrainGpu? gpu = null;
        foreach (var t in _terrains)
            if (ReferenceEquals(t.Data, data)) { gpu = t; break; }
        if (gpu != null && gpu.Frame == _frame) return gpu; // another entity already synced this data this frame
        if (gpu == null)
        {
            if (SkipGpu) gpu = new TerrainGpu { Data = data };
            else
            {
                if (!EnsureShaders()) return null;
                gpu = Create(data);
                if (gpu == null) return null;
            }
            _terrains.Add(gpu);
        }
        gpu.Frame = _frame;
        data.GetHeightRange(out gpu.MinY, out gpu.MaxY);
        if (!SkipGpu) Upload(gpu);
        return gpu;
    }

    private TerrainGpu? Create(TerrainData data)
    {
        var mesh = MeshFor(data.ChunkSize);
        var gpu = new TerrainGpu
        {
            Data = data,
            Mesh = mesh,
            HeightRevisions = new int[data.ChunksX * data.ChunksZ],
            SplatRevisions = new int[data.ChunksX * data.ChunksZ],
        };
        Array.Fill(gpu.HeightRevisions, -1);
        Array.Fill(gpu.SplatRevisions, -1);
        // Heights (R32F) and the two splat maps (RGBA8), sampled bilinear and clamped.
        var sampler = SamplerDesc.ClampedLinear;
        gpu.HeightTexture = GpuInterop.CreateTexture(data.SamplesX, data.SamplesZ, TextureFormat.R32F,
            MemoryMarshal.AsBytes(data.Heights[..(data.SamplesX * data.SamplesZ)]), sampler, name: "terrain heights");
        gpu.Height = GpuInterop.GlId(gpu.HeightTexture);
        var plane = data.SplatWidth * data.SplatDepth * 4;
        var splat = data.Splat;
        gpu.Splat0Texture = GpuInterop.CreateTexture(data.SplatWidth, data.SplatDepth, TextureFormat.Rgba8, splat[..plane], sampler, name: "terrain splat 0");
        gpu.Splat1Texture = GpuInterop.CreateTexture(data.SplatWidth, data.SplatDepth, TextureFormat.Rgba8, splat.Slice(plane, plane), sampler, name: "terrain splat 1");
        gpu.Splat0 = GpuInterop.GlId(gpu.Splat0Texture);
        gpu.Splat1 = GpuInterop.GlId(gpu.Splat1Texture);
        // Everything just went up whole.
        for (var cz = 0; cz < data.ChunksZ; cz++)
            for (var cx = 0; cx < data.ChunksX; cx++)
            {
                gpu.HeightRevisions[cz * data.ChunksX + cx] = data.GetChunkHeightRevision(cx, cz);
                gpu.SplatRevisions[cz * data.ChunksX + cx] = data.GetChunkSplatRevision(cx, cz);
            }
        return gpu;
    }

    /// <summary>Re-uploads the texels of chunks whose heights or splat changed, and (re)loads layer textures.</summary>
    private void Upload(TerrainGpu gpu)
    {
        var data = gpu.Data;
        var n = data.ChunkSize;
        for (var cz = 0; cz < data.ChunksZ; cz++)
            for (var cx = 0; cx < data.ChunksX; cx++)
            {
                var c = cz * data.ChunksX + cx;
                var hr = data.GetChunkHeightRevision(cx, cz);
                if (gpu.HeightRevisions[c] != hr)
                {
                    gpu.HeightRevisions[c] = hr;
                    UploadHeights(gpu, cx * n, cz * n, n + 1, n + 1);
                }
                var sr = data.GetChunkSplatRevision(cx, cz);
                if (gpu.SplatRevisions[c] != sr)
                {
                    gpu.SplatRevisions[c] = sr;
                    UploadSplat(gpu, cx, cz);
                }
            }
        if (gpu.LayersRevision != data.LayersRevision)
        {
            gpu.LayersRevision = data.LayersRevision;
            var layers = data.Layers;
            for (var i = 0; i < TerrainData.MaxLayers; i++)
            {
                var albedo = i < layers.Length ? layers[i].Texture ?? "" : "";
                var normal = i < layers.Length ? layers[i].NormalMap ?? "" : "";
                Swap(ref gpu.Albedo[i], ref gpu.AlbedoPath[i], albedo);
                Swap(ref gpu.Normal[i], ref gpu.NormalPath[i], normal);
            }
        }
    }

    private void Swap(ref Texture texture, ref string current, string path)
    {
        if ((current ?? "") == path) return;
        if (texture.IsValid) Release(texture);
        texture = default;
        current = path;
        if (path.Length == 0) return;
        try
        {
            texture = _textures.LoadAsync(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or InvalidOperationException)
        {
            _app.Log.LogWarning("Terrain layer texture '{Path}': {Message}", path, e.Message);
        }
    }

    private void UploadHeights(TerrainGpu gpu, int x, int z, int w, int h)
    {
        var data = gpu.Data;
        w = Math.Min(w, data.SamplesX - x);
        h = Math.Min(h, data.SamplesZ - z);
        if (_heightScratch.Length < w * h) _heightScratch = new float[w * h];
        var heights = data.Heights;
        for (var row = 0; row < h; row++)
            heights.Slice((z + row) * data.SamplesX + x, w).CopyTo(_heightScratch.AsSpan(row * w, w));
        GpuInterop.Upload(gpu.HeightTexture, new TextureRegion(x, z, w, h), MemoryMarshal.AsBytes(_heightScratch.AsSpan(0, w * h)));
    }

    private void UploadSplat(TerrainGpu gpu, int cx, int cz)
    {
        var data = gpu.Data;
        var n = data.ChunkSize;
        var sx = (data.SplatWidth - 1) / (float)(data.SamplesX - 1);
        var sz = (data.SplatDepth - 1) / (float)(data.SamplesZ - 1);
        var x0 = Math.Clamp((int)MathF.Floor(cx * n * sx) - 1, 0, data.SplatWidth - 1);
        var x1 = Math.Clamp((int)MathF.Ceiling((cx + 1) * n * sx) + 1, 0, data.SplatWidth - 1);
        var z0 = Math.Clamp((int)MathF.Floor(cz * n * sz) - 1, 0, data.SplatDepth - 1);
        var z1 = Math.Clamp((int)MathF.Ceiling((cz + 1) * n * sz) + 1, 0, data.SplatDepth - 1);
        int w = x1 - x0 + 1, h = z1 - z0 + 1;
        if (_splatScratch.Length < w * h * 4) _splatScratch = new byte[w * h * 4];
        var splat = data.Splat;
        var plane = data.SplatWidth * data.SplatDepth * 4;
        for (var p = 0; p < 2; p++)
        {
            for (var row = 0; row < h; row++)
                splat.Slice(p * plane + ((z0 + row) * data.SplatWidth + x0) * 4, w * 4).CopyTo(_splatScratch.AsSpan(row * w * 4, w * 4));
            GpuInterop.Upload(p == 0 ? gpu.Splat0Texture : gpu.Splat1Texture, new TextureRegion(x0, z0, w, h), _splatScratch.AsSpan(0, w * h * 4));
        }
    }

    private ChunkMesh MeshFor(int n)
    {
        foreach (var m in _meshes)
            if (m.ChunkSize == n) return m;
        var mesh = new ChunkMesh { ChunkSize = n, Table = TerrainIndexTable.Build(n) };
        var vertices = new float[(n + 1) * (n + 1) * 3];
        for (var z = 0; z <= n; z++)
            for (var x = 0; x <= n; x++)
            {
                var v = (z * (n + 1) + x) * 3;
                vertices[v] = x;
                vertices[v + 2] = z;
            }
        // One position stream and a 16-bit index buffer on the device; raylib's VAO points at them until the terrain
        // draws through the device (S7d).
        var device = GpuInterop.Device;
        mesh.Vertices = device.CreateBuffer(new BufferDesc(vertices.Length * sizeof(float), BufferUsage.Vertex, Name: "terrain chunk"), MemoryMarshal.AsBytes(vertices.AsSpan()));
        mesh.Indices = device.CreateBuffer(new BufferDesc(mesh.Table.Indices.Length * sizeof(ushort), BufferUsage.Index, Name: "terrain chunk indices"),
            MemoryMarshal.AsBytes(mesh.Table.Indices.AsSpan()));
        mesh.Vao = Rlgl.LoadVertexArray();
        Rlgl.EnableVertexArray(mesh.Vao);
        Rlgl.EnableVertexBuffer(GpuInterop.GlId(mesh.Vertices));
        Rlgl.SetVertexAttribute(0, 3, GlFloat, false, 0, 0); // vertexPosition
        Rlgl.EnableVertexAttribute(0);
        Rlgl.EnableVertexBufferElement(GpuInterop.GlId(mesh.Indices));
        Rlgl.DisableVertexArray();
        _meshes.Add(mesh);
        return mesh;
    }

    private bool EnsureShaders()
    {
        if (_builtIn.Id != 0) return _builtIn.Id != Rlgl.GetShaderIdDefault();
        var defines = _lighting.FreezeDefines();
        var vert = LitShader.ReadResource("terrain.vert");
        _builtIn = Raylib.LoadShaderFromMemory(LitShader.Preprocess(vert, defines), LitShader.Preprocess(LitShader.ReadResource("terrain.frag"), defines));
        _builtInDepth = Raylib.LoadShaderFromMemory(LitShader.Preprocess(vert, defines + "#define SHADOW_PASS 1\n"), LitShader.ReadResource("shadow.frag"));
        if (_builtIn.Id == 0 || _builtIn.Id == Rlgl.GetShaderIdDefault())
        {
            _app.Log.LogWarning("The built-in terrain shader failed to compile; terrains aren't drawn.");
            _builtIn = new RlShader { Id = Rlgl.GetShaderIdDefault() };
            return false;
        }
        return true;
    }

    private TerrainProgram Program(RlShader shader)
    {
        if (!_programs.TryGetValue(shader.Id, out var program))
        {
            program = new TerrainProgram(shader);
            _programs[shader.Id] = program;
        }
        return program;
    }

    // ---------------------------------------------------------------- draw

    public override void Draw(ReadOnlySpan<RenderItem3D> run)
    {
        if (run.IsEmpty) return;
        Rlgl.DrawRenderBatchActive();
        var custom = Settings.Shader;
        var lit = custom.IsValid && _lit.TryUse(custom, out var own) ? own : _lit.Use(_builtIn);
        DrawRun(run, lit.Shader, depth: false, lit);
    }

    public override void DrawDepth(ReadOnlySpan<RenderItem3D> run, RlMaterial depth)
    {
        if (run.IsEmpty) return;
        Rlgl.DrawRenderBatchActive();
        var custom = Settings.Shader;
        var shader = custom.IsValid && _shaders.TryGetNative(custom.Id, out _) && _shaders.TryGetShadowNative(custom.Id, out var own) ? own : _builtInDepth;
        if (shader.Id == 0 || shader.Id == Rlgl.GetShaderIdDefault()) return;
        DrawRun(run, shader, depth: true, null);
    }

    private void DrawRun(ReadOnlySpan<RenderItem3D> run, RlShader shader, bool depth, LitProgram? lit)
    {
        var program = Program(shader);
        var camera = _pipeline.Pass.ViewPosition; // the viewing camera's, in shadow passes too: shadows match what is drawn
        var view = Rlgl.GetMatrixModelview();
        var projection = Rlgl.GetMatrixProjection();
        var payloads = Payloads;
        var current = -1;
        TerrainGpu? gpu = null;
        var origin = Vector3.Zero;
        var draws = 0;
        Rlgl.EnableShader(shader.Id);
        if (program.View >= 0) Rlgl.SetUniformMatrix(program.View, view);
        if (program.Projection >= 0) Rlgl.SetUniformMatrix(program.Projection, projection);
        try
        {
            foreach (ref readonly var item in run)
            {
                ref readonly var p = ref payloads[item.Payload];
                if (p.Terrain != current)
                {
                    current = p.Terrain;
                    ref readonly var instance = ref _instances[current];
                    if (!ReferenceEquals(instance.Gpu, gpu))
                    {
                        gpu = instance.Gpu;
                        BindTerrain(program, gpu, depth);
                        Rlgl.EnableVertexArray(gpu.Mesh.Vao);
                    }
                    origin = instance.Origin;
                    Rlgl.SetUniform(program.Origin, &origin, UniformVec3, 1);
                    if (lit != null) lit.SetSurface(0f, false, instance.ReceiveShadows); // SetShaderValue keeps this program bound
                }
                var data = gpu!.Data;
                int cx = p.Chunk % data.ChunksX, cz = p.Chunk / data.ChunksX;
                var (level, mask) = Level(gpu, origin, camera, cx, cz);
                var (offset, count) = gpu.Mesh.Table.Range(level, mask);
                var chunk = new Vector2(cx * data.ChunkSize, cz * data.ChunkSize);
                Rlgl.SetUniform(program.Chunk, &chunk, UniformVec2, 1);
                Rlgl.DrawVertexArrayElements(offset, count, null);
                draws++;
            }
        }
        finally
        {
            Rlgl.DisableVertexArray();
            for (var unit = depth ? HeightUnit : LastUnit; unit >= 0; unit--)
            {
                Rlgl.ActiveTextureSlot(unit);
                Rlgl.DisableTexture();
                if (unit >= AlbedoUnit) GlSamplers.Bind(unit, 0);
            }
            Rlgl.ActiveTextureSlot(0);
            Rlgl.DisableShader();
            _lit.Stats.MeshDraws += draws;
        }
    }

    /// <summary>The level and seam mask of a chunk for a camera (pure; see <see cref="TerrainLod"/>).</summary>
    private (int Level, int Mask) Level(TerrainGpu gpu, Vector3 origin, Vector3 camera, int cx, int cz)
    {
        var data = gpu.Data;
        var size = data.ChunkWorldSize;
        var maxLevel = Math.Clamp(Settings.MaxLod, 0, gpu.Mesh.Table.Levels - 1);
        var baseDistance = MathF.Max(Settings.LodDistance, 1f) * MathF.Max(size.X, size.Y) * 1.001f;
        return TerrainLod.LevelAndMask(camera, origin, size, cx, cz, data.ChunksX, data.ChunksZ, gpu.MinY, gpu.MaxY, baseDistance, maxLevel);
    }

    private void BindTerrain(TerrainProgram program, TerrainGpu gpu, bool depth)
    {
        var data = gpu.Data;
        var cell = data.CellSize;
        var samples = new Vector2(data.SamplesX, data.SamplesZ);
        Rlgl.SetUniform(program.Cell, &cell, UniformVec2, 1);
        Rlgl.SetUniform(program.Samples, &samples, UniformVec2, 1);
        Bind(program.Height, HeightUnit, gpu.Height);
        if (depth) return;

        var layers = data.Layers;
        var count = layers.Length;
        var useNormals = count <= 4 ? 1 : 0;
        Bind(program.Splat0, Splat0Unit, gpu.Splat0);
        Bind(program.Splat1, Splat1Unit, gpu.Splat1);
        var white = Rlgl.GetTextureIdDefault();
        for (var i = 0; i < TerrainData.MaxLayers; i++)
        {
            var hasNormal = false;
            if (i < count)
            {
                ref readonly var l = ref layers[i];
                _tints[i] = new Vector4(l.Tint.R, l.Tint.G, l.Tint.B, l.Tint.A) / 255f;
                var normal = useNormals == 1 && i < 4 && !l.Triplanar ? Ready(gpu.Normal[i]) : 0;
                hasNormal = normal != 0;
                _params[i] = new Vector4(1f / MathF.Max(l.Tiling, 1e-3f), l.Triplanar ? 1f : 0f, hasNormal ? 1f : 0f, 0f);
                if (useNormals == 1 && i < 4) BindTiled(program.Normal[i], NormalUnit + i, hasNormal ? normal : white);
            }
            else
            {
                _tints[i] = Vector4.One;
                _params[i] = new Vector4(0.25f, 0f, 0f, 0f);
            }
            // With normal maps on (at most 4 layers), units 7..10 hold them; the unused albedo samplers 4..7 aren't read.
            if (useNormals == 0 || i < 4)
            {
                var albedo = i < count ? Ready(gpu.Albedo[i]) : 0;
                BindTiled(program.Albedo[i], AlbedoUnit + i, albedo != 0 ? albedo : white);
            }
        }
        fixed (Vector4* t = _tints) Rlgl.SetUniform(program.LayerTint, t, UniformVec4, TerrainData.MaxLayers);
        fixed (Vector4* q = _params) Rlgl.SetUniform(program.LayerParams, q, UniformVec4, TerrainData.MaxLayers);
        Rlgl.SetUniform(program.LayerCount, &count, UniformInt, 1);
        Rlgl.SetUniform(program.UseNormals, &useNormals, UniformInt, 1);
        var blend = MathF.Max(0f, data.BlendSharpness);
        Rlgl.SetUniform(program.Blend, &blend, UniformFloat, 1);
        var splatScale = new Vector2((data.SplatWidth - 1) / (float)(data.SamplesX - 1), (data.SplatDepth - 1) / (float)(data.SamplesZ - 1));
        var splatSize = new Vector2(data.SplatWidth, data.SplatDepth);
        Rlgl.SetUniform(program.SplatScale, &splatScale, UniformVec2, 1);
        Rlgl.SetUniform(program.SplatSize, &splatSize, UniformVec2, 1);
        var b = Settings.BaseColor;
        var baseColor = new Vector3(b.R, b.G, b.B) / 255f;
        Rlgl.SetUniform(program.BaseColor, &baseColor, UniformVec3, 1);
    }

    private static void Bind(int location, int unit, uint texture)
    {
        if (location < 0) return;
        Rlgl.ActiveTextureSlot(unit);
        Rlgl.EnableTexture(texture);
        Rlgl.SetUniform(location, &unit, UniformInt, 1);
    }

    /// <summary>Binds a layer texture with the repeat, trilinear sampler (unbound again after the run).</summary>
    private static void BindTiled(int location, int unit, uint texture)
    {
        if (location < 0) return;
        Bind(location, unit, texture);
        GlSamplers.Bind(unit, GlSamplers.TiledTrilinear);
    }

    /// <summary>
    /// The GL id of a loaded layer texture, 0 while loading. Mipmaps are generated once per texture asset revision (a
    /// reload makes them again); that adds levels to the texture but leaves its own filtering and wrapping alone: the
    /// terrain samples it through a repeat, trilinear sampler object bound to its unit for the draw (<see cref="GlSamplers"/>),
    /// so a game drawing the same texture elsewhere sees no change. Only without sampler objects (contexts older than
    /// GL 3.3) are the texture's own parameters set, which then also apply wherever the game draws it.
    /// </summary>
    private uint Ready(Texture texture)
    {
        if (!texture.IsValid || _textures.GetState(texture) != LoadState.Loaded) return 0;
        var native = _textures.Native(texture.Id);
        if (native.Id == 0) return 0;
        var revision = _assets.GetRevision(texture.Id);
        if (!_prepared.TryGetValue(texture.Id, out var done) || done != revision)
        {
            _prepared[texture.Id] = revision;
            native = _textures.EnsureMipmaps(texture.Id); // a device texture's mip count is fixed: this may replace it
            if (!GlSamplers.Available)
            {
                var handle = _textures.Handle(texture.Id);
                if (!handle.IsNull)
                    GpuInterop.Device.SetTextureSampler(handle, SamplerDesc.TiledTrilinear);
            }
        }
        return native.Id;
    }

    /// <summary>Releases a layer texture and forgets its mipmap state.</summary>
    private void Release(Texture texture)
    {
        _textures.Release(texture);
        if (_textures.GetState(texture) != LoadState.Loaded) _prepared.Remove(texture.Id);
    }

    // ---------------------------------------------------------------- lifetime

    private void Free(int index)
    {
        var gpu = _terrains[index];
        GpuInterop.Destroy(gpu.HeightTexture);
        GpuInterop.Destroy(gpu.Splat0Texture);
        GpuInterop.Destroy(gpu.Splat1Texture);
        for (var i = 0; i < TerrainData.MaxLayers; i++)
        {
            if (gpu.Albedo[i].IsValid) Release(gpu.Albedo[i]);
            if (gpu.Normal[i].IsValid) Release(gpu.Normal[i]);
        }
        _terrains.RemoveAt(index);
    }

    /// <summary>Frees every GPU object (at shutdown, while the window exists).</summary>
    public void Shutdown()
    {
        for (var i = _terrains.Count - 1; i >= 0; i--) Free(i);
        _instanceCount = 0;
        Array.Clear(_instances);
        _prepared.Clear();
        foreach (var m in _meshes)
        {
            Rlgl.UnloadVertexArray(m.Vao);
            GpuInterop.Destroy(m.Vertices);
            GpuInterop.Destroy(m.Indices);
        }
        _meshes.Clear();
        if (_builtIn.Id != 0 && _builtIn.Id != Rlgl.GetShaderIdDefault()) Raylib.UnloadShader(_builtIn);
        if (_builtInDepth.Id != 0 && _builtInDepth.Id != Rlgl.GetShaderIdDefault()) Raylib.UnloadShader(_builtInDepth);
        _builtIn = _builtInDepth = default;
        _programs.Clear();
    }
}
