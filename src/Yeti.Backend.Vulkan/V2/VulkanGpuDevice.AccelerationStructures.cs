using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// Acceleration structures on the native device (M23b B1, D-077; docs/design/native-vulkan.md D4):
/// <c>VK_KHR_acceleration_structure</c> with buffer device addresses, for ray queries (B2) and ray tracing pipelines.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Storage:</b> each structure lives at offset 0 of its own buffer, a v1 buffer handle of this device (so the render
/// graph names it, <see cref="StorageOf"/>). Compaction swaps the native buffer behind that handle; the handle stays.</item>
/// <item><b>Scratch:</b> a per-frame-slot arena (grown, never shrunk), each build its own aligned range, so builds in one
/// pass never share scratch, and a slot's arena is reused only after the GPU finished the slot's previous frame.</item>
/// <item><b>Ordering the graph can't see:</b> the first structure work of a compute pass waits for everything before it
/// (a top level rebuilt while an earlier frame's ray queries still read it), a top-level build waits for the bottom
/// levels built before it in the same pass, and the pass ends with its structure writes visible to every later command
/// (a structure built in one frame and traced in the next).</item>
/// <item><b>Compaction:</b> a build with <see cref="AccelerationStructureFlags.AllowCompaction"/> writes its compacted size
/// into a query at the end of its pass; <see cref="TryCompact"/> reads it once the timeline passed that frame (never
/// waits) and records the copy in the frame's pre command buffer, before the frame's passes.</item>
/// <item><b>Destruction:</b> deferred, the structure before its storage, as every resource of this device.</item>
/// </list>
/// </remarks>
internal sealed unsafe partial class VulkanGpuDevice
{
    /// <summary>Compaction-size queries the device holds at once (a bottom level keeps one from its build until it is compacted).</summary>
    internal const int CompactionQueries = 4096;

    private readonly HandlePool<NativeStructure> _structures;
    private bool _structuresReady;
    private ulong _scratchAlignment = 256;
    private VkQueryPool _compactionPool;
    private readonly Stack<int> _freeQueries = new();
    private bool _structureWorkInPass, _bottomBuiltInPass;
    private readonly List<int> _pendingQueries = [];
    private readonly List<VkAccelerationStructureKHR> _pendingQueryStructures = [];

    /// <summary>A native acceleration structure.</summary>
    private sealed class NativeStructure
    {
        public VkAccelerationStructureKHR Handle;
        public GpuBuffer Storage;
        public ulong Address;
        public AccelerationStructureLevel Level;
        public AccelerationStructureFlags Flags;
        public AccelerationStructureGeometry[] Geometries = [];
        public ulong Bytes, BuildScratch, UpdateScratch;
        public int Primitives;
        public bool Built, Compacted;
        public int Query = -1;
        public ulong QueryValue; // the timeline value of the frame that wrote the query
        public int LastInstances = -1;
        public string? Name;
    }

    /// <summary>Whether this device builds acceleration structures (<see cref="GpuFeatures2.RayQuery"/>).</summary>
    private bool HasStructures => Caps2.Has(GpuFeatures2.RayQuery);

    /// <summary>Acceleration structures alive (tests and stats).</summary>
    internal int StructureCount => _structures?.LiveCount ?? 0;

    /// <summary>Sets up the structures' state when the GPU has them: the scratch alignment and the compaction query pool.</summary>
    private void InitStructures()
    {
        if (!HasStructures) return;
        var properties = new VkPhysicalDeviceAccelerationStructurePropertiesKHR();
        var props = new VkPhysicalDeviceProperties2 { pNext = &properties };
        _device.InstanceApi.vkGetPhysicalDeviceProperties2(_device.PhysicalDevice, &props);
        _scratchAlignment = Math.Max(16u, properties.minAccelerationStructureScratchOffsetAlignment);
        var info = new VkQueryPoolCreateInfo { queryType = VkQueryType.AccelerationStructureCompactedSizeKHR, queryCount = CompactionQueries };
        VkQueryPool pool;
        VulkanDevice.Check(_api.vkCreateQueryPool(&info, &pool), "vkCreateQueryPool (compaction)");
        _compactionPool = pool;
        for (var i = CompactionQueries - 1; i >= 0; i--) _freeQueries.Push(i);
        _structuresReady = true;
    }

    private void RequireStructures(string what)
    {
        if (!_structuresReady) throw new NotSupportedException($"{what}: this GPU has no acceleration structures (GpuFeatures2.RayQuery).");
    }

    // ------------------------------------------------------------------ IGpuDevice2

    /// <inheritdoc />
    public GpuAccelerationStructure CreateAccelerationStructure(in AccelerationStructureDesc desc)
    {
        RequireStructures("CreateAccelerationStructure");
        if (desc.Error() is { } error) throw new ArgumentException($"CreateAccelerationStructure '{desc.Name}': {error}.", nameof(desc));
        var record = new NativeStructure
        {
            Level = desc.Level, Flags = desc.Flags, Name = desc.Name,
            Geometries = desc.Level == AccelerationStructureLevel.Bottom ? (AccelerationStructureGeometry[])desc.Geometries!.Clone() : [],
        };
        foreach (var g in record.Geometries)
        {
            CheckBuffer(g.Positions.Buffer, desc.Name, "positions");
            if (g.Indexed) CheckBuffer(g.Indices.Buffer, desc.Name, "indices");
        }
        var count = Math.Max(1, record.Geometries.Length);
        var geometries = stackalloc VkAccelerationStructureGeometryKHR[count];
        var primitives = stackalloc uint[count];
        var build = Describe(record, geometries, primitives, desc.MaxInstances, default, VkBuildAccelerationStructureModeKHR.Build);
        var sizes = new VkAccelerationStructureBuildSizesInfoKHR();
        _api.vkGetAccelerationStructureBuildSizesKHR(VkAccelerationStructureBuildTypeKHR.Device, &build, primitives, &sizes);
        record.Bytes = sizes.accelerationStructureSize;
        record.BuildScratch = sizes.buildScratchSize;
        record.UpdateScratch = (desc.Flags & AccelerationStructureFlags.AllowUpdate) != 0 ? sizes.updateScratchSize : 0;
        record.Primitives = desc.Level == AccelerationStructureLevel.Top ? desc.MaxInstances : SumTriangles(record.Geometries);
        var (handle, native) = CreateStructure(record.Level, record.Bytes, desc.Name);
        record.Handle = handle;
        record.Address = AddressOf(handle);
        var storageDesc = new BufferDesc((int)Math.Min(int.MaxValue, (long)record.Bytes), BufferUsage.None, Name: desc.Name ?? "acceleration structure");
        record.Storage = new GpuBuffer(_buffers.Add(new NativeBuffer(native, storageDesc, HeapIndex.None)));
        return new GpuAccelerationStructure(_structures.Add(record));
    }

    private void CheckBuffer(GpuBuffer buffer, string? name, string what)
    {
        if (!_buffers.TryGet(buffer.Value, out var b)) throw new ArgumentException($"CreateAccelerationStructure '{name}': the {what} buffer is destroyed or stale.");
        if (b.Native.Address == 0)
            throw new ArgumentException($"CreateAccelerationStructure '{name}': the {what} buffer '{b.Desc.Name}' has no device address (it was made before the device had acceleration structures).");
    }

    private static int SumTriangles(AccelerationStructureGeometry[] geometries)
    {
        var sum = 0;
        foreach (var g in geometries) sum += g.TriangleCount;
        return sum;
    }

    /// <summary>A native structure of <paramref name="bytes"/> in its own buffer.</summary>
    private (VkAccelerationStructureKHR Handle, VulkanBuffer Buffer) CreateStructure(AccelerationStructureLevel level, ulong bytes, string? name)
    {
        var native = _device.CreateBuffer(bytes, VkBufferUsageFlags.AccelerationStructureStorageKHR | VkBufferUsageFlags.ShaderDeviceAddress, BufferMemory.DeviceLocal);
        var info = new VkAccelerationStructureCreateInfoKHR
        {
            buffer = native.Handle, offset = 0, size = bytes,
            type = level == AccelerationStructureLevel.Top ? VkAccelerationStructureTypeKHR.TopLevel : VkAccelerationStructureTypeKHR.BottomLevel,
        };
        VkAccelerationStructureKHR handle;
        VulkanDevice.Check(_api.vkCreateAccelerationStructureKHR(&info, &handle), $"vkCreateAccelerationStructureKHR ('{name}', {bytes} bytes)");
        return (handle, native);
    }

    private ulong AddressOf(VkAccelerationStructureKHR handle)
    {
        var info = new VkAccelerationStructureDeviceAddressInfoKHR { accelerationStructure = handle };
        return _api.vkGetAccelerationStructureDeviceAddressKHR(&info);
    }

    /// <summary>
    /// The build description of <paramref name="record"/> (its geometries written into <paramref name="geometries"/>, their
    /// primitive counts into <paramref name="primitives"/>; a top level reads <paramref name="instances"/>' address).
    /// </summary>
    private VkAccelerationStructureBuildGeometryInfoKHR Describe(NativeStructure record, VkAccelerationStructureGeometryKHR* geometries, uint* primitives,
        int instanceCount, ulong instances, VkBuildAccelerationStructureModeKHR mode)
    {
        uint count;
        if (record.Level == AccelerationStructureLevel.Top)
        {
            geometries[0] = new VkAccelerationStructureGeometryKHR { geometryType = VkGeometryTypeKHR.Instances };
            geometries[0].geometry.instances = new VkAccelerationStructureGeometryInstancesDataKHR { arrayOfPointers = false };
            geometries[0].geometry.instances.data.deviceAddress = instances;
            primitives[0] = (uint)instanceCount;
            count = 1;
        }
        else
        {
            count = (uint)record.Geometries.Length;
            for (var i = 0; i < record.Geometries.Length; i++)
            {
                var g = record.Geometries[i];
                var triangles = new VkAccelerationStructureGeometryTrianglesDataKHR
                {
                    vertexFormat = VkFormat.R32G32B32Sfloat,
                    vertexStride = (ulong)g.VertexStride,
                    maxVertex = (uint)(g.VertexCount - 1),
                    indexType = !g.Indexed ? VkIndexType.NoneKHR : g.IndexFormat == IndexFormat.UInt32 ? VkIndexType.Uint32 : VkIndexType.Uint16,
                };
                triangles.vertexData.deviceAddress = BufferAddress(g.Positions);
                if (g.Indexed) triangles.indexData.deviceAddress = BufferAddress(g.Indices);
                geometries[i] = new VkAccelerationStructureGeometryKHR
                {
                    geometryType = VkGeometryTypeKHR.Triangles,
                    flags = ((g.Flags & GeometryFlags.Opaque) != 0 ? VkGeometryFlagsKHR.Opaque : 0)
                        | ((g.Flags & GeometryFlags.NoDuplicateAnyHit) != 0 ? VkGeometryFlagsKHR.NoDuplicateAnyHitInvocation : 0),
                };
                geometries[i].geometry.triangles = triangles;
                primitives[i] = (uint)g.TriangleCount;
            }
        }
        var flags = (record.Flags & AccelerationStructureFlags.PreferFastBuild) != 0
            ? VkBuildAccelerationStructureFlagsKHR.PreferFastBuild : VkBuildAccelerationStructureFlagsKHR.PreferFastTrace;
        if ((record.Flags & AccelerationStructureFlags.AllowUpdate) != 0) flags |= VkBuildAccelerationStructureFlagsKHR.AllowUpdate;
        if ((record.Flags & AccelerationStructureFlags.AllowCompaction) != 0) flags |= VkBuildAccelerationStructureFlagsKHR.AllowCompaction;
        return new VkAccelerationStructureBuildGeometryInfoKHR
        {
            type = record.Level == AccelerationStructureLevel.Top ? VkAccelerationStructureTypeKHR.TopLevel : VkAccelerationStructureTypeKHR.BottomLevel,
            flags = flags,
            mode = mode,
            srcAccelerationStructure = mode == VkBuildAccelerationStructureModeKHR.Update ? record.Handle : default,
            dstAccelerationStructure = record.Handle,
            geometryCount = count,
            pGeometries = geometries,
        };
    }

    private ulong BufferAddress(BufferSlice slice) => _buffers.Get(slice.Buffer.Value).Native.Address + (ulong)slice.Offset;

    /// <inheritdoc />
    public void Destroy(GpuAccelerationStructure structure)
    {
        if (structure.IsNull || _structures == null || !_structures.IsValid(structure.Value)) return;
        _structures.Destroy(structure.Value, Frame);
    }

    /// <summary>The pool's release: the structure (deferred on the timeline), then its storage, then its query.</summary>
    private void ReleaseStructure(NativeStructure s)
    {
        _device.Destroy(s.Handle);
        if (_buffers.IsValid(s.Storage.Value)) _buffers.Destroy(s.Storage.Value, Frame);
        if (s.Query >= 0) _freeQueries.Push(s.Query);
        s.Query = -1;
    }

    /// <inheritdoc />
    public AccelerationStructureInfo Describe(GpuAccelerationStructure structure)
    {
        var s = _structures.Get(structure.Value);
        return new AccelerationStructureInfo(s.Level, s.Bytes, s.BuildScratch, s.UpdateScratch, s.Primitives, s.Compacted, s.Built);
    }

    /// <inheritdoc />
    public ulong DeviceAddressOf(GpuAccelerationStructure structure) =>
        _structures != null && _structures.TryGet(structure.Value, out var s) ? s.Address : 0;

    /// <inheritdoc />
    public GpuBuffer StorageOf(GpuAccelerationStructure structure) =>
        _structures != null && _structures.TryGet(structure.Value, out var s) ? s.Storage : default;

    /// <inheritdoc />
    public ReadOnlySpan<AccelerationStructureGeometry> GeometriesOf(GpuAccelerationStructure structure) =>
        _structures != null && _structures.TryGet(structure.Value, out var s) ? s.Geometries : [];

    /// <inheritdoc />
    /// <remarks>The copy goes in the frame's pre command buffer, which runs before the frame's passes.</remarks>
    public bool TryCompact(GpuAccelerationStructure structure)
    {
        if (!_inFrame || _structures == null || !_structures.TryGet(structure.Value, out var s)) return false;
        if (s.Compacted || s.Query < 0 || s.Level != AccelerationStructureLevel.Bottom || _device.CompletedValue() < s.QueryValue) return false;
        ulong size;
        var result = _api.vkGetQueryPoolResults(_compactionPool, (uint)s.Query, 1, sizeof(ulong), &size, sizeof(ulong), VkQueryResultFlags.Bit64);
        if (result != VkResult.Success) return false; // can't be once the timeline passed the frame; never wait
        _freeQueries.Push(s.Query);
        s.Query = -1;
        if (size == 0 || size >= s.Bytes)
        {
            s.Compacted = true; // nothing to gain
            return false;
        }
        var (handle, native) = CreateStructure(AccelerationStructureLevel.Bottom, size, s.Name);
        var cmd = UploadCommands();
        var copy = new VkCopyAccelerationStructureInfoKHR { src = s.Handle, dst = handle, mode = VkCopyAccelerationStructureModeKHR.Compact };
        _api.vkCmdCopyAccelerationStructureKHR(cmd, &copy);
        MemoryBarrier(cmd, TextureBarriers.BufferEnd(VkPipelineStageFlags2.AccelerationStructureBuildKHR, VkAccessFlags2.AccelerationStructureWriteKHR));
        _device.Destroy(s.Handle);
        ref var storage = ref _buffers.Get(s.Storage.Value);
        _device.Destroy(storage.Native);
        storage = storage with { Native = native, Desc = storage.Desc with { Size = (int)Math.Min(int.MaxValue, (long)size) } };
        s.Handle = handle;
        s.Address = AddressOf(handle);
        s.Bytes = size;
        s.Compacted = true;
        return true;
    }

    // ------------------------------------------------------------------ building (compute passes)

    /// <summary>Builds or refits a bottom level in the open compute pass (graph or straight).</summary>
    public void BuildBottomLevel(GpuAccelerationStructure structure, bool update = false)
    {
        var s = BeginStructureWork(structure, AccelerationStructureLevel.Bottom, "BuildBottomLevel", update);
        var count = s.Geometries.Length;
        var geometries = stackalloc VkAccelerationStructureGeometryKHR[count];
        var primitives = stackalloc uint[count];
        var info = Describe(s, geometries, primitives, 0, 0, update ? VkBuildAccelerationStructureModeKHR.Update : VkBuildAccelerationStructureModeKHR.Build);
        info.scratchData.deviceAddress = Scratch(update ? s.UpdateScratch : s.BuildScratch);
        var ranges = stackalloc VkAccelerationStructureBuildRangeInfoKHR[count];
        for (var i = 0; i < count; i++) ranges[i] = new VkAccelerationStructureBuildRangeInfoKHR { primitiveCount = primitives[i] };
        var rangePointer = ranges;
        _api.vkCmdBuildAccelerationStructuresKHR(_cmd, 1, &info, &rangePointer);
        _bottomBuiltInPass = true;
        if (!update && (s.Flags & AccelerationStructureFlags.AllowCompaction) != 0 && !s.Compacted && _freeQueries.Count > 0)
        {
            if (s.Query < 0) s.Query = _freeQueries.Pop();
            _pendingQueries.Add(s.Query);
            _pendingQueryStructures.Add(s.Handle);
            s.QueryValue = _device.ReleaseValue;
        }
        s.Built = true;
    }

    /// <summary>Builds or refits a top level in the open compute pass.</summary>
    public void BuildTopLevel(GpuAccelerationStructure structure, BufferSlice instances, int count, bool update = false)
    {
        var s = BeginStructureWork(structure, AccelerationStructureLevel.Top, "BuildTopLevel", update);
        if (count < 0 || count > s.Primitives) throw new ArgumentOutOfRangeException(nameof(count), $"BuildTopLevel '{s.Name}': {count} instances, capacity {s.Primitives}.");
        if ((long)count * AccelerationStructureInstance.Size > instances.Size) throw new ArgumentOutOfRangeException(nameof(count), $"BuildTopLevel: {count} instances in a {instances.Size}-byte slice.");
        if (update && count != s.LastInstances) throw new InvalidOperationException($"BuildTopLevel '{s.Name}': an update with {count} instances after a build with {s.LastInstances} (rebuild instead).");
        var address = BufferAddress(instances);
        if (address % 16 != 0) throw new ArgumentException($"BuildTopLevel: the instances start at an address that isn't 16-byte aligned.", nameof(instances));
        if (_bottomBuiltInPass)
        {
            // The bottom levels built earlier in this pass, before the instances that name them.
            MemoryBarrier(_cmd, (VkPipelineStageFlags2.AccelerationStructureBuildKHR, VkAccessFlags2.AccelerationStructureWriteKHR,
                VkPipelineStageFlags2.AccelerationStructureBuildKHR, VkAccessFlags2.AccelerationStructureReadKHR));
            _bottomBuiltInPass = false;
        }
        var geometry = stackalloc VkAccelerationStructureGeometryKHR[1];
        var primitives = stackalloc uint[1];
        var info = Describe(s, geometry, primitives, count, address, update ? VkBuildAccelerationStructureModeKHR.Update : VkBuildAccelerationStructureModeKHR.Build);
        info.scratchData.deviceAddress = Scratch(update ? s.UpdateScratch : s.BuildScratch);
        var range = new VkAccelerationStructureBuildRangeInfoKHR { primitiveCount = (uint)count };
        var rangePointer = &range;
        _api.vkCmdBuildAccelerationStructuresKHR(_cmd, 1, &info, &rangePointer);
        s.LastInstances = count;
        s.Built = true;
    }

    private NativeStructure BeginStructureWork(GpuAccelerationStructure structure, AccelerationStructureLevel level, string what, bool update)
    {
        RequireStructures(what);
        if (!_inCompute) throw new InvalidOperationException($"{what} outside a compute pass.");
        if (!_structures.TryGet(structure.Value, out var s)) throw new ArgumentException($"{what}: a destroyed or stale acceleration structure.", nameof(structure));
        if (s.Level != level) throw new ArgumentException($"{what}: '{s.Name}' is a {s.Level.ToString().ToLowerInvariant()} level.", nameof(structure));
        if (update && ((s.Flags & AccelerationStructureFlags.AllowUpdate) == 0 || !s.Built))
            throw new InvalidOperationException($"{what} '{s.Name}': an update needs AllowUpdate and an earlier build.");
        if (!_structureWorkInPass)
        {
            // Everything earlier on the queue (an earlier frame's ray queries of a structure rebuilt now, the inputs'
            // writes) before the pass's first structure work.
            MemoryBarrier(_cmd, TextureBarriers.BufferBegin(VkPipelineStageFlags2.AccelerationStructureBuildKHR,
                VkAccessFlags2.AccelerationStructureReadKHR | VkAccessFlags2.AccelerationStructureWriteKHR | VkAccessFlags2.ShaderRead));
            _structureWorkInPass = true;
        }
        return s;
    }

    /// <summary>
    /// The end of a compute pass that built structures: the compaction-size queries of its compactable builds, then its
    /// structure writes visible to every later command.
    /// </summary>
    private void FinishStructureWork()
    {
        if (!_structureWorkInPass) return;
        _structureWorkInPass = _bottomBuiltInPass = false;
        if (_pendingQueries.Count > 0)
        {
            MemoryBarrier(_cmd, (VkPipelineStageFlags2.AccelerationStructureBuildKHR, VkAccessFlags2.AccelerationStructureWriteKHR,
                VkPipelineStageFlags2.AccelerationStructureBuildKHR, VkAccessFlags2.AccelerationStructureReadKHR));
            for (var i = 0; i < _pendingQueries.Count; i++)
            {
                var query = (uint)_pendingQueries[i];
                var handle = _pendingQueryStructures[i];
                _api.vkCmdResetQueryPool(_cmd, _compactionPool, query, 1);
                _api.vkCmdWriteAccelerationStructuresPropertiesKHR(_cmd, 1, &handle, VkQueryType.AccelerationStructureCompactedSizeKHR, _compactionPool, query);
            }
            _pendingQueries.Clear();
            _pendingQueryStructures.Clear();
        }
        MemoryBarrier(_cmd, TextureBarriers.BufferEnd(VkPipelineStageFlags2.AccelerationStructureBuildKHR, VkAccessFlags2.AccelerationStructureWriteKHR));
    }

    /// <summary>
    /// <paramref name="bytes"/> of the slot's scratch arena, aligned for builds: its device address. The arena grows (the
    /// old buffer freed when the GPU is done with the frames that used it).
    /// </summary>
    private ulong Scratch(ulong bytes)
    {
        var slot = _slot;
        var offset = Align(slot.ScratchHead, _scratchAlignment);
        if (slot.Scratch.Handle.IsNull || offset + bytes > slot.Scratch.Size)
        {
            if (!slot.Scratch.Handle.IsNull) _device.Destroy(slot.Scratch);
            var size = Math.Max(1UL << 20, System.Numerics.BitOperations.RoundUpToPowerOf2(Math.Max(bytes + _scratchAlignment, slot.Scratch.Size * 2)));
            slot.Scratch = _device.CreateBuffer(size, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.ShaderDeviceAddress, BufferMemory.DeviceLocal);
            slot.ScratchHead = 0;
            offset = 0;
        }
        var start = Align(slot.Scratch.Address + offset, _scratchAlignment);
        slot.ScratchHead = start - slot.Scratch.Address + bytes;
        return start;
    }

    private static ulong Align(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;

    /// <summary>The device's structures at shutdown: the query pool and the slots' scratch (the structures went with the pools).</summary>
    private void DisposeStructures()
    {
        _structures?.Clear();
        foreach (var slot in _slots)
            if (!slot.Scratch.Handle.IsNull)
            {
                _device.Destroy(slot.Scratch);
                slot.Scratch = default;
            }
        if (_compactionPool.IsNotNull) _api.vkDestroyQueryPool(_compactionPool);
        _compactionPool = default;
    }
}
