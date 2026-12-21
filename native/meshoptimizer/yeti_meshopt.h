/*
 * yeti_meshopt: Yeti's flat C wrapper over meshoptimizer (docs/design/native-vulkan.md 2.3, D-077 M23a step A7).
 * MIT licence, Yeti contributors. meshoptimizer itself (the vendored *.cpp and meshoptimizer.h) is MIT, see
 * LICENSE-meshoptimizer.
 *
 * Import time only: Yeti.Import builds meshlets with it (src/Yeti.Import/Meshlets); it never ships in a game.
 *
 * The C# side (src/Yeti.Import/Meshlets/YetiMeshoptNative.cs) mirrors every struct here byte for byte: all fields are
 * 4-byte scalars, so the layout is the same on every compiler and OS. Bump YETI_MESHOPT_ABI when anything here changes.
 *
 * Conventions: every function checks its arguments (counts, limits, index ranges) and returns a negative
 * YETI_MESHOPT_E_* code instead of reaching one of meshoptimizer's asserts (compiled out with NDEBUG).
 */
#ifndef YETI_MESHOPT_H
#define YETI_MESHOPT_H

#include <stdint.h>

#if defined(_WIN32)
#define YETI_MESHOPT_API __declspec(dllexport)
#else
#define YETI_MESHOPT_API __attribute__((visibility("default")))
#endif

#define YETI_MESHOPT_ABI 1

#define YETI_MESHOPT_E_ARGUMENT (-1)  /* a null pointer, a negative count, or a count that isn't a multiple of 3 */
#define YETI_MESHOPT_E_LIMIT (-2)     /* max_vertices or max_triangles outside meshoptimizer's limits */
#define YETI_MESHOPT_E_INDEX (-3)     /* an index at or past vertex_count */
#define YETI_MESHOPT_E_CAPACITY (-4)  /* an output array smaller than the bound the caller was given */

#ifdef __cplusplus
extern "C" {
#endif

/* A meshlet as meshoptimizer builds it: offsets into the shared vertex array (entries) and triangle array (bytes). */
typedef struct yeti_meshopt_meshlet {
    uint32_t vertex_offset;
    uint32_t triangle_offset;
    uint32_t vertex_count;
    uint32_t triangle_count;
} yeti_meshopt_meshlet;

/* meshopt_Bounds without the SNORM copies: the bounding sphere and the normal cone (cutoff = cos(angle / 2)). */
typedef struct yeti_meshopt_bounds {
    float center[3];
    float radius;
    float cone_apex[3];
    float cone_axis[3];
    float cone_cutoff;
    float reserved;
} yeti_meshopt_bounds;

/* YETI_MESHOPT_ABI. */
YETI_MESHOPT_API int32_t yeti_meshopt_abi(void);

/* MESHOPTIMIZER_VERSION (major * 1000 + minor * 10 + patch: 1030 for v1.3). */
YETI_MESHOPT_API int32_t yeti_meshopt_version(void);

/* meshopt_optimizeVertexCache: destination (index_count entries) gets the triangles reordered for the post-transform
 * cache. Returns 0, or an error code. */
YETI_MESHOPT_API int32_t yeti_meshopt_optimize_vertex_cache(uint32_t* destination, const uint32_t* indices, int64_t index_count, int64_t vertex_count);

/* meshopt_buildMeshletsBound: the most meshlets build_meshlets can make (a negative error code for bad limits). */
YETI_MESHOPT_API int64_t yeti_meshopt_build_meshlets_bound(int64_t index_count, int32_t max_vertices, int32_t max_triangles);

/* meshopt_buildMeshlets, then meshopt_optimizeMeshlet on every meshlet. meshlets holds meshlet_capacity entries (the
 * bound above); meshlet_vertices and meshlet_triangles hold index_count entries each. positions are float3 at the start
 * of each stride_bytes-sized vertex. Returns the number of meshlets, or an error code. */
YETI_MESHOPT_API int64_t yeti_meshopt_build_meshlets(
    yeti_meshopt_meshlet* meshlets, int64_t meshlet_capacity, uint32_t* meshlet_vertices, uint8_t* meshlet_triangles,
    const uint32_t* indices, int64_t index_count, const float* positions, int64_t vertex_count, int64_t stride_bytes,
    int32_t max_vertices, int32_t max_triangles, float cone_weight);

/* meshopt_computeMeshletBounds for one meshlet (its vertices and triangles, as build_meshlets wrote them). Returns 0, or
 * an error code. */
YETI_MESHOPT_API int32_t yeti_meshopt_meshlet_bounds(
    yeti_meshopt_bounds* bounds, const uint32_t* meshlet_vertices, int32_t meshlet_vertex_count, const uint8_t* meshlet_triangles,
    int32_t triangle_count, const float* positions, int64_t vertex_count, int64_t stride_bytes);

#ifdef __cplusplus
}
#endif

#endif
