using System.Text;

namespace Yeti.Import.Fbx;

/// <summary>An open ufbx scene (a <c>yeti_fbx</c> handle): every call checks its result, and strings come back as UTF-8.</summary>
internal sealed unsafe class FbxScene : IDisposable
{
    private nint _handle;

    private FbxScene(nint handle) => _handle = handle;

    /// <exception cref="InvalidDataException">ufbx couldn't load the file (the message says why).</exception>
    /// <exception cref="DllNotFoundException">The native library isn't available for this platform.</exception>
    public static FbxScene Open(ReadOnlySpan<byte> data, FbxImportOptions options)
    {
        CheckAbi();
        var limits = new YetiFbxNative.Limits { MaxMemoryMb = options.MaxMemoryMb, MaxAllocations = 0, NodeDepthLimit = options.MaxNodeDepth };
        var error = new byte[1024];
        nint handle;
        fixed (byte* p = data)
        fixed (byte* e = error)
            handle = YetiFbxNative.Open(p, (nuint)data.Length, &limits, e, error.Length);
        if (handle == 0)
        {
            var message = Encoding.UTF8.GetString(error, 0, Math.Max(0, Array.IndexOf(error, (byte)0))).Trim();
            throw new InvalidDataException($"not a readable FBX file: {(message.Length > 0 ? message : "unknown error")}");
        }
        return new FbxScene(handle);
    }

    private static int _abiChecked;

    private static void CheckAbi()
    {
        if (Volatile.Read(ref _abiChecked) == 1) return;
        var abi = YetiFbxNative.AbiVersion();
        if (abi != YetiFbxNative.Abi)
            throw new InvalidOperationException($"yeti_fbx native library has ABI {abi}; this Yeti.Import.Fbx needs {YetiFbxNative.Abi}. Rebuild it with native/ufbx/build.*.");
        Volatile.Write(ref _abiChecked, 1);
    }

    private nint Handle => _handle != 0 ? _handle : throw new ObjectDisposedException(nameof(FbxScene));

    public void Dispose()
    {
        if (_handle == 0) return;
        YetiFbxNative.Close(_handle);
        _handle = 0;
    }

    public YetiFbxNative.SceneInfo Info()
    {
        YetiFbxNative.SceneInfo info;
        Check(YetiFbxNative.Scene(Handle, &info), "scene");
        return info;
    }

    public YetiFbxNative.Node Node(int index)
    {
        YetiFbxNative.Node node;
        Check(YetiFbxNative.NodeInfo(Handle, index, &node), "node");
        return node;
    }

    public YetiFbxNative.Mesh Mesh(int index)
    {
        YetiFbxNative.Mesh mesh;
        Check(YetiFbxNative.MeshInfo(Handle, index, &mesh), "mesh");
        return mesh;
    }

    public YetiFbxNative.Part Part(int mesh, int part)
    {
        YetiFbxNative.Part info;
        Check(YetiFbxNative.PartInfo(Handle, mesh, part, &info), "mesh part");
        return info;
    }

    public YetiFbxNative.Vertex[] PartVertices(int mesh, int part, int corners)
    {
        var vertices = new YetiFbxNative.Vertex[corners];
        int written;
        fixed (YetiFbxNative.Vertex* v = vertices)
            written = YetiFbxNative.PartVertices(Handle, mesh, part, v, corners);
        if (written < 0) throw new InvalidDataException($"mesh {mesh} part {part}: {LastError("couldn't read its vertices")}");
        return written == corners ? vertices : vertices[..written];
    }

    public (int[] Nodes, float[] InverseBind) SkinJoints(int mesh, int count)
    {
        var nodes = new int[count];
        var matrices = new float[count * 16];
        int written;
        fixed (int* n = nodes)
        fixed (float* m = matrices)
            written = YetiFbxNative.SkinJoints(Handle, mesh, n, m, count);
        if (written != count) throw new InvalidDataException($"mesh {mesh}: couldn't read its skin");
        return (nodes, matrices);
    }

    public YetiFbxNative.Material Material(int index)
    {
        YetiFbxNative.Material material;
        Check(YetiFbxNative.MaterialInfo(Handle, index, &material), "material");
        return material;
    }

    public byte[] TextureContent(int index)
    {
        var size = YetiFbxNative.TextureContent(Handle, index, null, 0);
        if (size <= 0) return [];
        if (size > int.MaxValue) throw new InvalidDataException($"embedded texture {index} is larger than 2 GB");
        var bytes = new byte[size];
        fixed (byte* b = bytes)
            YetiFbxNative.TextureContent(Handle, index, b, size);
        return bytes;
    }

    public int Bake(int anim, double rate, int maxKeys)
    {
        var count = YetiFbxNative.AnimBake(Handle, anim, rate, maxKeys);
        if (count < 0) throw new InvalidDataException($"animation {anim}: {LastError("couldn't be baked")}");
        return count;
    }

    public float BakedDuration() => YetiFbxNative.BakedDuration(Handle);

    public YetiFbxNative.BakedNode BakedNode(int index)
    {
        YetiFbxNative.BakedNode info;
        Check(YetiFbxNative.BakedNodeInfo(Handle, index, &info), "baked node");
        return info;
    }

    /// <summary>Times and values (3 or 4 floats per key) of one baked channel: 0 translation, 1 rotation, 2 scale.</summary>
    public (float[] Times, float[] Values) BakedKeys(int index, int channel, int count)
    {
        var times = new float[count];
        var values = new float[count * (channel == 1 ? 4 : 3)];
        int written;
        fixed (float* t = times)
        fixed (float* v = values)
            written = YetiFbxNative.BakedKeys(Handle, index, channel, t, v, count);
        if (written != count) throw new InvalidDataException("couldn't read baked animation keys");
        return (times, values);
    }

    public string NodeName(int index) => ReadString((b, c) => YetiFbxNative.NodeName(Handle, index, b, c));

    public string MeshName(int index) => ReadString((b, c) => YetiFbxNative.MeshName(Handle, index, b, c));

    public string MaterialName(int index) => ReadString((b, c) => YetiFbxNative.MaterialName(Handle, index, b, c));

    public string TexturePath(int index) => ReadString((b, c) => YetiFbxNative.TexturePath(Handle, index, b, c));

    public string AnimName(int index) => ReadString((b, c) => YetiFbxNative.AnimName(Handle, index, b, c));

    public string Warning(int index) => ReadString((b, c) => YetiFbxNative.Warning(Handle, index, b, c));

    private string LastError(string fallback)
    {
        var message = ReadString((b, c) => YetiFbxNative.LastError(Handle, b, c));
        return message.Length > 0 ? message : fallback;
    }

    /// <summary>A native call that fills a buffer with UTF-8 text and returns its full length.</summary>
    private delegate int StringReader(byte* buffer, int capacity);

    private static string ReadString(StringReader read)
    {
        Span<byte> small = stackalloc byte[256];
        int length;
        fixed (byte* b = small)
            length = read(b, small.Length);
        if (length < 0) throw new InvalidDataException("index out of range in the FBX scene");
        if (length < small.Length) return Encoding.UTF8.GetString(small[..length]);
        // Names are capped: a hostile file can't make the importer allocate without bound for one string.
        length = Math.Min(length, 64 * 1024);
        var large = new byte[length + 1];
        fixed (byte* b = large)
            read(b, large.Length);
        return Encoding.UTF8.GetString(large, 0, length);
    }

    private static void Check(int result, string what)
    {
        if (result < 0) throw new InvalidDataException($"the FBX scene's {what} couldn't be read");
    }
}
