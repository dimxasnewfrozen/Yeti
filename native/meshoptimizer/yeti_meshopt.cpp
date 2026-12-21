/*
 * yeti_meshopt: Yeti's flat C wrapper over meshoptimizer. MIT licence, Yeti contributors. See yeti_meshopt.h.
 */
#include "yeti_meshopt.h"
#include "meshoptimizer.h"

#include <stdlib.h>

/* meshoptimizer's own limits (meshopt_buildMeshlets: max_vertices <= 256, max_triangles <= 512). */
static const int32_t MaxVertices = 256;
static const int32_t MaxTriangles = 512;

namespace
{
/* Temporary allocations through malloc and free, so the library needs no C++ runtime beyond what it links statically. */
void* MESHOPTIMIZER_ALLOC_CALLCONV yeti_alloc(size_t size) { return malloc(size); }
void MESHOPTIMIZER_ALLOC_CALLCONV yeti_free(void* p) { free(p); }

struct AllocatorInit
{
    AllocatorInit() { meshopt_setAllocator(yeti_alloc, yeti_free); }
} allocator_init;

bool limits_ok(int32_t max_vertices, int32_t max_triangles)
{
    return max_vertices >= 3 && max_vertices <= MaxVertices && max_triangles >= 1 && max_triangles <= MaxTriangles;
}

bool indices_ok(const uint32_t* indices, int64_t index_count, int64_t vertex_count)
{
    for (int64_t i = 0; i < index_count; i++)
        if (indices[i] >= (uint64_t)vertex_count) return false;
    return true;
}
}

extern "C" {

int32_t yeti_meshopt_abi(void) { return YETI_MESHOPT_ABI; }

int32_t yeti_meshopt_version(void) { return MESHOPTIMIZER_VERSION; }

int32_t yeti_meshopt_optimize_vertex_cache(uint32_t* destination, const uint32_t* indices, int64_t index_count, int64_t vertex_count)
{
    if (!destination || !indices || index_count < 0 || index_count % 3 != 0 || vertex_count < 0 || vertex_count > 0xffffffffll)
        return YETI_MESHOPT_E_ARGUMENT;
    if (!indices_ok(indices, index_count, vertex_count)) return YETI_MESHOPT_E_INDEX;
    meshopt_optimizeVertexCache(destination, indices, (size_t)index_count, (size_t)vertex_count);
    return 0;
}

int64_t yeti_meshopt_build_meshlets_bound(int64_t index_count, int32_t max_vertices, int32_t max_triangles)
{
    if (index_count < 0 || index_count % 3 != 0) return YETI_MESHOPT_E_ARGUMENT;
    if (!limits_ok(max_vertices, max_triangles)) return YETI_MESHOPT_E_LIMIT;
    return (int64_t)meshopt_buildMeshletsBound((size_t)index_count, (size_t)max_vertices, (size_t)max_triangles);
}

int64_t yeti_meshopt_build_meshlets(
    yeti_meshopt_meshlet* meshlets, int64_t meshlet_capacity, uint32_t* meshlet_vertices, uint8_t* meshlet_triangles,
    const uint32_t* indices, int64_t index_count, const float* positions, int64_t vertex_count, int64_t stride_bytes,
    int32_t max_vertices, int32_t max_triangles, float cone_weight)
{
    if (!meshlets || !meshlet_vertices || !meshlet_triangles || !indices || !positions) return YETI_MESHOPT_E_ARGUMENT;
    if (index_count < 0 || index_count % 3 != 0 || vertex_count <= 0 || vertex_count > 0xffffffffll) return YETI_MESHOPT_E_ARGUMENT;
    if (stride_bytes < 12 || stride_bytes > 256 || stride_bytes % 4 != 0) return YETI_MESHOPT_E_ARGUMENT;
    if (!(cone_weight >= 0.0f && cone_weight <= 1.0f)) return YETI_MESHOPT_E_ARGUMENT;
    if (!limits_ok(max_vertices, max_triangles)) return YETI_MESHOPT_E_LIMIT;
    if (meshlet_capacity < (int64_t)meshopt_buildMeshletsBound((size_t)index_count, (size_t)max_vertices, (size_t)max_triangles))
        return YETI_MESHOPT_E_CAPACITY;
    if (!indices_ok(indices, index_count, vertex_count)) return YETI_MESHOPT_E_INDEX;

    /* yeti_meshopt_meshlet and meshopt_Meshlet are the same four unsigned ints. */
    meshopt_Meshlet* out = reinterpret_cast<meshopt_Meshlet*>(meshlets);
    size_t count = meshopt_buildMeshlets(out, meshlet_vertices, meshlet_triangles, indices, (size_t)index_count, positions,
        (size_t)vertex_count, (size_t)stride_bytes, (size_t)max_vertices, (size_t)max_triangles, cone_weight);
    for (size_t i = 0; i < count; i++)
        meshopt_optimizeMeshlet(&meshlet_vertices[out[i].vertex_offset], &meshlet_triangles[out[i].triangle_offset],
            out[i].triangle_count, out[i].vertex_count);
    return (int64_t)count;
}

int32_t yeti_meshopt_meshlet_bounds(
    yeti_meshopt_bounds* bounds, const uint32_t* meshlet_vertices, int32_t meshlet_vertex_count, const uint8_t* meshlet_triangles,
    int32_t triangle_count, const float* positions, int64_t vertex_count, int64_t stride_bytes)
{
    if (!bounds || !meshlet_vertices || !meshlet_triangles || !positions) return YETI_MESHOPT_E_ARGUMENT;
    if (meshlet_vertex_count < 1 || meshlet_vertex_count > MaxVertices || triangle_count < 1 || triangle_count > MaxTriangles)
        return YETI_MESHOPT_E_LIMIT;
    if (vertex_count <= 0 || vertex_count > 0xffffffffll || stride_bytes < 12 || stride_bytes > 256 || stride_bytes % 4 != 0)
        return YETI_MESHOPT_E_ARGUMENT;
    for (int32_t i = 0; i < triangle_count * 3; i++)
        if (meshlet_triangles[i] >= meshlet_vertex_count) return YETI_MESHOPT_E_INDEX;
    for (int32_t i = 0; i < meshlet_vertex_count; i++)
        if (meshlet_vertices[i] >= (uint64_t)vertex_count) return YETI_MESHOPT_E_INDEX;

    meshopt_Bounds b = meshopt_computeMeshletBounds(meshlet_vertices, meshlet_triangles, (size_t)triangle_count, positions,
        (size_t)vertex_count, (size_t)stride_bytes);
    for (int k = 0; k < 3; k++)
    {
        bounds->center[k] = b.center[k];
        bounds->cone_apex[k] = b.cone_apex[k];
        bounds->cone_axis[k] = b.cone_axis[k];
    }
    bounds->radius = b.radius;
    bounds->cone_cutoff = b.cone_cutoff;
    bounds->reserved = 0.0f;
    return 0;
}

}
