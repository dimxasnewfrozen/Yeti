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
//   its first word (instanced draws: 18 words per instance, InstanceData), 7 the first meshlet of this dispatch.
// Culling (CPU reference: MeshletCulling.cs, which the tests compare): the frustum in the object's own space (the planes
// of mvp, so any affine model matrix works), the normal cone in the object's space (meshoptimizer's sphere form, from
// the camera's position there; only when the pipeline culls back faces and the model matrix keeps the winding).
#ifndef YETI_MESHLET_GLSL
#define YETI_MESHLET_GLSL

#define YETI_MESHLET_FRUSTUM 1u
#define YETI_MESHLET_CONE 2u
#define YETI_MESHLET_INSTANCED 4u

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

// meshoptimizer's cone test (sphere form): every triangle of the meshlet faces away from the camera.
bool yetiMeshletBackfacing(vec4 sphere, vec4 cone, vec3 camera)
{
    vec3 d = sphere.xyz - camera;
    return cone.w < 1.0 && dot(d, cone.xyz) >= cone.w * length(d) + sphere.w;
}

#endif
