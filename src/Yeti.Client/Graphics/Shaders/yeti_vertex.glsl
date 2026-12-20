// Yeti vertex helpers, shared by the built-in lit and shadow vertex shaders. A surface shader's own .vert gets them with
//     #include "yeti_vertex.glsl"
// right after its #version line (the engine expands the include). They make the shader work with instanced draws
// (automatic batching and RenderPass.MeshInstanced) and in the shadow passes. Don't redeclare the names below.
//
// Per vertex:   vec3 position = vertexPosition; vec3 normal = vertexNormal;
//               yetiDeform(position, normal);                 // the skinning hook
//               vec4 world = yetiModelMatrix() * vec4(position, 1.0);
//               gl_Position = yetiClipPosition(position, world.xyz);
// The shadow variant of a surface shader is compiled from the same .vert with SHADOW_PASS defined.
#ifndef YETI_VERTEX_GLSL
#define YETI_VERTEX_GLSL

// Per-instance data of instanced draws, at fixed attribute locations above raylib's (0..9): the model matrix
// (System.Numerics order, uploaded as it is, which is GLSL's column-major) and an RGBA tint (and, in skinned variants,
// the first bone at location 15, below).
layout(location = 10) in mat4 instanceTransform; // 10..13
layout(location = 14) in vec4 instanceColor;

uniform mat4 mvp;
uniform mat4 matModel;
uniform mat4 matNormal;
uniform mat4 matView;
uniform mat4 matProjection;
uniform int instancing;   // 1 in instanced draws: the model matrix and tint come from the instance attributes

mat4 yetiModelMatrix()
{
    return instancing != 0 ? instanceTransform : matModel;
}

mat3 yetiNormalMatrix()
{
    return instancing != 0 ? transpose(inverse(mat3(instanceTransform))) : mat3(matNormal);
}

vec4 yetiInstanceColor()
{
    return instancing != 0 ? instanceColor : vec4(1.0);
}

#ifdef YETI_GBUFFER
// M22 S4 (motion vectors, SDL3). The data lives in a texture (RGBA32F on unit 9, 256 texels per row), not in uniforms:
// SDL3 gives a program 4 KB of uniforms, which the lights fill. yetiMotion: x the camera's first texel (last frame's
// view-projection as drawn without jitter in 4 texels, the reflections' mode, their rect), y the draw's last model
// matrix (4 texels; -1: it didn't move, or an instanced draw, whose motion is the camera's), z its first bone in last
// frame's palette (-1: this frame's). x is -1 outside a camera that writes motion vectors.
uniform sampler2D yetiMotionData;
uniform ivec4 yetiMotion;

vec4 yetiMotionTexel(int i)
{
    return texelFetch(yetiMotionData, ivec2(i & 255, i >> 8), 0);
}

mat4 yetiMotionMatrix(int i)
{
    return mat4(yetiMotionTexel(i), yetiMotionTexel(i + 1), yetiMotionTexel(i + 2), yetiMotionTexel(i + 3));
}

// Last frame's model matrix of the draw.
mat4 yetiPrevModelMatrix()
{
    return instancing != 0 || yetiMotion.y < 0 ? yetiModelMatrix() : yetiMotionMatrix(yetiMotion.y);
}

#ifdef YETI_MOTION_OUTPUTS
// lit.frag's motion vector and reflection inputs.
out vec3 yetiPrevObjectClip;  // where the surface point was last frame (clip x, y, w)
out vec3 yetiPrevCameraClip;  // where the camera's own motion alone puts it (this frame's world position, last frame's view)
flat out vec4 yetiSsrView;    // the camera's viewport in last frame's reflections: uv min, size
flat out vec2 yetiSsrMode;    // x: 1 when last frame's reflections are bound, y: their intensity

// Writes the motion outputs from this frame's and last frame's world positions of the vertex.
void yetiWriteMotion(vec3 world, vec3 previousWorld)
{
    if (yetiMotion.x < 0)
    {
        yetiPrevObjectClip = yetiPrevCameraClip = vec3(0.0);
        yetiSsrView = vec4(0.0);
        yetiSsrMode = vec2(0.0);
        return;
    }
    mat4 viewProjection = yetiMotionMatrix(yetiMotion.x);
    vec4 a = viewProjection * vec4(previousWorld, 1.0);
    vec4 b = viewProjection * vec4(world, 1.0);
    yetiPrevObjectClip = a.xyw;
    yetiPrevCameraClip = b.xyw;
    yetiSsrMode = yetiMotionTexel(yetiMotion.x + 4).xy;
    yetiSsrView = yetiMotionTexel(yetiMotion.x + 5);
}
#endif
#endif

// Skinning hook: deforms the object-space position and normal before the model transform. Empty (free) unless the
// engine compiles the shader's skinned variant (YETI_SKINNING defined), which it does on demand for animated models.
// Then it blends up to 4 bones per vertex: indices and weights come from raylib's attributes at locations 6 and 7, the
// skin matrices from the bone texture (RGBA32F on unit 13, 3 texels per bone: the matrix's top three rows, 256 bones
// per texel row), starting at the draw's bone offset (the yetiBoneOffset uniform, or per instance in instanced draws).
// Cost: 12 texelFetch and ~40 ALU per vertex; one vertex-stage uniform, no fragment-stage uniforms.
#ifdef YETI_SKINNING
layout(location = 6) in vec4 vertexBoneIndices;
layout(location = 7) in vec4 vertexBoneWeights;
layout(location = 15) in float instanceBoneOffset;
uniform sampler2D yetiBones;
uniform int yetiBoneOffset;

void yetiDeform(inout vec3 position, inout vec3 normal)
{
    int base = instancing != 0 ? int(instanceBoneOffset + 0.5) : yetiBoneOffset;
    vec4 r0 = vec4(0.0);
    vec4 r1 = vec4(0.0);
    vec4 r2 = vec4(0.0);
    float total = 0.0;
    for (int k = 0; k < 4; k++)
    {
        float w = vertexBoneWeights[k];
        if (w <= 0.0) continue;
        int bone = base + int(vertexBoneIndices[k] + 0.5);
        ivec2 at = ivec2((bone & 255) * 3, bone >> 8);
        r0 += w * texelFetch(yetiBones, at, 0);
        r1 += w * texelFetch(yetiBones, at + ivec2(1, 0), 0);
        r2 += w * texelFetch(yetiBones, at + ivec2(2, 0), 0);
        total += w;
    }
    if (total <= 0.0) return; // a vertex no bone moves
    r0 /= total;
    r1 /= total;
    r2 /= total;
    vec4 p = vec4(position, 1.0);
    position = vec3(dot(r0, p), dot(r1, p), dot(r2, p));
    normal = vec3(dot(r0.xyz, normal), dot(r1.xyz, normal), dot(r2.xyz, normal));
}

// The skinning hook with a tangent (M22 S2: normal maps): the tangent turns by the blended bones' linear part, as the
// normal does. Fetches the bones twice; only skinned variants pay for it.
void yetiDeform(inout vec3 position, inout vec3 normal, inout vec3 tangent)
{
    vec3 origin = vec3(0.0);
    yetiDeform(origin, tangent);
    yetiDeform(position, normal);
}

#ifdef YETI_GBUFFER
// M22 S4: the position as last frame's bones placed it (the previous palette on unit 10, from the entity's previous
// first bone, yetiMotion.z; -1, or an instanced draw, uses this frame's bones).
uniform sampler2D yetiPrevBones;

void yetiDeformPrevious(inout vec3 position)
{
    vec3 normal = vec3(0.0, 1.0, 0.0);
    if (instancing != 0 || yetiMotion.z < 0)
    {
        yetiDeform(position, normal);
        return;
    }
    vec4 r0 = vec4(0.0);
    vec4 r1 = vec4(0.0);
    vec4 r2 = vec4(0.0);
    float total = 0.0;
    for (int k = 0; k < 4; k++)
    {
        float w = vertexBoneWeights[k];
        if (w <= 0.0) continue;
        int bone = yetiMotion.z + int(vertexBoneIndices[k] + 0.5);
        ivec2 at = ivec2((bone & 255) * 3, bone >> 8);
        r0 += w * texelFetch(yetiPrevBones, at, 0);
        r1 += w * texelFetch(yetiPrevBones, at + ivec2(1, 0), 0);
        r2 += w * texelFetch(yetiPrevBones, at + ivec2(2, 0), 0);
        total += w;
    }
    if (total <= 0.0) return;
    vec4 p = vec4(position, 1.0);
    position = vec3(dot(r0, p), dot(r1, p), dot(r2, p)) / total;
}
#endif
#else
void yetiDeform(inout vec3 position, inout vec3 normal)
{
}

void yetiDeform(inout vec3 position, inout vec3 normal, inout vec3 tangent)
{
}

#ifdef YETI_GBUFFER
void yetiDeformPrevious(inout vec3 position)
{
}
#endif
#endif

// Clip-space position. Non-instanced draws keep raylib's mvp (bit-identical to raylib's own draws); instanced ones
// go through the world position.
vec4 yetiClipPosition(vec3 position, vec3 world)
{
    return instancing != 0 ? matProjection * (matView * vec4(world, 1.0)) : mvp * vec4(position, 1.0);
}

#endif
