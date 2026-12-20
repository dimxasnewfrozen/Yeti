/*
 * yeti_fbx: Yeti's flat C wrapper over ufbx. MIT licence, Yeti contributors. See yeti_fbx.h.
 *
 * Built together with the vendored ufbx.c (one translation unit each) into yeti_fbx.dll / libyeti_fbx.so by
 * native/ufbx/build.ps1 and build.sh, locally and in CI (.github/workflows/build-natives.yml).
 *
 * Hardening (the input is an untrusted file): memory and allocation limits on every ufbx allocator, a node depth limit,
 * no external file loading (the scene is read from memory only), FBX only (no OBJ/MTL sniffing), every index checked
 * against its list before it is used, and size arithmetic checked for overflow.
 */
#include "yeti_fbx.h"
#include "ufbx.h"

#include <stdlib.h>
#include <string.h>
#include <math.h>

struct yeti_fbx {
    ufbx_scene *scene;
    ufbx_baked_anim *bake;
    int32_t *node_map;        /* ufbx node typed_id -> Yeti node index (-1 for the synthetic root) */
    ufbx_node **nodes;        /* Yeti node index -> ufbx node */
    int32_t node_count;
    int32_t max_keys;
    char error[512];
};

static int32_t copy_string(const char *data, size_t length, char *buffer, int32_t capacity)
{
    if (buffer && capacity > 0) {
        size_t n = length < (size_t)(capacity - 1) ? length : (size_t)(capacity - 1);
        if (n > 0) memcpy(buffer, data, n);
        buffer[n] = '\0';
    }
    return length > (size_t)INT32_MAX ? INT32_MAX : (int32_t)length;
}

static void set_error(yeti_fbx *fbx, const char *message)
{
    size_t n = strlen(message);
    if (n >= sizeof(fbx->error)) n = sizeof(fbx->error) - 1;
    memcpy(fbx->error, message, n);
    fbx->error[n] = '\0';
}

static float finite_or(ufbx_real value, float fallback)
{
    float f = (float)value;
    return isfinite(f) ? f : fallback;
}

/* Safe attribute reads: both the corner index and the value index are range checked. */
static int get_vec2(const ufbx_vertex_vec2 *a, size_t index, float out[2])
{
    if (!a->exists || index >= a->indices.count) return 0;
    uint32_t v = a->indices.data[index];
    if (v >= a->values.count) return 0;
    out[0] = finite_or(a->values.data[v].x, 0.0f);
    out[1] = finite_or(a->values.data[v].y, 0.0f);
    return 1;
}

static int get_vec3(const ufbx_vertex_vec3 *a, size_t index, float out[3])
{
    if (!a->exists || index >= a->indices.count) return 0;
    uint32_t v = a->indices.data[index];
    if (v >= a->values.count) return 0;
    out[0] = finite_or(a->values.data[v].x, 0.0f);
    out[1] = finite_or(a->values.data[v].y, 0.0f);
    out[2] = finite_or(a->values.data[v].z, 0.0f);
    return 1;
}

static int get_vec4(const ufbx_vertex_vec4 *a, size_t index, float out[4])
{
    if (!a->exists || index >= a->indices.count) return 0;
    uint32_t v = a->indices.data[index];
    if (v >= a->values.count) return 0;
    out[0] = finite_or(a->values.data[v].x, 0.0f);
    out[1] = finite_or(a->values.data[v].y, 0.0f);
    out[2] = finite_or(a->values.data[v].z, 0.0f);
    out[3] = finite_or(a->values.data[v].w, 1.0f);
    return 1;
}

YETI_FBX_API int32_t yeti_fbx_abi(void) { return YETI_FBX_ABI; }

YETI_FBX_API uint32_t yeti_fbx_ufbx_version(void) { return ufbx_source_version; }

YETI_FBX_API yeti_fbx *yeti_fbx_open(const void *data, size_t size, const yeti_fbx_limits *limits, char *error, int32_t error_capacity)
{
    if (error && error_capacity > 0) error[0] = '\0';
    if (!data || size == 0) {
        copy_string("empty input", 11, error, error_capacity);
        return NULL;
    }

    size_t memory_mb = limits && limits->max_memory_mb > 0 ? (size_t)limits->max_memory_mb : 1024;
    size_t allocations = limits && limits->max_allocations > 0 ? (size_t)limits->max_allocations : 4000000;
    uint32_t depth = limits && limits->node_depth_limit > 0 ? (uint32_t)limits->node_depth_limit : 256;

    ufbx_load_opts opts;
    memset(&opts, 0, sizeof(opts));
    opts.temp_allocator.memory_limit = memory_mb * 1024 * 1024;
    opts.temp_allocator.allocation_limit = allocations;
    opts.result_allocator.memory_limit = memory_mb * 1024 * 1024;
    opts.result_allocator.allocation_limit = allocations;
    opts.node_depth_limit = depth;
    opts.file_format = UFBX_FILE_FORMAT_FBX;
    opts.load_external_files = false;
    opts.generate_missing_normals = true;
    opts.clean_skin_weights = true;
    /* glTF space (design 4.1): right-handed Y up, metres, pivots and geometry transforms baked. */
    opts.target_axes = ufbx_axes_right_handed_y_up;
    opts.target_unit_meters = 1.0f;
    opts.space_conversion = UFBX_SPACE_CONVERSION_MODIFY_GEOMETRY;
    opts.pivot_handling = UFBX_PIVOT_HANDLING_ADJUST_TO_PIVOT;
    opts.geometry_transform_handling = UFBX_GEOMETRY_TRANSFORM_HANDLING_MODIFY_GEOMETRY;
    opts.inherit_mode_handling = UFBX_INHERIT_MODE_HANDLING_COMPENSATE;

    ufbx_error load_error;
    ufbx_scene *scene = ufbx_load_memory(data, size, &opts, &load_error);
    if (!scene) {
        if (error && error_capacity > 0) ufbx_format_error(error, (size_t)error_capacity, &load_error);
        return NULL;
    }

    yeti_fbx *fbx = (yeti_fbx *)calloc(1, sizeof(yeti_fbx));
    size_t count = scene->nodes.count;
    if (!fbx || count > (size_t)INT32_MAX / 2) {
        free(fbx);
        ufbx_free_scene(scene);
        copy_string("out of memory", 13, error, error_capacity);
        return NULL;
    }
    fbx->scene = scene;
    fbx->node_map = (int32_t *)malloc((count ? count : 1) * sizeof(int32_t));
    fbx->nodes = (ufbx_node **)malloc((count ? count : 1) * sizeof(ufbx_node *));
    if (!fbx->node_map || !fbx->nodes) {
        yeti_fbx_close(fbx);
        copy_string("out of memory", 13, error, error_capacity);
        return NULL;
    }
    for (size_t i = 0; i < count; i++) {
        ufbx_node *node = scene->nodes.data[i];
        if (node->is_root) {
            fbx->node_map[i] = -1;
        } else {
            fbx->node_map[i] = fbx->node_count;
            fbx->nodes[fbx->node_count++] = node;
        }
    }
    return fbx;
}

YETI_FBX_API void yeti_fbx_close(yeti_fbx *fbx)
{
    if (!fbx) return;
    if (fbx->bake) ufbx_free_baked_anim(fbx->bake);
    if (fbx->scene) ufbx_free_scene(fbx->scene);
    free(fbx->node_map);
    free(fbx->nodes);
    free(fbx);
}

YETI_FBX_API int32_t yeti_fbx_last_error(const yeti_fbx *fbx, char *buffer, int32_t capacity)
{
    if (!fbx) return copy_string("", 0, buffer, capacity);
    return copy_string(fbx->error, strlen(fbx->error), buffer, capacity);
}

YETI_FBX_API int32_t yeti_fbx_scene(const yeti_fbx *fbx, yeti_fbx_scene_info *info)
{
    if (!fbx || !info) return -1;
    const ufbx_scene *s = fbx->scene;
    memset(info, 0, sizeof(*info));
    info->node_count = fbx->node_count;
    info->mesh_count = s->meshes.count > INT32_MAX ? -1 : (int32_t)s->meshes.count;
    info->material_count = s->materials.count > INT32_MAX ? -1 : (int32_t)s->materials.count;
    info->texture_count = s->textures.count > INT32_MAX ? -1 : (int32_t)s->textures.count;
    info->anim_count = s->anim_stacks.count > INT32_MAX ? -1 : (int32_t)s->anim_stacks.count;
    info->blend_shape_count = s->blend_shapes.count > INT32_MAX ? INT32_MAX : (int32_t)s->blend_shapes.count;
    info->warning_count = s->metadata.warnings.count > INT32_MAX ? INT32_MAX : (int32_t)s->metadata.warnings.count;
    info->frames_per_second = (float)s->settings.frames_per_second;
    return (info->mesh_count < 0 || info->material_count < 0 || info->texture_count < 0 || info->anim_count < 0) ? -1 : 0;
}

YETI_FBX_API int32_t yeti_fbx_warning(const yeti_fbx *fbx, int32_t index, char *buffer, int32_t capacity)
{
    if (!fbx || index < 0 || (size_t)index >= fbx->scene->metadata.warnings.count) return -1;
    const ufbx_string *d = &fbx->scene->metadata.warnings.data[index].description;
    return copy_string(d->data, d->length, buffer, capacity);
}

static const ufbx_node *get_node(const yeti_fbx *fbx, int32_t node)
{
    return fbx && node >= 0 && node < fbx->node_count ? fbx->nodes[node] : NULL;
}

static const ufbx_mesh *get_mesh(const yeti_fbx *fbx, int32_t mesh)
{
    return fbx && mesh >= 0 && (size_t)mesh < fbx->scene->meshes.count ? fbx->scene->meshes.data[mesh] : NULL;
}

static int32_t map_node(const yeti_fbx *fbx, const ufbx_node *node)
{
    if (!node || node->typed_id >= fbx->scene->nodes.count) return -1;
    return fbx->node_map[node->typed_id];
}

YETI_FBX_API int32_t yeti_fbx_node_info(const yeti_fbx *fbx, int32_t index, yeti_fbx_node *out)
{
    const ufbx_node *node = get_node(fbx, index);
    if (!node || !out) return -1;
    memset(out, 0, sizeof(*out));
    out->parent = map_node(fbx, node->parent);
    out->mesh = node->mesh && node->mesh->typed_id < fbx->scene->meshes.count ? (int32_t)node->mesh->typed_id : -1;
    out->is_bone = node->bone != NULL;
    const ufbx_transform *t = &node->local_transform;
    out->translation[0] = finite_or(t->translation.x, 0.0f);
    out->translation[1] = finite_or(t->translation.y, 0.0f);
    out->translation[2] = finite_or(t->translation.z, 0.0f);
    out->rotation[0] = finite_or(t->rotation.x, 0.0f);
    out->rotation[1] = finite_or(t->rotation.y, 0.0f);
    out->rotation[2] = finite_or(t->rotation.z, 0.0f);
    out->rotation[3] = finite_or(t->rotation.w, 1.0f);
    out->scale[0] = finite_or(t->scale.x, 1.0f);
    out->scale[1] = finite_or(t->scale.y, 1.0f);
    out->scale[2] = finite_or(t->scale.z, 1.0f);
    return 0;
}

YETI_FBX_API int32_t yeti_fbx_node_name(const yeti_fbx *fbx, int32_t index, char *buffer, int32_t capacity)
{
    const ufbx_node *node = get_node(fbx, index);
    return node ? copy_string(node->name.data, node->name.length, buffer, capacity) : -1;
}

/* Material parts that have triangles; part indices skip the empty ones. */
static const ufbx_mesh_part *get_part(const ufbx_mesh *mesh, int32_t part)
{
    int32_t seen = 0;
    for (size_t i = 0; i < mesh->material_parts.count; i++) {
        const ufbx_mesh_part *p = &mesh->material_parts.data[i];
        if (p->num_triangles == 0) continue;
        if (seen++ == part) return p;
    }
    return NULL;
}

YETI_FBX_API int32_t yeti_fbx_mesh_info(const yeti_fbx *fbx, int32_t index, yeti_fbx_mesh *out)
{
    const ufbx_mesh *mesh = get_mesh(fbx, index);
    if (!mesh || !out) return -1;
    memset(out, 0, sizeof(*out));
    for (size_t i = 0; i < mesh->material_parts.count; i++)
        if (mesh->material_parts.data[i].num_triangles > 0) out->part_count++;
    out->has_normals = mesh->vertex_normal.exists;
    out->has_uv0 = mesh->vertex_uv.exists;
    out->has_uv1 = mesh->uv_sets.count > 1 && mesh->uv_sets.data[1].vertex_uv.exists;
    out->has_colors = mesh->vertex_color.exists;
    out->has_tangents = mesh->vertex_tangent.exists && mesh->vertex_bitangent.exists && mesh->vertex_normal.exists;
    if (mesh->skin_deformers.count > 0) {
        size_t joints = mesh->skin_deformers.data[0]->clusters.count;
        out->joint_count = joints > 65535 ? -1 : (int32_t)joints;
    }
    out->max_face_triangles = mesh->max_face_triangles > INT32_MAX ? -1 : (int32_t)mesh->max_face_triangles;
    return out->joint_count < 0 || out->max_face_triangles < 0 ? -1 : 0;
}

YETI_FBX_API int32_t yeti_fbx_mesh_name(const yeti_fbx *fbx, int32_t index, char *buffer, int32_t capacity)
{
    const ufbx_mesh *mesh = get_mesh(fbx, index);
    return mesh ? copy_string(mesh->name.data, mesh->name.length, buffer, capacity) : -1;
}

YETI_FBX_API int32_t yeti_fbx_part_info(const yeti_fbx *fbx, int32_t mesh_index, int32_t part_index, yeti_fbx_part *out)
{
    const ufbx_mesh *mesh = get_mesh(fbx, mesh_index);
    const ufbx_mesh_part *part = mesh ? get_part(mesh, part_index) : NULL;
    if (!part || !out || part->num_triangles > (size_t)INT32_MAX / 3) return -1;
    out->triangle_count = (int32_t)part->num_triangles;
    out->material = -1;
    if (part->index < mesh->materials.count && mesh->materials.data[part->index])
        out->material = (int32_t)mesh->materials.data[part->index]->typed_id;
    return 0;
}

static void fill_skin(const ufbx_skin_deformer *skin, const ufbx_mesh *mesh, size_t corner, yeti_fbx_vertex *v)
{
    if (corner >= mesh->vertex_indices.count) return;
    uint32_t vertex = mesh->vertex_indices.data[corner];
    if (vertex >= skin->vertices.count) return;
    const ufbx_skin_vertex *sv = &skin->vertices.data[vertex];
    if ((size_t)sv->weight_begin + sv->num_weights > skin->weights.count) return;

    /* Keep the 4 strongest influences (ufbx usually sorts them, but don't rely on it). */
    float best_w[4] = { 0, 0, 0, 0 };
    uint32_t best_j[4] = { 0, 0, 0, 0 };
    for (uint32_t i = 0; i < sv->num_weights; i++) {
        const ufbx_skin_weight *w = &skin->weights.data[sv->weight_begin + i];
        float weight = finite_or(w->weight, 0.0f);
        if (weight <= 0.0f || w->cluster_index >= skin->clusters.count || w->cluster_index > 65535) continue;
        for (int slot = 0; slot < 4; slot++) {
            if (weight > best_w[slot]) {
                for (int k = 3; k > slot; k--) { best_w[k] = best_w[k - 1]; best_j[k] = best_j[k - 1]; }
                best_w[slot] = weight;
                best_j[slot] = w->cluster_index;
                break;
            }
        }
    }
    float total = best_w[0] + best_w[1] + best_w[2] + best_w[3];
    if (total <= 0.0f) {
        /* No influence: glTF needs weights that sum to 1, so bind to the first joint. */
        v->weights[0] = 1.0f;
        return;
    }
    for (int k = 0; k < 4; k++) {
        v->weights[k] = best_w[k] / total;
        v->joints[k] = best_w[k] > 0.0f ? (uint16_t)best_j[k] : 0;
    }
}

YETI_FBX_API int32_t yeti_fbx_part_vertices(yeti_fbx *fbx, int32_t mesh_index, int32_t part_index, yeti_fbx_vertex *out, int32_t capacity)
{
    const ufbx_mesh *mesh = get_mesh(fbx, mesh_index);
    const ufbx_mesh_part *part = mesh ? get_part(mesh, part_index) : NULL;
    if (!part || !out || capacity < 0) return -1;
    if (part->num_triangles > (size_t)INT32_MAX / 3 || part->num_triangles * 3 > (size_t)capacity) return -1;
    if (mesh->max_face_triangles == 0 || mesh->max_face_triangles > ((size_t)SIZE_MAX / sizeof(uint32_t)) / 3) return -1;

    uint32_t *tri = (uint32_t *)malloc(mesh->max_face_triangles * 3 * sizeof(uint32_t));
    if (!tri) { set_error(fbx, "out of memory"); return -1; }

    const ufbx_skin_deformer *skin = mesh->skin_deformers.count > 0 ? mesh->skin_deformers.data[0] : NULL;
    const ufbx_vertex_vec2 *uv1 = mesh->uv_sets.count > 1 ? &mesh->uv_sets.data[1].vertex_uv : NULL;
    size_t written = 0;
    for (size_t f = 0; f < part->face_indices.count; f++) {
        uint32_t face_index = part->face_indices.data[f];
        if (face_index >= mesh->faces.count) continue;
        ufbx_face face = mesh->faces.data[face_index];
        if (face.num_indices < 3) continue;
        uint32_t triangles = ufbx_triangulate_face(tri, mesh->max_face_triangles * 3, mesh, face);
        for (uint32_t c = 0; c < triangles * 3; c++) {
            if (written >= (size_t)capacity) { free(tri); set_error(fbx, "triangle count mismatch"); return -1; }
            size_t corner = tri[c];
            yeti_fbx_vertex *v = &out[written++];
            memset(v, 0, sizeof(*v));
            v->color[0] = v->color[1] = v->color[2] = v->color[3] = 1.0f;
            get_vec3(&mesh->vertex_position, corner, v->position);
            get_vec3(&mesh->vertex_normal, corner, v->normal);
            if (get_vec2(&mesh->vertex_uv, corner, v->uv0)) v->uv0[1] = 1.0f - v->uv0[1];
            if (uv1 && get_vec2(uv1, corner, v->uv1)) v->uv1[1] = 1.0f - v->uv1[1];
            get_vec4(&mesh->vertex_color, corner, v->color);
            float t[3], b[3];
            if (get_vec3(&mesh->vertex_tangent, corner, t) && get_vec3(&mesh->vertex_bitangent, corner, b)) {
                const float *n = v->normal;
                float cx = n[1] * t[2] - n[2] * t[1], cy = n[2] * t[0] - n[0] * t[2], cz = n[0] * t[1] - n[1] * t[0];
                v->tangent[0] = t[0]; v->tangent[1] = t[1]; v->tangent[2] = t[2];
                v->tangent[3] = (cx * b[0] + cy * b[1] + cz * b[2]) < 0.0f ? -1.0f : 1.0f;
            }
            if (skin) fill_skin(skin, mesh, corner, v);
        }
    }
    free(tri);
    return (int32_t)written;
}

static void write_matrix(const ufbx_matrix *m, float *out)
{
    /* glTF: column major 4x4. ufbx: 3x4 column major (cols[0..3]). */
    for (int c = 0; c < 4; c++) {
        out[c * 4 + 0] = finite_or(m->cols[c].x, 0.0f);
        out[c * 4 + 1] = finite_or(m->cols[c].y, 0.0f);
        out[c * 4 + 2] = finite_or(m->cols[c].z, 0.0f);
        out[c * 4 + 3] = c == 3 ? 1.0f : 0.0f;
    }
}

YETI_FBX_API int32_t yeti_fbx_skin_joints(const yeti_fbx *fbx, int32_t mesh_index, int32_t *nodes, float *inverse_bind, int32_t capacity)
{
    const ufbx_mesh *mesh = get_mesh(fbx, mesh_index);
    if (!mesh) return -1;
    if (mesh->skin_deformers.count == 0) return 0;
    const ufbx_skin_deformer *skin = mesh->skin_deformers.data[0];
    if (skin->clusters.count > 65535) return -1;
    int32_t count = (int32_t)skin->clusters.count;
    if (!nodes || !inverse_bind) return count;
    if (capacity < count) return -1;
    for (int32_t j = 0; j < count; j++) {
        const ufbx_skin_cluster *cluster = skin->clusters.data[j];
        nodes[j] = map_node(fbx, cluster->bone_node);
        write_matrix(&cluster->geometry_to_bone, inverse_bind + (size_t)j * 16);
    }
    return count;
}

static int32_t texture_index(const yeti_fbx *fbx, const ufbx_texture *texture)
{
    return texture && texture->typed_id < fbx->scene->textures.count ? (int32_t)texture->typed_id : -1;
}

YETI_FBX_API int32_t yeti_fbx_material_info(const yeti_fbx *fbx, int32_t index, yeti_fbx_material *out)
{
    if (!fbx || !out || index < 0 || (size_t)index >= fbx->scene->materials.count) return -1;
    const ufbx_material *m = fbx->scene->materials.data[index];
    memset(out, 0, sizeof(*out));
    out->has_pbr = m->features.pbr.enabled;

    /* Base colour: the PBR map when set (ufbx also fills it from Lambert/Phong), else the FBX diffuse. */
    const ufbx_material_map *base = m->pbr.base_color.has_value ? &m->pbr.base_color : &m->fbx.diffuse_color;
    float factor = 1.0f;
    if (m->pbr.base_color.has_value && m->pbr.base_factor.has_value) factor = finite_or(m->pbr.base_factor.value_real, 1.0f);
    else if (!m->pbr.base_color.has_value && m->fbx.diffuse_factor.has_value) factor = finite_or(m->fbx.diffuse_factor.value_real, 1.0f);
    out->base_color[0] = base->has_value ? finite_or(base->value_vec3.x, 1.0f) * factor : 1.0f;
    out->base_color[1] = base->has_value ? finite_or(base->value_vec3.y, 1.0f) * factor : 1.0f;
    out->base_color[2] = base->has_value ? finite_or(base->value_vec3.z, 1.0f) * factor : 1.0f;
    out->opacity = m->pbr.opacity.has_value ? finite_or(m->pbr.opacity.value_real, 1.0f) : 1.0f;
    out->base_color[3] = out->opacity;
    out->metallic = m->pbr.metalness.has_value ? finite_or(m->pbr.metalness.value_real, 0.0f) : 0.0f;
    out->roughness = m->pbr.roughness.has_value ? finite_or(m->pbr.roughness.value_real, 1.0f) : 1.0f;
    float emission = m->pbr.emission_factor.has_value ? finite_or(m->pbr.emission_factor.value_real, 1.0f) : 1.0f;
    if (m->pbr.emission_color.has_value) {
        out->emissive[0] = finite_or(m->pbr.emission_color.value_vec3.x, 0.0f) * emission;
        out->emissive[1] = finite_or(m->pbr.emission_color.value_vec3.y, 0.0f) * emission;
        out->emissive[2] = finite_or(m->pbr.emission_color.value_vec3.z, 0.0f) * emission;
    }

    out->base_texture = texture_index(fbx, m->pbr.base_color.texture ? m->pbr.base_color.texture : m->fbx.diffuse_color.texture);
    out->normal_texture = texture_index(fbx, m->pbr.normal_map.texture ? m->pbr.normal_map.texture : m->fbx.normal_map.texture);
    out->emissive_texture = texture_index(fbx, m->pbr.emission_color.texture ? m->pbr.emission_color.texture : m->fbx.emission_color.texture);
    return 0;
}

YETI_FBX_API int32_t yeti_fbx_material_name(const yeti_fbx *fbx, int32_t index, char *buffer, int32_t capacity)
{
    if (!fbx || index < 0 || (size_t)index >= fbx->scene->materials.count) return -1;
    const ufbx_string *n = &fbx->scene->materials.data[index]->name;
    return copy_string(n->data, n->length, buffer, capacity);
}

YETI_FBX_API int32_t yeti_fbx_texture_path(const yeti_fbx *fbx, int32_t index, char *buffer, int32_t capacity)
{
    if (!fbx || index < 0 || (size_t)index >= fbx->scene->textures.count) return -1;
    const ufbx_texture *t = fbx->scene->textures.data[index];
    const ufbx_string *s = t->relative_filename.length > 0 ? &t->relative_filename : &t->filename;
    return copy_string(s->data, s->length, buffer, capacity);
}

YETI_FBX_API int64_t yeti_fbx_texture_content(const yeti_fbx *fbx, int32_t index, void *buffer, int64_t capacity)
{
    if (!fbx || index < 0 || (size_t)index >= fbx->scene->textures.count) return -1;
    const ufbx_blob *content = &fbx->scene->textures.data[index]->content;
    if (content->size > (size_t)INT64_MAX) return -1;
    if (buffer && capacity > 0 && content->data) {
        size_t n = content->size < (size_t)capacity ? content->size : (size_t)capacity;
        memcpy(buffer, content->data, n);
    }
    return (int64_t)content->size;
}

YETI_FBX_API int32_t yeti_fbx_anim_name(const yeti_fbx *fbx, int32_t index, char *buffer, int32_t capacity)
{
    if (!fbx || index < 0 || (size_t)index >= fbx->scene->anim_stacks.count) return -1;
    const ufbx_string *n = &fbx->scene->anim_stacks.data[index]->name;
    return copy_string(n->data, n->length, buffer, capacity);
}

YETI_FBX_API int32_t yeti_fbx_anim_bake(yeti_fbx *fbx, int32_t index, double sample_rate, int32_t max_keys)
{
    if (!fbx) return -1;
    if (index < 0 || (size_t)index >= fbx->scene->anim_stacks.count) { set_error(fbx, "animation index out of range"); return -1; }
    if (!(sample_rate > 0.0 && sample_rate <= 1000.0)) { set_error(fbx, "sample rate must be in (0, 1000]"); return -1; }
    if (fbx->bake) { ufbx_free_baked_anim(fbx->bake); fbx->bake = NULL; }

    ufbx_bake_opts opts;
    memset(&opts, 0, sizeof(opts));
    opts.resample_rate = sample_rate;
    opts.minimum_sample_rate = sample_rate;
    opts.maximum_sample_rate = sample_rate;
    opts.trim_start_time = true;
    opts.max_keyframe_segments = max_keys > 0 ? (size_t)max_keys : 0;
    opts.temp_allocator.memory_limit = (size_t)512 * 1024 * 1024;
    opts.result_allocator.memory_limit = (size_t)512 * 1024 * 1024;

    ufbx_error error;
    fbx->bake = ufbx_bake_anim(fbx->scene, fbx->scene->anim_stacks.data[index]->anim, &opts, &error);
    if (!fbx->bake) {
        char message[512];
        ufbx_format_error(message, sizeof(message), &error);
        set_error(fbx, message);
        return -1;
    }
    fbx->max_keys = max_keys;
    if (fbx->bake->nodes.count > INT32_MAX) { set_error(fbx, "too many animated nodes"); return -1; }
    return (int32_t)fbx->bake->nodes.count;
}

YETI_FBX_API float yeti_fbx_baked_duration(const yeti_fbx *fbx)
{
    return fbx && fbx->bake ? (float)fbx->bake->playback_duration : 0.0f;
}

static const ufbx_baked_node *get_baked(const yeti_fbx *fbx, int32_t index)
{
    return fbx && fbx->bake && index >= 0 && (size_t)index < fbx->bake->nodes.count ? &fbx->bake->nodes.data[index] : NULL;
}

static int32_t clamp_count(size_t count) { return count > INT32_MAX ? INT32_MAX : (int32_t)count; }

YETI_FBX_API int32_t yeti_fbx_baked_node_info(const yeti_fbx *fbx, int32_t index, yeti_fbx_baked_node *out)
{
    const ufbx_baked_node *b = get_baked(fbx, index);
    if (!b || !out) return -1;
    memset(out, 0, sizeof(*out));
    out->node = b->typed_id < fbx->scene->nodes.count ? fbx->node_map[b->typed_id] : -1;
    out->translation_keys = clamp_count(b->translation_keys.count);
    out->rotation_keys = clamp_count(b->rotation_keys.count);
    out->scale_keys = clamp_count(b->scale_keys.count);
    out->constant_translation = b->constant_translation;
    out->constant_rotation = b->constant_rotation;
    out->constant_scale = b->constant_scale;
    return 0;
}

YETI_FBX_API int32_t yeti_fbx_baked_keys(const yeti_fbx *fbx, int32_t index, int32_t channel, float *times, float *values, int32_t capacity)
{
    const ufbx_baked_node *b = get_baked(fbx, index);
    if (!b || !times || !values || capacity < 0) return -1;
    if (channel == 1) {
        if (b->rotation_keys.count > (size_t)capacity) return -1;
        for (size_t i = 0; i < b->rotation_keys.count; i++) {
            const ufbx_baked_quat *k = &b->rotation_keys.data[i];
            times[i] = (float)k->time;
            values[i * 4 + 0] = finite_or(k->value.x, 0.0f);
            values[i * 4 + 1] = finite_or(k->value.y, 0.0f);
            values[i * 4 + 2] = finite_or(k->value.z, 0.0f);
            values[i * 4 + 3] = finite_or(k->value.w, 1.0f);
        }
        return (int32_t)b->rotation_keys.count;
    }
    if (channel != 0 && channel != 2) return -1;
    const ufbx_baked_vec3_list *keys = channel == 0 ? &b->translation_keys : &b->scale_keys;
    float fallback = channel == 2 ? 1.0f : 0.0f;
    if (keys->count > (size_t)capacity) return -1;
    for (size_t i = 0; i < keys->count; i++) {
        const ufbx_baked_vec3 *k = &keys->data[i];
        times[i] = (float)k->time;
        values[i * 3 + 0] = finite_or(k->value.x, fallback);
        values[i * 3 + 1] = finite_or(k->value.y, fallback);
        values[i * 3 + 2] = finite_or(k->value.z, fallback);
    }
    return (int32_t)keys->count;
}
