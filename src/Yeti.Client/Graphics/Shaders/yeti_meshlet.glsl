// yeti_meshlet.glsl: GPU-driven meshlets (M23 A7, D-077), shared by meshlet.task, meshlet.mesh and meshlet_cull.comp.
// Full tier only (shader interface v2). A meshlet draw names its mesh's meshlet buffer in push constants; the buffer
// holds a header, the meshlet records, the meshlets' vertex indices and triangles, and the vertex attributes the mesh
// shader fetches (MeshletBuffer.cs writes it):
//   header words: 0 meshlet count, 1 records, 2 vertex indices, 3 triangles, 4 positions, 5 normals, 6 texture
//   coordinates, 7 colours, 8 tangents (word offsets; ~0u: the mesh has no such stream), 9 vertex count
//   record (12 words): sphere centre xyz and radius, cone axis xyz and cutoff, vertex offset, triangle offset, vertex
//   count, triangle count
// Push words (after the draw record's 0 and 1, yeti_v2_draw.glsl):
//   2 the meshlet buffer's heap index, 3 its meshlet count, 4 flags (YETI_MESHLET_*), 5 and 6 the instance buffer and
//   its first word (instanced draws: 18 words per instance, InstanceData), 7 the first meshlet of this dispatch;
//   M23b B0, two-pass Hi-Z occlusion (MeshletOcclusion.cs): 8 and 9 the visibility buffer's address, 10 this draw's first
//   visibility word (one per meshlet per instance: 1 drawn last frame), 11 the Hi-Z level count, 12 level 0's size
//   (x | y << 16), 13 and 14 level-0 texels per viewport uv (x, y), 15 and 16 the statistics counters' address
//   (YETI_MESHLET_STATS), 17..27 the levels' heap indices (r32f storage images, the farthest linear view depth);
//   the compute fallback (meshlet_cull.comp): 28 and 29 the indirect arguments' address, 30 this draw's count word there,
//   31 its first command's word (5 words per VkDrawIndexedIndirectCommand).
// The two passes (CPU reference: MeshletCulling.TwoPass): the early pass draws the meshlets drawn last frame (or all of
// them without a history) that pass the frustum and cone tests; the Hi-Z is built from the depth that leaves; the late
// pass tests every meshlet against it, stores whether it is visible for next frame, and draws the visible ones the early
// pass didn't. Same tests in both, so every visible meshlet draws exactly once and nothing pops.
// Culling (CPU reference: MeshletCulling.cs, which the tests compare): the frustum in the object's own space (the planes
// of mvp, so any affine model matrix works), the normal cone in the object's space (meshoptimizer's sphere form, from
// the camera's position there; only when the pipeline culls back faces and the model matrix keeps the winding).
#ifndef YETI_MESHLET_GLSL
#define YETI_MESHLET_GLSL

#define YETI_MESHLET_FRUSTUM 1u
#define YETI_MESHLET_CONE 2u
#define YETI_MESHLET_INSTANCED 4u
#define YETI_MESHLET_EARLY 8u
#define YETI_MESHLET_LATE 16u
#define YETI_MESHLET_NO_HISTORY 32u
#define YETI_MESHLET_STATS 64u
#define YETI_MESHLET_MAX_LEVELS 11

#define YETI_MESHLET_GROUP 32
#define YETI_MESHLET_MAX_VERTICES 64
#define YETI_MESHLET_MAX_TRIANGLES 124
#define YETI_MESHLET_NONE 0xFFFFFFFFu
#define YETI_INSTANCE_WORDS 18u

struct YetiMeshlet
{
    vec4 sphere;     // centre, radius
    vec4 cone;       // axis, cutoff
    uvec4 ranges;    // vertex offset, triangle offset, vertex count, triangle count
};

uint yetiMeshletBuffer() { return yetiPushU32(2); }
uint yetiMeshletCount() { return yetiPushU32(3); }
uint yetiMeshletFlags() { return yetiPushU32(4); }

uint yetiMeshletHeader(uint word) { return yetiLoad(yetiMeshletBuffer(), word); }

YetiMeshlet yetiLoadMeshlet(uint index)
{
    uint b = yetiMeshletBuffer();
    uint at = yetiLoad(b, 1u) + index * 12u;
    YetiMeshlet m;
    m.sphere = vec4(yetiLoadFloat(b, at), yetiLoadFloat(b, at + 1u), yetiLoadFloat(b, at + 2u), yetiLoadFloat(b, at + 3u));
    m.cone = vec4(yetiLoadFloat(b, at + 4u), yetiLoadFloat(b, at + 5u), yetiLoadFloat(b, at + 6u), yetiLoadFloat(b, at + 7u));
    m.ranges = uvec4(yetiLoad(b, at + 8u), yetiLoad(b, at + 9u), yetiLoad(b, at + 10u), yetiLoad(b, at + 11u));
    return m;
}

// An instance's model matrix (InstanceData: the matrix as System.Numerics stores it, GLSL's column-major) and tint.
mat4 yetiMeshletInstanceMatrix(uint instance)
{
    uint b = yetiPushU32(5);
    uint at = yetiPushU32(6) + instance * YETI_INSTANCE_WORDS;
    mat4 m;
    for (int c = 0; c < 4; c++)
        m[c] = vec4(yetiLoadFloat(b, at + uint(c) * 4u), yetiLoadFloat(b, at + uint(c) * 4u + 1u), yetiLoadFloat(b, at + uint(c) * 4u + 2u),
            yetiLoadFloat(b, at + uint(c) * 4u + 3u));
    return m;
}

vec4 yetiMeshletInstanceColor(uint instance)
{
    return unpackUnorm4x8(yetiLoad(yetiPushU32(5), yetiPushU32(6) + instance * YETI_INSTANCE_WORDS + 16u));
}

// The frustum test: the sphere against the six planes of a clip matrix (GL clip space, -w <= z <= w, as the engine's
// v1 matrices are), in the sphere's own space.
bool yetiMeshletOutsideFrustum(mat4 clip, vec4 sphere)
{
    vec4 r0 = vec4(clip[0][0], clip[1][0], clip[2][0], clip[3][0]);
    vec4 r1 = vec4(clip[0][1], clip[1][1], clip[2][1], clip[3][1]);
    vec4 r2 = vec4(clip[0][2], clip[1][2], clip[2][2], clip[3][2]);
    vec4 r3 = vec4(clip[0][3], clip[1][3], clip[2][3], clip[3][3]);
    vec4 planes[6] = vec4[6](r3 + r0, r3 - r0, r3 + r1, r3 - r1, r3 + r2, r3 - r2);
    vec4 p = vec4(sphere.xyz, 1.0);
    for (int i = 0; i < 6; i++)
    {
        float len = length(planes[i].xyz);
        if (len > 0.0 && dot(planes[i], p) < -sphere.w * len) return true;
    }
    return false;
}

// The visibility words and the statistics counters (M23b B0), through their buffer addresses.
layout(buffer_reference, std430, buffer_reference_align = 4) buffer YetiMeshletWords { uint words[]; };

uint yetiMeshletHistory(uint slot) { return YetiMeshletWords(yetiPushAddress(8)).words[slot]; }
void yetiMeshletRemember(uint slot, bool visible) { YetiMeshletWords(yetiPushAddress(8)).words[slot] = visible ? 1u : 0u; }
void yetiMeshletStat(uint counter) { atomicAdd(YetiMeshletWords(yetiPushAddress(15)).words[counter], 1u); }

// The statistics counters (MeshletOcclusion.Counters): drawn by the early (or only) pass, drawn by the late pass, hidden by
// the Hi-Z, outside the frustum, facing away.
#define YETI_MESHLET_DRAWN 0u
#define YETI_MESHLET_DRAWN_LATE 1u
#define YETI_MESHLET_OCCLUDED 2u
#define YETI_MESHLET_FRUSTUM_CULLED 3u
#define YETI_MESHLET_CONE_CULLED 4u

float yetiMeshletHiZ(int level, ivec2 texel) { return yetiImageLoadR32f(yetiPushU32(17 + level), texel); }

// Whether a sphere (world centre, radius) is hidden behind the Hi-Z: its nearest view depth is beyond the farthest depth
// in the level-texels its screen rectangle covers, at the level where that is at most 2×2 (GPU foliage's test, M22 S7).
// Conservative: anything near the camera, off screen or wider than the coarsest level counts as visible. viewProjection
// and view are the draw's (as drawn, so NDC maps to the depth texture's texels as the Hi-Z kernels read it).
bool yetiMeshletOccluded(vec3 center, float radius, mat4 view, mat4 viewProjection)
{
    float nearest = -(view * vec4(center, 1.0)).z - radius;
    if (nearest <= 0.05) return false;
    vec4 clip = viewProjection * vec4(center, 1.0);
    if (clip.w <= 1e-4) return false;
    vec2 ndc = clip.xy / clip.w;
    // The rectangle's half size at the sphere's nearest w (a perspective projection grows it there).
    float wNear = clip.w - radius * length(vec3(viewProjection[0][3], viewProjection[1][3], viewProjection[2][3]));
    if (wNear <= 1e-4) return false;
    vec2 extent = radius * vec2(abs(viewProjection[0][0]) + abs(viewProjection[1][0]) + abs(viewProjection[2][0]),
        abs(viewProjection[0][1]) + abs(viewProjection[1][1]) + abs(viewProjection[2][1])) / wNear;
    vec2 lo = ndc - extent, hi = ndc + extent;
    if (any(lessThan(lo, vec2(-1.0))) || any(greaterThan(hi, vec2(1.0)))) return false;
    int levels = int(yetiPushU32(11));
    if (levels == 0) return false; // no pyramid this time: the late pass draws whatever the early pass didn't
    vec2 scale = vec2(yetiPushF32(13), yetiPushF32(14));
    vec2 t0 = (lo * 0.5 + 0.5) * scale, t1 = (hi * 0.5 + 0.5) * scale;
    ivec2 i0 = ivec2(floor(min(t0, t1))), i1 = ivec2(floor(max(t0, t1)));
    int level = 0;
    while ((i1.x - i0.x > 1 || i1.y - i0.y > 1) && level < levels - 1)
    {
        level++;
        i0 >>= 1;
        i1 >>= 1;
    }
    if (i1.x - i0.x > 1 || i1.y - i0.y > 1) return false;
    uint packed = yetiPushU32(12);
    ivec2 size = max(ivec2(int(packed & 0xFFFFu), int(packed >> 16)) >> level, ivec2(1));
    i0 = clamp(i0, ivec2(0), size - 1);
    i1 = clamp(i1, ivec2(0), size - 1);
    float farthest = 0.0;
    for (int y = i0.y; y <= i1.y; y++)
        for (int x = i0.x; x <= i1.x; x++) farthest = max(farthest, yetiMeshletHiZ(level, ivec2(x, y)));
    return nearest > farthest;
}

// meshoptimizer's cone test (sphere form): every triangle of the meshlet faces away from the camera.
bool yetiMeshletBackfacing(vec4 sphere, vec4 cone, vec3 camera)
{
    vec3 d = sphere.xyz - camera;
    return cone.w < 1.0 && dot(d, cone.xyz) >= cone.w * length(d) + sphere.w;
}

// What one pass does with meshlet `index` of instance `instance` (the task stage and the compute fallback share it): the
// frustum and cone tests, and with two-pass occlusion the history (early) or the Hi-Z test and the new history (late);
// counted with YETI_MESHLET_STATS. clip, model, camera (in the object's space), cones and scale are the object's
// (meshlet.task's shared values). True: draw it in this pass.
bool yetiMeshletDecide(YetiMeshlet m, uint index, uint instance, uint flags, mat4 clip, mat4 model, vec3 camera, bool cones, float scale)
{
    bool frustum = (flags & YETI_MESHLET_FRUSTUM) != 0u && yetiMeshletOutsideFrustum(clip, m.sphere);
    bool cone = !frustum && cones && yetiMeshletBackfacing(m.sphere, m.cone, camera);
    bool stats = (flags & YETI_MESHLET_STATS) != 0u;
    if ((flags & (YETI_MESHLET_EARLY | YETI_MESHLET_LATE)) == 0u)
    {
        // One pass (no occlusion: shadow atlases, draws that don't write depth).
        if (stats) yetiMeshletStat(frustum ? YETI_MESHLET_FRUSTUM_CULLED : cone ? YETI_MESHLET_CONE_CULLED : YETI_MESHLET_DRAWN);
        return !frustum && !cone;
    }
    uint slot = yetiPushU32(10) + instance * yetiMeshletCount() + index;
    // Drawn last frame; without a history (a new view or buffer) every meshlet counts as drawn.
    bool history = (flags & YETI_MESHLET_NO_HISTORY) != 0u || yetiMeshletHistory(slot) != 0u;
    if ((flags & YETI_MESHLET_EARLY) != 0u)
    {
        bool early = history && !frustum && !cone;
        if (stats && early) yetiMeshletStat(YETI_MESHLET_DRAWN);
        return early;
    }
    bool visible = !frustum && !cone
        && !yetiMeshletOccluded((model * vec4(m.sphere.xyz, 1.0)).xyz, m.sphere.w * scale, matView, matProjection * matView);
    yetiMeshletRemember(slot, visible);
    // The early pass drew what passed the same tests with a history: draw only the rest.
    bool late = visible && !history;
    if (stats)
    {
        if (frustum) yetiMeshletStat(YETI_MESHLET_FRUSTUM_CULLED);
        else if (cone) yetiMeshletStat(YETI_MESHLET_CONE_CULLED);
        else if (late) yetiMeshletStat(YETI_MESHLET_DRAWN_LATE);
        else if (!history) yetiMeshletStat(YETI_MESHLET_OCCLUDED);
    }
    return late;
}

// The object's culling values (meshlet.task's shared ones): its model matrix, clip matrix, the camera in its space,
// whether the cones may cull, and its largest axis scale (a bounding sphere's radius in the world).
void yetiMeshletObject(uint flags, uint instance, out mat4 model, out mat4 clip, out vec3 camera, out bool cones, out float scale)
{
    model = (flags & YETI_MESHLET_INSTANCED) != 0u ? yetiMeshletInstanceMatrix(instance) : matModel;
    clip = (flags & YETI_MESHLET_INSTANCED) != 0u ? matProjection * matView * model : mvp;
    // The cone test is affine-invariant for a model matrix that keeps the winding.
    vec3 eye = -(transpose(mat3(matView)) * matView[3].xyz);
    camera = (inverse(model) * vec4(eye, 1.0)).xyz;
    cones = (flags & YETI_MESHLET_CONE) != 0u && determinant(mat3(model)) > 0.0;
    scale = sqrt(max(dot(model[0].xyz, model[0].xyz), max(dot(model[1].xyz, model[1].xyz), dot(model[2].xyz, model[2].xyz))));
}

#endif
