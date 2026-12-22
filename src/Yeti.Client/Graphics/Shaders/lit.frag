#version 330

// Yeti built-in lit shader (fragment): metallic-roughness PBR (GGX) with normal, metalness, roughness, occlusion and
// emission maps and image-based lighting (M22 S2), or Classic (Lambert diffuse plus a little Blinn-Phong specular,
// Lighting.Model); directional, point and spot lights, ambient, emissive, unlit, linear distance fog, cascaded
// directional shadows and spot/point light shadows, all from yeti_lighting.glsl. The engine injects the light limits (MAX_DIRECTIONAL, MAX_POINT, MAX_SPOT,
// MAX_SHADOW_SPOT, MAX_SHADOW_POINT, MAX_CASCADES) after the #version line. Also: alpha cutout (alphaCutoff > 0) and
// the LOD dither crossfade (fragFade >= 0), and the camera-occluder dither (occluderFade > 0, M18 phase B).
#ifdef YETI_GBUFFER
// M22 S4 (SDL3): the screen-space reflections hook (defined below) that yeti_lighting.glsl calls on the indirect specular.
vec3 yetiScreenReflection(vec3 prefiltered, float roughness);
#define YETI_SPECULAR_HOOK yetiScreenReflection
#endif
#include "yeti_lighting.glsl"

in vec3 fragPosition;
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;
in float fragFade;
in vec4 fragTangent;
#ifdef YETI_FOLIAGE
in float fragOcclusion;   // M24 A1 (foliage.vert): the plant's own occlusion towards its root, 1 at the bend height
#endif

#ifndef YETI_V2 // M23 A6c: the engine's v2 program reads these from the draw's record (yeti_v2_draw.glsl)
uniform sampler2D texture0;
uniform vec4 colDiffuse;
uniform float emissive;
uniform int unlit;
uniform float alphaCutoff;   // > 0: alpha test at this threshold, and the surface is opaque
uniform float occluderFade;  // > 0: drop this fraction of the pixels (an object between the camera and its target)

// PBR inputs (M22 S2). The maps sit on raylib's material map units, as model files bring them.
uniform sampler2D yetiMetalnessMap;   // unit 1: metalness in blue (a glTF metallic-roughness texture)
uniform sampler2D yetiNormalMap;      // unit 2: tangent-space normal, OpenGL convention
uniform sampler2D yetiRoughnessMap;   // unit 3: roughness in green
uniform sampler2D yetiOcclusionMap;   // unit 4: occlusion in red
uniform sampler2D yetiEmissionMap;    // unit 5: emitted colour
uniform vec4 yetiPbr;                 // metallic, roughness, normal scale, occlusion strength
uniform vec4 yetiEmission;            // rgb: emitted colour (linear, times intensity)
uniform int yetiPbrMaps;              // bit 1 metalness, 2 normal, 3 roughness, 4 occlusion, 5 emission
#ifdef YETI_CLUSTERS
uniform vec4 yetiTranslucency;        // M24 A1: rgb the light let through (linear tint times strength, 0 opaque), a thickness
#else
const vec4 yetiTranslucency = vec4(0.0); // M24 A1: OpenGL (frozen, D-077) has no translucency
#endif
#endif

#ifdef YETI_GBUFFER
// M22 S4 (D-076, SDL3): the G-buffer-lite outputs a camera with temporal anti-aliasing or screen-space reflections
// attaches (other passes drop them). Location 1: the motion vector, as the screen-space (uv) offset of this surface
// point's last position from where the camera's own motion alone would put it (so static surfaces write zero), alpha 1.
// Location 2: the surface for the reflections, the octahedral world normal (xy), the roughness (z) and 1 in alpha
// (zero alpha: not reflective). Alpha 1 makes the blended 3D pipelines overwrite, so transparent surfaces count too.
// The view's inputs come through the vertex stage (yeti_vertex.glsl's yetiWriteMotion), so they take none of this stage's
// uniform space.
in vec3 yetiPrevObjectClip;     // last frame's clip position of this surface point (x, y, w)
in vec3 yetiPrevCameraClip;     // where the camera's motion alone puts it
flat in vec4 yetiSsrView;       // the camera's viewport in the reflection texture: uv min, size
flat in vec2 yetiSsrMode;       // x: 1 when last frame's reflections are bound, y: their intensity
#ifndef YETI_V2
uniform sampler2D yetiSsr;      // unit 11: last frame's reflections (rgb premultiplied linear radiance, a confidence)
#endif
layout(location = 0) out vec4 finalColor;
layout(location = 1) out vec4 yetiOutVelocity;
layout(location = 2) out vec4 yetiOutSurface;

// A clip position (x, y, w) as the camera's 0..1 viewport uv (z < 0: behind the camera).
vec3 yetiPreviousUv(vec3 clip)
{
    return clip.z > 1e-5 ? vec3(yetiNdcToUv(clip.xy / clip.z), 1.0) : vec3(0.0, 0.0, -1.0);
}

vec3 yetiScreenReflection(vec3 prefiltered, float roughness)
{
    if (yetiSsrMode.x < 0.5) return prefiltered;
    vec3 last = yetiPreviousUv(yetiPrevObjectClip);
    if (last.z < 0.0 || any(lessThan(last.xy, vec2(0.0))) || any(greaterThan(last.xy, vec2(1.0)))) return prefiltered;
    vec4 s = textureLod(yetiSsr, yetiSsrView.xy + last.xy * yetiSsrView.zw, 0.0);
    return prefiltered * (1.0 - clamp(s.a, 0.0, 1.0)) + s.rgb * yetiSsrMode.y;
}
#else
out vec4 finalColor;
#endif

// Dither threshold in [0, 1) for this pixel: interleaved gradient noise (Jimenez 2014), mirrored by LodMath.Dither.
// Unlike a small ordered matrix it has no visible repeating grid, so a screen-door fade close to the camera reads as
// an even veil rather than a coarse checker.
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

// LOD crossfade code (an RGBA8 alpha): 0..127 keeps the fraction a/127 of the pixels, 128..255 keeps (a-128)/127 of
// the complementary pattern, so a level fading out and the next fading in cover every pixel exactly once.
bool yetiFadeDiscard(float code)
{
    float a = floor(code * 255.0 + 0.5);
    bool mirror = a >= 128.0;
    float keep = (mirror ? a - 128.0 : a) / 127.0;
    float t = yetiDither(yetiFragCoord().xy); // the same pattern on every target and backend (M23 A6b: the native window is drawn flipped)
    return (mirror ? 1.0 - t : t) > keep;
}

// The shading normal: the interpolated normal facing the viewer, bent by the normal map when there is one (the mesh's
// tangents, or a tangent frame from the screen-space derivatives of the position and UVs when it has none).
vec3 yetiSurfaceNormal()
{
    vec3 n = yetiFacingNormal(fragNormal);
    if ((yetiPbrMaps & 4) == 0) return n;
    // Z is rebuilt from X and Y: two-channel formats (BC5, RG8) don't store it, and for full maps it's the same value.
    vec2 mxy = texture(yetiNormalMap, fragTexCoord).xy * 2.0 - 1.0;
    vec3 m = vec3(mxy, sqrt(max(0.0, 1.0 - dot(mxy, mxy))));
    m.xy *= yetiPbr.z;
    vec3 t, b;
    if (dot(fragTangent.xyz, fragTangent.xyz) > 0.25)
    {
        t = normalize(fragTangent.xyz - n * dot(n, fragTangent.xyz));
        b = cross(n, t) * fragTangent.w;
    }
    else
    {
        // Schüler's cotangent frame, signed by the screen axes' orientation (off-screen passes flip Y). The bitangent
        // points up the image (against increasing v: UVs start at the image's top-left), as glTF's tangents do.
        vec3 dp1 = dFdx(fragPosition);
        vec3 dp2 = dFdy(fragPosition);
        vec2 duv1 = dFdx(fragTexCoord);
        vec2 duv2 = dFdy(fragTexCoord);
        vec3 dp2perp = cross(dp2, n);
        vec3 dp1perp = cross(n, dp1);
        float s = dot(dp1, dp2perp) < 0.0 ? -1.0 : 1.0;
        t = (dp2perp * duv1.x + dp1perp * duv2.x) * s;
        b = (dp2perp * duv1.y + dp1perp * duv2.y) * -s;
        float scale = inversesqrt(max(max(dot(t, t), dot(b, b)), 1e-20));
        t *= scale;
        b *= scale;
    }
    vec3 bent = t * m.x + b * m.y + n * max(m.z, 1e-3);
    return dot(bent, bent) > 1e-12 ? normalize(bent) : n;
}

void main()
{
#ifdef YETI_GBUFFER
    vec3 objectUv = yetiPreviousUv(yetiPrevObjectClip);
    vec3 cameraUv = yetiPreviousUv(yetiPrevCameraClip);
    yetiOutVelocity = vec4(objectUv.z > 0.0 && cameraUv.z > 0.0 ? objectUv.xy - cameraUv.xy : vec2(0.0), 0.0, 1.0);
    yetiOutSurface = vec4(0.5, 0.5, 1.0, 1.0); // not reflective (roughness 1) until the PBR branch says otherwise
#endif
    if (fragFade >= 0.0 && yetiFadeDiscard(fragFade)) YETI_DISCARD; // yeti_lighting.glsl: discard (M23b B2: demote where shadows are ray-traced)
    // The occluder fade samples the noise transposed and offset, so it doesn't correlate with a LOD crossfade's pattern.
    if (occluderFade > 0.0 && yetiDither(yetiFragCoord().yx + vec2(37.0, 17.0)) > 1.0 - occluderFade) YETI_DISCARD;
    vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
    bool coverageAlpha = false;
    if (alphaCutoff > 0.0)
    {
#ifdef YETI_V2
        // M24 A1 (D-078): the camera's coverage mode (MeshDraw). 1, a multisampled target with alpha-to-coverage on the
        // pipeline: the alpha, sharpened to about a pixel's width around the cutoff, becomes the samples' coverage. 2, a
        // camera with motion vectors (temporal anti-aliasing): the sharpened alpha is dithered, so the history averages the
        // edge. 0: the plain alpha test.
        if (yetiCoverage != 0)
        {
            float coverage = clamp((albedo.a - alphaCutoff) / max(fwidth(albedo.a), 1e-4) + 0.5, 0.0, 1.0);
            if (yetiCoverage == 1)
            {
                if (coverage <= 0.0) YETI_DISCARD;
                albedo.a = coverage;
                coverageAlpha = true;
            }
            else if (coverage < yetiDither(yetiFragCoord().xy + vec2(23.0, 41.0))) YETI_DISCARD;
        }
        else if (albedo.a < alphaCutoff) YETI_DISCARD;
        if (!coverageAlpha) albedo.a = 1.0;
#else
        if (albedo.a < alphaCutoff) YETI_DISCARD;
        albedo.a = 1.0;
#endif
    }
    vec3 color = albedo.rgb;

    if (unlit == 0)
    {
        if (yetiLightModel == 0)
        {
            color = yetiLightClassic(albedo.rgb, fragPosition, yetiFacingNormal(fragNormal));
        }
        else
        {
            vec3 n = yetiSurfaceNormal();
            float metallic = yetiPbr.x;
            float roughness = yetiPbr.y;
            if ((yetiPbrMaps & 2) != 0) metallic *= texture(yetiMetalnessMap, fragTexCoord).b;
            if ((yetiPbrMaps & 8) != 0) roughness *= texture(yetiRoughnessMap, fragTexCoord).g;
            float occlusion = (yetiPbrMaps & 16) != 0 ? mix(1.0, texture(yetiOcclusionMap, fragTexCoord).r, yetiPbr.w) : 1.0;
#ifdef YETI_FOLIAGE
            occlusion *= fragOcclusion;
            const bool foliage = true;
#else
            bool foliage = max(yetiTranslucency.r, max(yetiTranslucency.g, yetiTranslucency.b)) > 0.0;
#endif
            vec3 linear = yetiShadePbrFoliage(albedo.rgb, metallic, roughness, occlusion, fragPosition, n, yetiTranslucency, foliage);
            vec3 emission = yetiEmission.rgb;
            if ((yetiPbrMaps & 32) != 0) emission *= yetiToLinear(texture(yetiEmissionMap, fragTexCoord).rgb);
            color = yetiCascadeDebug(yetiToDisplay(linear + emission), fragPosition);
#ifdef YETI_GBUFFER
            yetiOutSurface = vec4(yetiOctEncode(n), clamp(roughness, 0.0, 1.0), 1.0);
#endif
        }
        color = mix(color, albedo.rgb, clamp(emissive, 0.0, 1.0));
    }

    finalColor = vec4(yetiFog(color, fragPosition), albedo.a);
}
