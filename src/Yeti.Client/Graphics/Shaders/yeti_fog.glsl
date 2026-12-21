// yeti_fog.glsl: volumetric fog (M22 S8, D-076), included by yeti_lighting.glsl, sky.frag and the GPU particles. The
// engine expands it only on devices with 3D storage textures (SDL3: GpuCaps.StorageTextures3D); elsewhere it is empty
// and YETI_FOG_VOLUME stays undefined, so yetiFog keeps the distance fog. FroxelFog.cs binds the slots below in every
// camera section: the fog's view header (storage buffer 12) and its integrated volume (storage texture 12, read with
// imageLoad: SDL_gpu can't sample a texture graphics stages also read as storage, and no texture unit is free).
//     bool yetiFogVolumeActive()                       whether this camera has a fog volume this frame
//     vec4 yetiFogAt(vec3 position)                    the fog between the camera and position: rgb the light it
//                                                      scatters towards the eye (linear), a the transmittance
//     vec3 yetiFogVolumeApply(vec3 color, vec3 position)  color (display) seen through that fog, as a display colour
#ifndef YETI_FOG_GLSL
#define YETI_FOG_GLSL
#ifndef YETI_V2
#extension GL_ARB_shader_storage_buffer_object : require
#extension GL_ARB_shading_language_420pack : require
#extension GL_ARB_shader_image_load_store : require
#endif
#include "yeti_brdf.glsl"
#define YETI_FOG_VOLUME 1

// The view the volume was built for (fog_integrate.comp writes it; FroxelMath's slicing).
struct YetiFogView
{
    mat4 viewProj;  // world to clip
    vec4 eye;       // xyz: the camera's position, w: 1 while the volume is active (0: the distance fog)
    vec4 forward;   // xyz: the camera's forward axis, w: the volume's far depth (m)
    vec4 slicing;   // x: the slicing's start depth, y: slices / ln(far / start), z: boundary 1's depth
    ivec4 grid;     // tiles across, tiles up, slices
};

#ifdef YETI_V2
// M23 A6c: the engine's v2 programs reach the header and the volume through the heap; the draw's record names them.
layout(set = 0, binding = 3, std430) readonly buffer YetiFogHeaderHeap { YetiFogView view; } yetiFogHeaderHeap[];
layout(set = 0, binding = 2, rgba16f) uniform readonly image3D yetiFogVolumeHeap[];
#define yetiFogView (yetiFogHeaderHeap[yetiDraw.yetiBuffers[3]].view)
#else
layout(std430, binding = 12) readonly buffer YetiFogHeader { YetiFogView yetiFogView; };
layout(rgba16f, binding = 12) readonly uniform image3D yetiFogVolume; // texel z: the fog up to slice boundary z + 1
#endif

bool yetiFogVolumeActive()
{
    return yetiFogView.eye.w > 0.5;
}

vec4 yetiFogTexel(ivec3 c, ivec3 size)
{
    if (c.z < 0) return vec4(0.0, 0.0, 0.0, 1.0); // boundary 0: no fog yet
#ifdef YETI_V2
    return imageLoad(yetiFogVolumeHeap[yetiDraw.yetiFogImage], clamp(c, ivec3(0), size - 1));
#else
    return imageLoad(yetiFogVolume, clamp(c, ivec3(0), size - 1));
#endif
}

vec4 yetiFogAt(vec3 position)
{
    float depth = dot(position - yetiFogView.eye.xyz, yetiFogView.forward.xyz);
    if (depth <= 0.0) return vec4(0.0, 0.0, 0.0, 1.0);
    depth = min(depth, yetiFogView.forward.w);
    vec4 clip = yetiFogView.viewProj * vec4(position, 1.0);
    vec2 uv = clip.xy / max(clip.w, 1e-6) * 0.5 + 0.5;
    vec4 s = yetiFogView.slicing;
    ivec3 size = yetiFogView.grid.xyz;
    float w = depth < s.z ? depth / s.z : log(depth / s.x) * s.y;
    // Manual trilinear filtering (storage images aren't filtered): xy at texel centres, z between boundaries.
    vec3 c = vec3(uv * vec2(size.xy) - 0.5, clamp(w - 1.0, -1.0, float(size.z - 1)));
    vec3 i = floor(c);
    vec3 t = c - i;
    ivec3 b = ivec3(i);
    vec4 near = mix(mix(yetiFogTexel(b, size), yetiFogTexel(b + ivec3(1, 0, 0), size), t.x),
                    mix(yetiFogTexel(b + ivec3(0, 1, 0), size), yetiFogTexel(b + ivec3(1, 1, 0), size), t.x), t.y);
    vec4 far = mix(mix(yetiFogTexel(b + ivec3(0, 0, 1), size), yetiFogTexel(b + ivec3(1, 0, 1), size), t.x),
                   mix(yetiFogTexel(b + ivec3(0, 1, 1), size), yetiFogTexel(b + ivec3(1, 1, 1), size), t.x), t.y);
    return mix(near, far, t.z);
}

vec3 yetiFogVolumeApply(vec3 color, vec3 position)
{
    vec4 f = yetiFogAt(position);
    return yetiToDisplay(yetiToLinear(color) * f.a + f.rgb);
}
#endif
