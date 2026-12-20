/*
 * yeti_fbx: Yeti's flat C wrapper over ufbx (docs/design/shipping-essentials.md 4.1, D-075 A3).
 * MIT licence, Yeti contributors. ufbx itself (ufbx.c, ufbx.h) is MIT or Unlicense, see LICENSE-ufbx.
 *
 * The C# side (src/Yeti.Import.Fbx/Native/YetiFbxNative.cs) mirrors every struct here byte for byte: all fields are
 * 4-byte scalars, so the layout is the same on every compiler and OS. Bump YETI_FBX_ABI when anything here changes.
 *
 * Conventions:
 *  - Every function that takes an index checks it and returns -1 (or 0 bytes) when it is out of range.
 *  - Strings are copied as UTF-8 into the caller's buffer, NUL-terminated and truncated to fit; the return value is
 *    the full length in bytes (without the NUL), so a caller can retry with a larger buffer.
 *  - The scene is converted to glTF's space on load: right-handed, Y up, metres, pivots baked into geometry.
 */
#ifndef YETI_FBX_H
#define YETI_FBX_H

#include <stdint.h>
#include <stddef.h>

#if defined(_WIN32)
#define YETI_FBX_API __declspec(dllexport)
#else
#define YETI_FBX_API __attribute__((visibility("default")))
#endif

#define YETI_FBX_ABI 1

#ifdef __cplusplus
extern "C" {
#endif

typedef struct yeti_fbx yeti_fbx;

/* Limits for untrusted files. Zero means the documented default. */
typedef struct yeti_fbx_limits {
    int32_t max_memory_mb;      /* ufbx temp and result allocators each (default 1024) */
    int32_t max_allocations;    /* allocation count limit for each allocator (default 4,000,000) */
    int32_t node_depth_limit;   /* deepest node hierarchy (default 256) */
    int32_t reserved;
} yeti_fbx_limits;

typedef struct yeti_fbx_scene_info {
    int32_t node_count;         /* every node except ufbx's synthetic root */
    int32_t mesh_count;
    int32_t material_count;
    int32_t texture_count;
    int32_t anim_count;
    int32_t blend_shape_count;  /* dropped by the converter; reported so it can warn */
    int32_t warning_count;
    float frames_per_second;    /* the file's own frame rate (0 when unknown) */
} yeti_fbx_scene_info;

typedef struct yeti_fbx_node {
    int32_t parent;             /* node index, or -1 for a scene root */
    int32_t mesh;               /* mesh index, or -1 */
    int32_t is_bone;            /* 1 for skeleton limbs */
    int32_t reserved;
    float translation[3];
    float rotation[4];          /* x, y, z, w */
    float scale[3];
} yeti_fbx_node;

typedef struct yeti_fbx_mesh {
    int32_t part_count;         /* one part per material slot that has triangles (empty slots are skipped) */
    int32_t has_normals;
    int32_t has_uv0;
    int32_t has_uv1;
    int32_t has_colors;
    int32_t has_tangents;
    int32_t joint_count;        /* skin joints; 0 when the mesh isn't skinned */
    int32_t max_face_triangles;
} yeti_fbx_mesh;

typedef struct yeti_fbx_part {
    int32_t triangle_count;
    int32_t material;           /* scene material index, or -1 */
} yeti_fbx_part;

/* One triangle corner. UVs have glTF's origin (top left); tangent w is the bitangent sign. */
typedef struct yeti_fbx_vertex {
    float position[3];
    float normal[3];
    float uv0[2];
    float uv1[2];
    float color[4];
    float tangent[4];
    float weights[4];           /* the 4 strongest influences, renormalized; all 0 when unskinned */
    uint16_t joints[4];         /* indices into the mesh's joint list */
} yeti_fbx_vertex;

typedef struct yeti_fbx_material {
    float base_color[4];
    float emissive[3];
    float metallic;
    float roughness;
    float opacity;
    int32_t base_texture;       /* texture indices, or -1 */
    int32_t normal_texture;
    int32_t emissive_texture;
    int32_t has_pbr;            /* 1 when the file had a PBR material (else derived from Lambert or Phong) */
} yeti_fbx_material;

typedef struct yeti_fbx_baked_node {
    int32_t node;               /* node index */
    int32_t translation_keys;
    int32_t rotation_keys;
    int32_t scale_keys;
    int32_t constant_translation;
    int32_t constant_rotation;
    int32_t constant_scale;
    int32_t reserved;
} yeti_fbx_baked_node;

YETI_FBX_API int32_t yeti_fbx_abi(void);
YETI_FBX_API uint32_t yeti_fbx_ufbx_version(void);

/* Loads an FBX file from memory; NULL on failure, with a message in error. Never touches the file system. */
YETI_FBX_API yeti_fbx *yeti_fbx_open(const void *data, size_t size, const yeti_fbx_limits *limits, char *error, int32_t error_capacity);
YETI_FBX_API void yeti_fbx_close(yeti_fbx *fbx);
YETI_FBX_API int32_t yeti_fbx_last_error(const yeti_fbx *fbx, char *buffer, int32_t capacity);
YETI_FBX_API int32_t yeti_fbx_scene(const yeti_fbx *fbx, yeti_fbx_scene_info *info);
YETI_FBX_API int32_t yeti_fbx_warning(const yeti_fbx *fbx, int32_t index, char *buffer, int32_t capacity);

YETI_FBX_API int32_t yeti_fbx_node_info(const yeti_fbx *fbx, int32_t node, yeti_fbx_node *out);
YETI_FBX_API int32_t yeti_fbx_node_name(const yeti_fbx *fbx, int32_t node, char *buffer, int32_t capacity);

YETI_FBX_API int32_t yeti_fbx_mesh_info(const yeti_fbx *fbx, int32_t mesh, yeti_fbx_mesh *out);
YETI_FBX_API int32_t yeti_fbx_mesh_name(const yeti_fbx *fbx, int32_t mesh, char *buffer, int32_t capacity);
YETI_FBX_API int32_t yeti_fbx_part_info(const yeti_fbx *fbx, int32_t mesh, int32_t part, yeti_fbx_part *out);
/* Fills triangle_count * 3 corners; returns how many were written, or -1. */
YETI_FBX_API int32_t yeti_fbx_part_vertices(yeti_fbx *fbx, int32_t mesh, int32_t part, yeti_fbx_vertex *out, int32_t capacity);
/* Joint node indices and inverse bind matrices (4x4, column major, 16 floats each). Returns the joint count, or -1. */
YETI_FBX_API int32_t yeti_fbx_skin_joints(const yeti_fbx *fbx, int32_t mesh, int32_t *nodes, float *inverse_bind, int32_t capacity);

YETI_FBX_API int32_t yeti_fbx_material_info(const yeti_fbx *fbx, int32_t material, yeti_fbx_material *out);
YETI_FBX_API int32_t yeti_fbx_material_name(const yeti_fbx *fbx, int32_t material, char *buffer, int32_t capacity);
/* The texture's file name as written in the FBX (relative if the file has one, else the absolute one). */
YETI_FBX_API int32_t yeti_fbx_texture_path(const yeti_fbx *fbx, int32_t texture, char *buffer, int32_t capacity);
/* Embedded texture bytes: returns the size; copies min(size, capacity) bytes when buffer isn't NULL. */
YETI_FBX_API int64_t yeti_fbx_texture_content(const yeti_fbx *fbx, int32_t texture, void *buffer, int64_t capacity);

YETI_FBX_API int32_t yeti_fbx_anim_name(const yeti_fbx *fbx, int32_t anim, char *buffer, int32_t capacity);
/* Bakes an animation stack at sample_rate frames per second (replacing the previous bake). Returns the baked node
 * count, or -1 with yeti_fbx_last_error set. max_keys bounds the keys of any one channel. */
YETI_FBX_API int32_t yeti_fbx_anim_bake(yeti_fbx *fbx, int32_t anim, double sample_rate, int32_t max_keys);
YETI_FBX_API float yeti_fbx_baked_duration(const yeti_fbx *fbx);
YETI_FBX_API int32_t yeti_fbx_baked_node_info(const yeti_fbx *fbx, int32_t index, yeti_fbx_baked_node *out);
/* channel 0 translation (3 floats per key), 1 rotation (4: x y z w), 2 scale (3). Returns keys written, or -1. */
YETI_FBX_API int32_t yeti_fbx_baked_keys(const yeti_fbx *fbx, int32_t index, int32_t channel, float *times, float *values, int32_t capacity);

#ifdef __cplusplus
}
#endif

#endif
