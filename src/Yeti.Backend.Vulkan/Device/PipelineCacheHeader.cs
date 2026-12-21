using System.Buffers.Binary;
using Vortice.Vulkan;

namespace Yeti.Backend.Vulkan;

/// <summary>
/// The header a <c>VkPipelineCache</c>'s data starts with (<c>VkPipelineCacheHeaderVersionOne</c>: 32 bytes of header
/// size, version, vendor id, device id and the driver's 16-byte cache UUID). The persistent pipeline cache on disk is
/// loaded only when its header names this GPU and driver (design D4, Pipelines: keyed by vendor, device and driver UUID).
/// </summary>
internal static class PipelineCacheHeader
{
    /// <summary>The header's size in bytes.</summary>
    public const int Size = 32;

    /// <summary>The header this GPU and driver write.</summary>
    public static unsafe byte[] Of(VkInstanceApi api, VkPhysicalDevice device)
    {
        VkPhysicalDeviceProperties properties;
        api.vkGetPhysicalDeviceProperties(device, &properties);
        return Of(properties.vendorID, properties.deviceID, new ReadOnlySpan<byte>(properties.pipelineCacheUUID, 16));
    }

    /// <summary>The header for a vendor, device and cache UUID.</summary>
    public static byte[] Of(uint vendor, uint device, ReadOnlySpan<byte> uuid)
    {
        var header = new byte[Size];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Size);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 1); // VK_PIPELINE_CACHE_HEADER_VERSION_ONE
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), vendor);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), device);
        uuid[..16].CopyTo(header.AsSpan(16));
        return header;
    }

    /// <summary>Whether <paramref name="data"/> (a cache file) starts with <paramref name="expected"/>.</summary>
    public static bool Matches(ReadOnlySpan<byte> data, ReadOnlySpan<byte> expected) =>
        data.Length >= Size && data[..Size].SequenceEqual(expected[..Size]);
}
