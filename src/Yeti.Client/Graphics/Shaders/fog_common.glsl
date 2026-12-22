// fog_common.glsl: volumetric fog (M22 S8, D-076), shared by the fog kernels (fog_inject, fog_scatter, fog_integrate).
// The froxel grid and its depth slicing, mirrored by FroxelMath.cs (the CPU reference the tests check) and by
// yeti_fog.glsl (the surfaces' lookup). FroxelFog.cs sets the uniforms.
//
// Slice boundary k sits at view depth near * exp(k / sliceScale) (k >= 1; the light clusters' logarithmic slicing) and
// boundary 0 at depth 0; inside slice 0 the slice coordinate is linear in depth. A froxel's sample point is its centre
// plus this frame's jitter (temporal anti-aliasing only).
#ifndef FOG_COMMON_GLSL
#define FOG_COMMON_GLSL

#ifdef YETI_V2
// M23b B5a: the v2 kernels read these from their draw record (KernelTwin). The record's include names them as macros, which
// would clash with struct members and parameters of the same names (yeti_clusters.glsl's grid, eye, forward), so here
// they are globals that each kernel's main fills first (fogLoadView).
#include "yeti_v2_draw.glsl"
#undef invViewProj
#undef eye
#undef forward
#undef slicing
#undef grid
#undef jitter
mat4 invViewProj;
vec4 eye;
vec4 forward;
vec4 slicing;
ivec4 grid;
vec4 jitter;
void fogLoadView()
{
    invViewProj = yetiDraw.invViewProj;
    eye = yetiDraw.eye;
    forward = yetiDraw.forward;
    slicing = yetiDraw.slicing;
    grid = yetiDraw.grid;
    jitter = yetiDraw.jitter;
}
// The fog's 3D storage images through the heap (one declaration serves reads and writes; the record names them by v1 slot).
layout(set = 0, binding = 2, rgba16f) uniform image3D yetiFogImages3D[];
#define yetiFogImage3D(slot) (yetiFogImages3D[yetiDraw.yetiImages[slot]])
#else
uniform mat4 invViewProj;   // clip to world (the camera as built, without TAA's jitter)
uniform vec4 eye;           // xyz: the camera's position, w: scaled time (s)
uniform vec4 forward;       // xyz: the camera's forward axis (normalized), w: the volume's far depth (m)
uniform vec4 slicing;       // x: the slicing's start depth, y: slices / ln(far / start), z: boundary 1's depth, w: unused
uniform ivec4 grid;         // tiles across, tiles up, slices, unused
uniform vec4 jitter;        // xyz: this frame's sample offset inside each froxel (-0.5..0.5), w: unused
#endif

const float FOG_PI = 3.14159265359;

// The view depth of slice boundary k (continuous).
float fogBoundaryDepth(float k)
{
    if (k <= 0.0) return 0.0;
    if (k < 1.0) return k * slicing.z;
    return slicing.x * exp(k / slicing.y);
}

float fogDepth(vec3 p)
{
    return dot(p - eye.xyz, forward.xyz);
}

vec3 fogUnproject(vec2 ndc, float z)
{
    vec4 p = invViewProj * vec4(ndc, z, 1.0);
    return p.xyz / p.w;
}

// The point at view depth d on the line through a and b.
vec3 fogAtDepth(vec3 a, vec3 b, float d)
{
    float da = fogDepth(a);
    float db = fogDepth(b);
    return mix(a, b, (d - da) / (db - da));
}

// The world position of froxel id's sample point (its centre plus the jitter).
vec3 fogFroxelWorld(ivec3 id)
{
    vec2 uv = (vec2(id.xy) + 0.5 + jitter.xy) / vec2(grid.xy);
    vec2 ndc = uv * 2.0 - 1.0;
    return fogAtDepth(fogUnproject(ndc, -1.0), fogUnproject(ndc, 1.0), fogBoundaryDepth(float(id.z) + 0.5 + jitter.z));
}

// Henyey-Greenstein: per steradian, cosTheta 1 when the light carries on straight towards the eye.
float fogPhase(float g, float cosTheta)
{
    float g2 = g * g;
    return (1.0 - g2) / (4.0 * FOG_PI * pow(max(1.0 + g2 - 2.0 * g * cosTheta, 1e-4), 1.5));
}
#endif
