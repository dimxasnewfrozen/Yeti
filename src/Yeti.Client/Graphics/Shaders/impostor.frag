#version 330

// Yeti billboard impostor (fragment): blends two baked views (premultiplied colour and normal atlases), alpha-tests,
// then lights and fogs like lit.frag, with the baked model-space normal turned by the instance's rotation.
#ifdef YETI_V2
// M23b B5b: the v2 program discards by demoting (core in Vulkan 1.3). Its SPIR-V 1.6 discard terminates the invocation,
// which changed the implicit mip level of the atlas samples after the fade and cutout discards in the rest of the 2x2
// quad; the v1 program's discard (SPIR-V 1.0 OpKill) keeps them as the driver's helpers, which demote does too, so the
// twin samples the same mip levels as its v1 twin.
#extension GL_EXT_demote_to_helper_invocation : require
#define discard demote
#endif
#include "yeti_lighting.glsl"

in vec2 fragUv;
flat in ivec2 fragViews;
in float fragBlend;
in vec3 fragPosition;
in mat3 fragBasis;
in float fragFade;
in vec3 fragTint;

#ifndef YETI_V2 // M23b B5b: the engine's v2 program reads these from its draw record (LitInterface2.Impostor)
uniform sampler2D texture0;    // albedo atlas: rgb premultiplied by coverage, a = coverage
uniform sampler2D texture1;    // normal atlas: model-space normal * 0.5 + 0.5, premultiplied the same way
uniform vec4 colDiffuse;
uniform vec4 impostorGrid;     // columns, rows, inset (fraction of a tile kept clear of its edge), unused
uniform float alphaCutoff;
#endif

#ifdef YETI_V2
// M23b B5b: the v2 program declares what the v1 toolchain injects: zero G-buffer-lite outputs (camera motion only, no
// reflections) for camera passes with motion-vector and surface targets.
layout(location = 0) out vec4 finalColor;
#ifdef YETI_GBUFFER
layout(location = 1) out vec4 yetiGBufferVelocity;
layout(location = 2) out vec4 yetiGBufferSurface;
#endif
#else
out vec4 finalColor;
#endif

// Dither threshold in [0, 1) for this pixel: interleaved gradient noise, the same as lit.frag's (LodMath.Dither).
//
// Computed in fixed point (M20): the float form, fract(52.9829189 * fract(dot(p, vec2(0.06711056, 0.00583715)))),
// rounds differently per compiler (fused or separate multiply-adds), which moved pixels between kept and discarded
// from one GPU API to another. Here the inner fraction (at the pixel centre) is 17-bit and the outer 24-bit, all in
// integers, and the result is exact and never 0, so every backend (and the C# mirror) dithers the same pixels.
float yetiDither(vec2 p)
{
    uvec2 c = uvec2(floor(p)) * 2u + 1u;                  // twice the pixel centre
    uint inner = (c.x * 4398u + c.y * 383u) & 131071u;    // fract(dot(centre, (0.06711056, 0.00583715))), 17-bit
#ifdef YETI_V2
    // M24 A6b: on a camera with temporal anti-aliasing the threshold moves on every frame (TemporalMath.DitherPhase, 24-bit),
    // so its history averages the dither; 0 elsewhere. Every program of a crossfade adds the same phase.
    uint phase = uint(yetiDraw.yetiFragCoordFlip.z);
    return float(max(((((inner * 13564u) >> 1) & 16777215u) + phase) & 16777215u, 1u)) / 16777216.0;
#else
    return float(((inner * 13564u) >> 1) & 16777215u) / 16777216.0; // fract(52.9829189 * inner), 24-bit
#endif
}

bool yetiFadeDiscard(float code)
{
    float a = floor(code * 255.0 + 0.5);
    bool mirror = a >= 128.0;
    float keep = (mirror ? a - 128.0 : a) / 127.0;
    float t = yetiDither(yetiFragCoord().xy); // the same pattern on every target and backend (M23 A6b: the native window is drawn flipped)
    return (mirror ? 1.0 - t : t) > keep;
}

vec2 tileUv(int view, vec2 uv)
{
    int columns = int(impostorGrid.x + 0.5);
    vec2 cell = vec2(float(view - (view / columns) * columns), float(view / columns));
    uv = clamp(uv, vec2(impostorGrid.z), vec2(1.0 - impostorGrid.z));
    return (cell + uv) / impostorGrid.xy;
}

void main()
{
    if (fragFade >= 0.0 && yetiFadeDiscard(fragFade)) discard;
    vec2 ua = tileUv(fragViews.x, fragUv);
    vec2 ub = tileUv(fragViews.y, fragUv);
    vec4 albedo = mix(texture(texture0, ua), texture(texture0, ub), fragBlend);
    if (albedo.a < alphaCutoff) discard;
    vec4 encoded = mix(texture(texture1, ua), texture(texture1, ub), fragBlend);
    vec3 base = albedo.rgb / max(albedo.a, 1e-3) * colDiffuse.rgb * fragTint;
    vec3 n = normalize(fragBasis * (encoded.rgb / max(encoded.a, 1e-3) * 2.0 - 1.0));
    vec3 color = yetiLight(base, fragPosition, n);
    finalColor = vec4(yetiFog(color, fragPosition), 1.0);
#ifdef YETI_V2
#ifdef YETI_GBUFFER
    yetiGBufferVelocity = vec4(0.0);
    yetiGBufferSurface = vec4(0.0);
#endif
#endif
}
