// Yeti lighting, shared by the built-in lit.frag and any surface shader that wants the engine's lights and shadows:
//     #include "yeti_lighting.glsl"
// after the #version line (the engine expands the include). It declares the camera, light, fog, shadow and image-based
// lighting uniforms listed in Lighting's docs, and provides:
//     vec3 yetiFacingNormal(vec3 n)                       flips n on back faces (handles off-screen passes)
//     vec3 yetiLight(vec3 albedo, vec3 position, vec3 n)  ambient + every light (with shadows) + specular, in the
//                                                         current Lighting.Model (PBR: a dielectric of roughness 0.8)
//     vec3 yetiLightPbr(vec3 albedo, float metallic, float roughness, float occlusion, vec3 position, vec3 n)
//                                                         the same with the PBR inputs (Classic ignores them)
//     vec3 yetiShadePbrFoliage(vec3 albedo, float metallic, float roughness, float occlusion, vec3 position, vec3 n,
//                              vec4 translucency, bool foliage)
//                                                         M24: yetiShadePbr (linear) with the sun's light through thin
//                                                         surfaces (translucency: rgb the tint times the strength, linear;
//                                                         a the thickness 0..1) and, with foliage, specular occlusion
//     vec3 yetiFog(vec3 color, vec3 position)
// It includes yeti_platform.glsl (flipFacing, yetiFragCoord, yetiFrontFacing, yetiNdcToUv, yetiDepth) and yeti_brdf.glsl (the
// GGX terms, yetiToLinear, yetiToDisplay). Don't redeclare these uniforms in a shader that includes it.
// M22 S5: on devices with storage buffers (SDL3) it also includes yeti_clusters.glsl, and the point and spot lights come
// from the view's light clusters while Lighting.Clustered is active (yetiClustered); directional lights, shadows and
// the uniform arrays are unchanged.
// M22 S8: on devices with 3D storage textures (SDL3) it also includes yeti_fog.glsl, and yetiFog applies the camera's
// volumetric fog while it has one (Lighting.VolumetricFog), else the distance fog below.
#ifndef YETI_LIGHTING_GLSL
#define YETI_LIGHTING_GLSL
#include "yeti_platform.glsl"
#include "yeti_brdf.glsl"

#ifndef MAX_DIRECTIONAL
#define MAX_DIRECTIONAL 4
#endif
#ifndef MAX_POINT
#define MAX_POINT 8
#endif
#ifndef MAX_SPOT
#define MAX_SPOT 4
#endif
#ifndef MAX_SHADOW_SPOT
#define MAX_SHADOW_SPOT 2
#endif
#ifndef MAX_SHADOW_POINT
#define MAX_SHADOW_POINT 1
#endif
#ifndef MAX_CASCADES
#define MAX_CASCADES 4
#endif
#ifndef MAX_PROBES
#define MAX_PROBES 4
#endif
#include "yeti_clusters.glsl"
#include "yeti_fog.glsl"
#ifdef YETI_RT_SHADOWS
// M23b B2: the native full tier's ray-traced shadows variant of the built-in lit and terrain shaders (RayTracedShadows).
#include "yeti_rt.glsl"
#endif
#ifdef YETI_RT_GI
// M23b B3a: the native full tier's ray-traced global illumination variant (RayTracedGlobalIllumination): the diffuse
// indirect light comes from the probe volume (the view constants' yetiGi* members, set by RayTracedFrame).
#include "yeti_gi.glsl"
#endif

// What a shader that includes this file discards with: discard, or (M23b B2, the ray-traced shadows variant) demote, so
// a cut-out pixel stays a helper of its 2x2 quad and the quad's derivatives (the sun's shadow filter) stay defined.
#ifndef YETI_DISCARD
#ifdef YETI_RT_SHADOWS
#define YETI_DISCARD demote
#else
#define YETI_DISCARD discard
#endif
#endif

#ifndef YETI_V2 // M23 A6c: the engine's v2 programs read these from the view's and the draw's records (yeti_v2_lit.glsl)
uniform vec3 viewPos;
uniform vec3 viewDir;               // the camera's forward axis, normalized
uniform vec3 ambient;               // color * intensity: the light from above
uniform vec3 ambientGround;         // the light from below (hemispheric ambient); equal to ambient when Lighting.GroundAmbient is unset

uniform int dirCount;
uniform vec3 dirDirection[MAX_DIRECTIONAL]; // direction the light travels, normalized
uniform vec3 dirColor[MAX_DIRECTIONAL];     // color * intensity

// Point and spot lights. The shadow-casting ones come first: point i < pointShadowCount uses pointShadowParams[i].
uniform int pointCount;
uniform vec3 pointPosition[MAX_POINT];
uniform vec3 pointColor[MAX_POINT];         // color * intensity
uniform float pointRange[MAX_POINT];

uniform int spotCount;
uniform vec3 spotPosition[MAX_SPOT];
uniform vec3 spotDirection[MAX_SPOT];       // direction the light shines, normalized
uniform vec3 spotColor[MAX_SPOT];           // color * intensity
uniform float spotRange[MAX_SPOT];
uniform vec2 spotCone[MAX_SPOT];            // cos(inner half-angle), cos(outer half-angle)

uniform int receiveShadows;

uniform int fogEnabled;
uniform vec3 fogColor;
uniform float fogStart;
uniform float fogEnd;

// ---- directional shadows: cascades in one atlas (unit 14) ----
uniform int shadowLight;         // index into dirDirection, or -1 for none
uniform sampler2D shadowMap;
uniform int shadowCascades;      // 1..MAX_CASCADES
uniform mat4 cascadeVP[MAX_CASCADES];
uniform vec4 cascadeSplits;      // the far view depth (m) of each cascade
uniform vec4 cascadeRect[MAX_CASCADES]; // the cascade's tile in the atlas: uv offset xy, uv scale zw
uniform vec4 cascadeBias[MAX_CASCADES]; // x: depth bias (light depth units), y: normal bias (m)
uniform vec2 shadowAtlasTexel;   // 1 / atlas size in texels
uniform float shadowBlend;       // fraction of each cascade's depth range blended into the next
uniform int shadowDebug;         // 1 tints each cascade
uniform float shadowStrength;
uniform float shadowDistance;
uniform int shadowKernel;        // PCF radius in texels: 0, 1 or 2
// Cascade 0 as one map (the pre-cascade uniforms; exact when there is one cascade).
uniform mat4 lightVP;
uniform float shadowTexel;
uniform float shadowDepthBias;
uniform float shadowNormalBias;

// ---- spot and point shadows: one atlas of square tiles (unit 15) ----
uniform sampler2D localShadowMap;
uniform vec4 localShadowGrid;    // atlas columns, rows, 1/columns, 1/rows
uniform vec2 localShadowTexel;   // 1 / atlas size in texels
uniform vec4 localShadowBias;    // x: depth bias (texels), y: normal bias (texels), z: strength, w: PCF radius
uniform int spotShadowCount;
uniform mat4 spotShadowVP[MAX_SHADOW_SPOT];
uniform vec4 spotShadowParams[MAX_SHADOW_SPOT];   // near, far (m), texel size at 1 m, tile index
uniform int pointShadowCount;
uniform vec4 pointShadowParams[MAX_SHADOW_POINT]; // near, far (m), texel size at 1 m, first of 6 tiles (+X -X +Y -Y +Z -Z)
uniform float pointShadowScale;  // the cube faces' projection scale (a little under 1: each face has a border)

// ---- the lighting model and image-based lighting (M22 S2, D-076 D2) ----
uniform int yetiLightModel;      // 1 PBR (metallic-roughness GGX), 0 Classic (the pre-M22 Blinn-Phong)
uniform sampler2D yetiIbl;       // unit 12: the IBL atlas (linear radiance, octahedral tiles; row 0 the sky)
uniform vec4 yetiIblParams;      // x: 0 no sky IBL, 1 the sky's own brightness, 2 matched to the ambient; y: specular intensity (0 off), z: diffuse intensity, w: atlas rows
uniform int yetiProbeCount;      // reflection probes affecting this view, smallest first
uniform vec4 yetiProbeMin[MAX_PROBES];    // box min (world), w: the probe's atlas row
uniform vec4 yetiProbeMax[MAX_PROBES];    // box max (world), w: blend distance (m)
uniform vec4 yetiProbeCenter[MAX_PROBES]; // capture position, w: intensity
#endif

// The roughness a surface without PBR inputs gets in yetiLight (terrain, impostors, decals, custom shaders).
const float YETI_DEFAULT_ROUGHNESS = 0.8;

const float YETI_SPECULAR_STRENGTH = 0.25;
const float YETI_SHININESS = 32.0;

// Cube face axes, matching the engine's face cameras (LookAt along FACE_DIR with FACE_UP).
const vec3 YETI_FACE_DIR[6] = vec3[6](vec3(1, 0, 0), vec3(-1, 0, 0), vec3(0, 1, 0), vec3(0, -1, 0), vec3(0, 0, 1), vec3(0, 0, -1));
const vec3 YETI_FACE_UP[6] = vec3[6](vec3(0, 1, 0), vec3(0, 1, 0), vec3(0, 0, 1), vec3(0, 0, 1), vec3(0, 1, 0), vec3(0, 1, 0));

// flipFacing (yeti_platform.glsl): off-screen passes flip Y, which swaps which side GL calls front-facing.
vec3 yetiFacingNormal(vec3 n)
{
    n = normalize(n);
    return yetiFrontFacing() ? n : -n;
}

void yetiAddLight(vec3 n, vec3 v, vec3 l, vec3 radiance, inout vec3 diffuse, inout vec3 specular)
{
    float ndl = max(dot(n, l), 0.0);
    if (ndl <= 0.0) return;
    diffuse += radiance * ndl;
    vec3 h = normalize(l + v);
    specular += radiance * pow(max(dot(n, h), 0.0), YETI_SHININESS) * YETI_SPECULAR_STRENGTH;
}

// Grazing surfaces need more depth offset.
float yetiSlope(float ndl)
{
    return 1.0 + 2.0 * sqrt(max(1.0 - ndl * ndl, 0.0)) / max(ndl, 0.2);
}

float yetiCascade(int k, vec3 position, vec3 n, float ndl)
{
    vec4 b = cascadeBias[k];
    vec3 p = position + n * b.y * (1.0 - ndl * 0.5);
    vec4 ls = cascadeVP[k] * vec4(p, 1.0);
    vec3 c = ls.xyz / ls.w;
    c = vec3(yetiNdcToUv(c.xy), c.z * 0.5 + 0.5);
    if (c.z >= 1.0 || c.x <= 0.0 || c.y <= 0.0 || c.x >= 1.0 || c.y >= 1.0) return 1.0;
    float current = c.z - b.x * yetiSlope(ndl);
    vec4 r = cascadeRect[k];
    vec2 uv = r.xy + c.xy * r.zw;
    vec2 lo = r.xy + shadowAtlasTexel * 0.5;
    vec2 hi = r.xy + r.zw - shadowAtlasTexel * 0.5;
#ifdef YETI_V2
    vec2 shadowSize = vec2(textureSize(shadowMap, 0));
#endif
    float lit = 0.0;
    float taps = 0.0;
    for (int y = -2; y <= 2; y++)
    {
        if (abs(y) > shadowKernel) continue;
        for (int x = -2; x <= 2; x++)
        {
            if (abs(x) > shadowKernel) continue;
#ifdef YETI_V2
            // M23b B0a: the texel a nearest sample picks, fetched without the sampler (a heap texture's sampler costs the
            // native tier's many-tap loops; same pixels on the reference GPU).
            float d = yetiDepth(texelFetch(shadowMap, ivec2(clamp(uv + vec2(x, y) * shadowAtlasTexel, lo, hi) * shadowSize), 0).r);
#else
            float d = yetiDepth(texture(shadowMap, clamp(uv + vec2(x, y) * shadowAtlasTexel, lo, hi)).r);
#endif
            lit += current <= d ? 1.0 : 0.0;
            taps += 1.0;
        }
    }
    return lit / max(taps, 1.0);
}

int yetiCascadeIndex(vec3 position)
{
    float depth = dot(position - viewPos, viewDir);
    int k = 0;
    for (int i = 0; i < MAX_CASCADES - 1; i++)
    {
        if (i >= shadowCascades - 1 || depth < cascadeSplits[i]) break;
        k = i + 1;
    }
    return k;
}

#ifdef YETI_RT_SHADOWS
// ---- ray-traced shadows (M23b B2): the view constants' yetiRt* members (LitInterface2), set by RayTracedFrame ----
// yetiRtScene: the top level's and the records' addresses; yetiRtSun: tan(half the sun's angle), rays, max distance, the
// quad filter's strength; yetiRtLocal: the light radius (m), rays, strength; yetiRtFrame.xy: the frame's R2 offset;
// yetiRtFlags: x the blue-noise texture's combined slot, y 1 the sun traces, 2 local lights trace.

bool yetiRtSunOn() { return (yetiRtFlags.y & 1) != 0; }
bool yetiRtLocalOn() { return (yetiRtFlags.y & 2) != 0; }

vec4 yetiRtPixelNoise()
{
    return texelFetch(yetiHeapCombined[nonuniformEXT(uint(yetiRtFlags.x))], ivec2(gl_FragCoord.xy) & 63, 0);
}

// How far a shadow ray starts off the surface (m): more with distance (depth precision, coarser terrain far away).
float yetiRtBias(vec3 position)
{
    return 0.01 + 0.002 * length(viewPos - position);
}

// A quantity of the pixel across its 2x2 quad (fine derivatives): the horizontal, vertical and diagonal neighbours.
// Exact for any value the four computed (cut-out pixels are demoted, so they stay in the quad as helpers).
void yetiQuad(vec4 q, out vec4 h, out vec4 v, out vec4 d)
{
    float sx = (int(gl_FragCoord.x) & 1) == 0 ? 1.0 : -1.0;
    float sy = (int(gl_FragCoord.y) & 1) == 0 ? 1.0 : -1.0;
    vec4 dx = dFdxFine(q);
    vec4 dy = dFdyFine(q);
    vec4 dxy = dFdxFine(dy);
    h = q + sx * dx;
    v = q + sy * dy;
    d = q + sx * dx + sy * (dy + sx * dxy);
}

float yetiRtQuadWeight(vec4 self, vec4 selfN, vec4 other, vec4 otherN, float scale)
{
    float plane = abs(dot(selfN.xyz, other.xyz - self.xyz));
    float facing = max(dot(selfN.xyz, otherN.xyz), 0.0);
    return otherN.w * exp(-plane / scale) * facing * facing * facing * facing;
}

// The directional light's visibility at position (1 lit, 0 shadowed): RaysPerPixel rays into the sun's cone, then
// averaged over the 2x2 quad's similar surfaces. Called in uniform control flow (the quad's derivatives).
float yetiRtSunVisibility(vec3 position, vec3 n, vec3 l)
{
    float visible = 1.0;
    float alive = 0.0;
    float ndl = dot(n, l);
    if (!helperInvocationEXT() && ndl > 0.0)
    {
        vec4 noise = yetiRtPixelNoise();
        // More offset towards the terminator, where a faceted surface's neighbouring faces would shadow it.
        float bias = yetiRtBias(position) * (1.0 + 3.0 * (1.0 - ndl));
        vec3 origin = position + n * bias + l * (bias * 0.5);
        uvec2 tlas = uvec2(yetiRtScene.xy), records = uvec2(yetiRtScene.zw);
        int rays = max(int(yetiRtSun.y), 1);
        float lit = 0.0;
        for (int k = 0; k < 16; k++)
        {
            if (k >= rays) break;
            vec3 dir = yetiRtCone(l, yetiRtSun.x, yetiRtNoise(noise, false, yetiRtFrame.xy, k));
            if (dot(dir, n) <= 0.0 || !yetiRtOccluded(tlas, records, origin, dir, 0.0, yetiRtSun.z, YETI_RT_SHADOW_RAYS)) lit += 1.0;
        }
        visible = lit / float(rays);
        alive = 1.0;
    }
    vec4 self = vec4(position, visible);
    vec4 selfN = vec4(n, alive);
    vec4 h, v, d, hn, vn, dn;
    yetiQuad(self, h, v, d);
    yetiQuad(selfN, hn, vn, dn);
    if (alive < 0.5 || yetiRtSun.w <= 0.0) return visible;
    float scale = 0.02 + 0.01 * length(viewPos - position);
    float wh = yetiRtQuadWeight(self, selfN, h, hn, scale);
    float wv = yetiRtQuadWeight(self, selfN, v, vn, scale);
    float wd = yetiRtQuadWeight(self, selfN, d, dn, scale);
    float filtered = (visible + wh * h.w + wv * v.w + wd * d.w) / (1.0 + wh + wv + wd);
    return mix(visible, clamp(filtered, 0.0, 1.0), yetiRtSun.w);
}

// A point or spot light's visibility at position: LocalRaysPerPixel rays to points of the light's sphere.
float yetiRtLocalVisibility(vec3 position, vec3 n, vec3 lightPosition)
{
    if (helperInvocationEXT()) return 1.0;
    vec4 noise = yetiRtPixelNoise();
    vec3 toLight = normalize(lightPosition - position);
    float bias = yetiRtBias(position) * (1.0 + 3.0 * (1.0 - clamp(dot(n, toLight), 0.0, 1.0)));
    vec3 origin = position + n * bias + toLight * (bias * 0.5);
    uvec2 tlas = uvec2(yetiRtScene.xy), records = uvec2(yetiRtScene.zw);
    vec3 t, b;
    yetiRtBasis(toLight, t, b);
    int rays = max(int(yetiRtLocal.y), 1);
    float lit = 0.0;
    for (int k = 0; k < 16; k++)
    {
        if (k >= rays) break;
        vec2 disc = yetiRtDisc(yetiRtNoise(noise, true, yetiRtFrame.xy, k)) * yetiRtLocal.x;
        vec3 target = lightPosition + t * disc.x + b * disc.y;
        vec3 d = target - origin;
        float len = length(d);
        // Stop short of the light itself (and of a source mesh around it that casts nothing).
        if (len <= 1e-3 || !yetiRtOccluded(tlas, records, origin, d / len, 0.0, max(len - max(yetiRtLocal.x, 0.02), 0.0), YETI_RT_SHADOW_RAYS)) lit += 1.0;
    }
    return mix(1.0, lit / float(rays), yetiRtLocal.z);
}
#endif

#ifdef YETI_V2
// ---- M24 A4: the sun's contact shadows (ContactShadows): the view constants' yetiContact* members, set by MeshDraw ----
// yetiContactVP: last frame's world-to-clip as drawn; yetiContact: length (m), thickness (m), intensity, steps;
// yetiContactFade: fade start and end (m from the camera), the frame's jitter offset; yetiContactRow: last frame's view
// row giving a linear depth; yetiContactDepth: last frame's linear depth (combined slot, width, height, 1 while on).
//
// A short ray from the surface towards the light, marched through last frame's depth: occluded where a step lands
// behind a surface by less than the thickness. Static surfaces reproject exactly; moving ones lag a frame.
float yetiContactShadow(vec3 position, vec3 n, vec3 l)
{
    if (yetiContactDepth.w == 0 || dot(n, l) <= 0.0) return 1.0;
    float dist = length(viewPos - position);
    float fade = 1.0 - smoothstep(yetiContactFade.x, yetiContactFade.y, dist);
    if (fade <= 0.0) return 1.0;
    int steps = int(yetiContact.w);
    // Interleaved gradient noise (Jimenez 2014) shifted by the frame's offset: a different start each frame for the TAA.
    float jitter = fract(fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715)))) + yetiContactFade.z);
    // Off the surface a little more with distance (depth precision, one texel's footprint).
    vec3 origin = position + n * (0.004 + 0.0015 * dist);
    // Projected once: clip position and linear depth are affine along the ray, so each step is a multiply-add.
    vec4 clip0 = yetiContactVP * vec4(origin, 1.0);
    vec4 clipStep = yetiContactVP * vec4(l * yetiContact.x, 0.0);
    float depth0 = dot(yetiContactRow.xyz, origin) + yetiContactRow.w;
    float depthStep = dot(yetiContactRow.xyz, l * yetiContact.x);
    vec2 size = vec2(yetiContactDepth.yz);
    uint slot = uint(yetiContactDepth.x);
    float inv = 1.0 / float(steps);
    for (int i = 0; i < 32; i++)
    {
        if (i >= steps) break;
        float t = (float(i) + jitter) * inv;
        vec4 clip = clip0 + clipStep * t;
        if (clip.w <= 1e-4) break;
        vec2 uv = clip.xy / clip.w * 0.5 + 0.5;
        if (any(lessThan(uv, vec2(0.0))) || any(greaterThanEqual(uv, vec2(1.0)))) break;
        float scene = texelFetch(yetiHeapCombined[slot], ivec2(uv * size), 0).r;
        float ray = depth0 + depthStep * t;
        float behind = ray - scene;
        if (behind > 0.001 * ray && behind < yetiContact.y) return 1.0 - yetiContact.z * fade;
    }
    return 1.0;
}
#endif

// 1 = fully lit, 0 = fully shadowed by the directional shadow light (its cascades or rays, without the contact shadows).
float yetiDirectionalShadowMapped(vec3 position, vec3 n, vec3 l)
{
#ifdef YETI_RT_SHADOWS
    if (yetiRtSunOn()) return mix(1.0, yetiRtSunVisibility(position, n, l), shadowStrength);
#endif
    float ndl = clamp(dot(n, l), 0.0, 1.0);
    int k = yetiCascadeIndex(position);
    float lit = yetiCascade(k, position, n, ndl);
    if (k < shadowCascades - 1 && shadowBlend > 0.0)
    {
        // Blend into the next cascade over the last part of this one, so the seam doesn't show.
        float depth = dot(position - viewPos, viewDir);
        float start = k == 0 ? 0.0 : cascadeSplits[k - 1];
        float end = cascadeSplits[k];
        float t = smoothstep(end - (end - start) * shadowBlend, end, depth);
        if (t > 0.0) lit = mix(lit, yetiCascade(k + 1, position, n, ndl), t);
    }
    float fade = smoothstep(shadowDistance * 0.9, shadowDistance, length(viewPos - position));
    return mix(1.0, lit, shadowStrength * (1.0 - fade));
}

// 1 = fully lit, 0 = fully shadowed by the directional shadow light: its cascades or rays and (M24 A4, v2) the darker of
// that and its contact shadows.
float yetiDirectionalShadow(vec3 position, vec3 n, vec3 l)
{
    float lit = yetiDirectionalShadowMapped(position, n, l);
#ifdef YETI_V2
    if (lit > 0.0) lit = min(lit, yetiContactShadow(position, n, l));
#endif
    return lit;
}

// View-space distance along a local light's axis from a 0..1 depth-buffer value.
float yetiLinearDepth(float depth, float near, float far)
{
    float z = depth * 2.0 - 1.0;
    return 2.0 * near * far / (far + near - z * (far - near));
}

// PCF over one tile of the local atlas, comparing distances along the light's axis.
float yetiLocalPcf(vec2 uv01, int tile, float current, float near, float far)
{
    int cols = int(localShadowGrid.x + 0.5);
    vec2 origin = vec2(float(tile - (tile / cols) * cols), float(tile / cols)) * localShadowGrid.zw;
    vec2 uv = origin + uv01 * localShadowGrid.zw;
    vec2 lo = origin + localShadowTexel * 0.5;
    vec2 hi = origin + localShadowGrid.zw - localShadowTexel * 0.5;
#ifdef YETI_V2
    vec2 localSize = vec2(textureSize(localShadowMap, 0));
#endif
    int kernel = int(localShadowBias.w + 0.5);
    float lit = 0.0;
    float taps = 0.0;
    for (int y = -2; y <= 2; y++)
    {
        if (abs(y) > kernel) continue;
        for (int x = -2; x <= 2; x++)
        {
            if (abs(x) > kernel) continue;
#ifdef YETI_V2
            float d = yetiLinearDepth(yetiDepth(texelFetch(localShadowMap, ivec2(clamp(uv + vec2(x, y) * localShadowTexel, lo, hi) * localSize), 0).r), near, far);
#else
            float d = yetiLinearDepth(yetiDepth(texture(localShadowMap, clamp(uv + vec2(x, y) * localShadowTexel, lo, hi)).r), near, far);
#endif
            lit += current <= d ? 1.0 : 0.0;
            taps += 1.0;
        }
    }
    return mix(1.0, lit / max(taps, 1.0), localShadowBias.z);
}

float yetiSpotShadow(int i, vec3 position, vec3 n, vec3 l)
{
#ifdef YETI_RT_SHADOWS
    // The uniform arrays' shadowed spot lights come first, so i is also the light's index (the clusters trace in yetiClusterLight).
    if (yetiRtLocalOn()) return yetiRtLocalVisibility(position, n, spotPosition[i]);
#endif
    vec4 prm = spotShadowParams[i];
    float ndl = clamp(dot(n, l), 0.0, 1.0);
    float along = (spotShadowVP[i] * vec4(position, 1.0)).w;
    float texel = prm.z * max(along, prm.x); // one texel's size (m) at this distance
    vec3 p = position + n * (localShadowBias.y * texel * (1.0 - ndl * 0.5));
    vec4 c = spotShadowVP[i] * vec4(p, 1.0);
    if (c.w <= prm.x) return 1.0;
    vec2 ndc = c.xy / c.w;
    if (abs(ndc.x) >= 1.0 || abs(ndc.y) >= 1.0) return 1.0;
    float current = c.w - localShadowBias.x * texel * yetiSlope(ndl);
    return yetiLocalPcf(yetiNdcToUv(ndc), int(prm.w + 0.5), current, prm.x, prm.y);
}

float yetiPointShadow(int i, vec3 position, vec3 n, vec3 l, vec3 lightPosition)
{
#ifdef YETI_RT_SHADOWS
    if (yetiRtLocalOn()) return yetiRtLocalVisibility(position, n, lightPosition);
#endif
    vec4 prm = pointShadowParams[i];
    float ndl = clamp(dot(n, l), 0.0, 1.0);
    vec3 d = position - lightPosition;
    vec3 a = abs(d);
    int face = a.x >= a.y && a.x >= a.z ? (d.x > 0.0 ? 0 : 1) : a.y >= a.z ? (d.y > 0.0 ? 2 : 3) : (d.z > 0.0 ? 4 : 5);
    vec3 dir = YETI_FACE_DIR[face];
    float texel = prm.z * max(dot(d, dir), prm.x);
    d += n * (localShadowBias.y * texel * (1.0 - ndl * 0.5));
    float along = dot(d, dir);
    if (along <= prm.x) return 1.0;
    // The face camera's axes, as Matrix4x4.CreateLookAt builds them.
    vec3 zAxis = -dir;
    vec3 xAxis = normalize(cross(YETI_FACE_UP[face], zAxis));
    vec3 yAxis = cross(zAxis, xAxis);
    vec2 ndc = vec2(dot(d, xAxis), dot(d, yAxis)) * pointShadowScale / along;
    float current = along - localShadowBias.x * texel * yetiSlope(ndl);
    return yetiLocalPcf(clamp(yetiNdcToUv(ndc), 0.0, 1.0), int(prm.w + 0.5) + face, current, prm.x, prm.y);
}

#ifdef YETI_CLUSTERS
// Clustered light li at position: the direction to it and its radiance (display values, with the falloff, the cone and
// its shadow, exactly as the uniform loops compute them). False when it doesn't reach the position.
bool yetiClusterLight(int li, vec3 position, vec3 n, bool shadowed, out vec3 l, out vec3 radiance)
{
    YetiLight light = yetiLights[li];
    l = vec3(0.0);
    radiance = vec3(0.0);
    vec3 d = light.posRange.xyz - position;
    float dist = length(d);
    float x = clamp(dist / max(light.posRange.w, 0.0001), 0.0, 1.0);
    float falloff = (1.0 - x * x) * (1.0 - x * x);
    if (falloff <= 0.0 || dist <= 0.0) return false;
    l = d / dist;
    if (light.colorType.w > 0.5)
    {
        float cone = smoothstep(light.extra.x, light.dirInner.w, dot(-l, light.dirInner.xyz));
        if (cone <= 0.0) return false;
#ifdef YETI_RT_SHADOWS
        // M23b B2: every light that casts shadows traces them (extra.y), not only the shadow atlas's few.
        if (yetiRtLocalOn())
        {
            if (shadowed && light.extra.y > 0.5) cone *= yetiRtLocalVisibility(position, n, light.posRange.xyz);
        }
        else
#endif
        if (shadowed)
            for (int s = 0; s < MAX_SHADOW_SPOT; s++)
                if (s < spotShadowCount && yetiClusterShadow(s, li))
                {
                    cone *= yetiSpotShadow(s, position, n, l);
                    break;
                }
        falloff *= cone;
    }
#ifdef YETI_RT_SHADOWS
    else if (yetiRtLocalOn())
    {
        if (shadowed && light.extra.y > 0.5) falloff *= yetiRtLocalVisibility(position, n, light.posRange.xyz);
    }
#endif
    else if (shadowed)
    {
        for (int s = 0; s < MAX_SHADOW_POINT; s++)
            if (s < pointShadowCount && yetiClusterShadow(16 + s, li))
            {
                falloff *= yetiPointShadow(s, position, n, l, light.posRange.xyz);
                break;
            }
    }
    radiance = light.colorType.rgb * falloff;
    return true;
}
#endif

// The debug overlays: the shadow cascades' tints (ShadowSettings.Debug) and the light clusters' heat map
// (ClusteredLighting.DebugHeatmap), in either model.
vec3 yetiDebugOverlays(vec3 color, vec3 position)
{
    if (shadowDebug != 0 && shadowLight >= 0)
    {
        const vec3 tints[4] = vec3[4](vec3(1.0, 0.35, 0.35), vec3(0.35, 1.0, 0.35), vec3(0.4, 0.5, 1.0), vec3(1.0, 1.0, 0.3));
        if (dot(position - viewPos, viewDir) < shadowDistance) color *= tints[yetiCascadeIndex(position)];
    }
#ifdef YETI_CLUSTERS
    if (yetiClustered != 0 && yetiClusterView.depth.z > 0.0) color = mix(color, yetiClusterHeat(yetiClusterAt(position, viewPos, viewDir).y), 0.75);
#endif
    return color;
}

// Classic (pre-M22): ambient + every light (directional, point, spot, with their shadows), Lambert diffuse plus a little
// Blinn-Phong specular, all in display values.
vec3 yetiLightClassic(vec3 albedo, vec3 position, vec3 n)
{
    vec3 v = normalize(viewPos - position);
    vec3 diffuse = vec3(0.0);
    vec3 specular = vec3(0.0);
    bool shadowed = receiveShadows != 0;

    for (int i = 0; i < MAX_DIRECTIONAL; i++)
    {
        if (i >= dirCount) break;
        vec3 radiance = dirColor[i];
        if (i == shadowLight && shadowed) radiance *= yetiDirectionalShadow(position, n, -dirDirection[i]);
        yetiAddLight(n, v, -dirDirection[i], radiance, diffuse, specular);
    }
#ifdef YETI_CLUSTERS
    if (yetiClustered != 0)
    {
        uvec2 cell = yetiClusterAt(position, viewPos, viewDir);
        for (uint k = 0u; k < cell.y; k++)
        {
            vec3 l, radiance;
            if (yetiClusterLight(int(yetiClusterIndices[cell.x + k]), position, n, shadowed, l, radiance))
                yetiAddLight(n, v, l, radiance, diffuse, specular);
        }
    }
    else
#endif
    {
        for (int i = 0; i < MAX_POINT; i++)
        {
            if (i >= pointCount) break;
            vec3 d = pointPosition[i] - position;
            float dist = length(d);
            float x = clamp(dist / max(pointRange[i], 0.0001), 0.0, 1.0);
            float falloff = (1.0 - x * x) * (1.0 - x * x); // smooth, reaches 0 at the range
            if (falloff <= 0.0 || dist <= 0.0) continue;
            vec3 l = d / dist;
            if (i < pointShadowCount && i < MAX_SHADOW_POINT && shadowed) falloff *= yetiPointShadow(i, position, n, l, pointPosition[i]);
            yetiAddLight(n, v, l, pointColor[i] * falloff, diffuse, specular);
        }
        for (int i = 0; i < MAX_SPOT; i++)
        {
            if (i >= spotCount) break;
            vec3 d = spotPosition[i] - position;
            float dist = length(d);
            float x = clamp(dist / max(spotRange[i], 0.0001), 0.0, 1.0);
            float falloff = (1.0 - x * x) * (1.0 - x * x);
            if (falloff <= 0.0 || dist <= 0.0) continue;
            vec3 l = d / dist;
            float cone = smoothstep(spotCone[i].y, spotCone[i].x, dot(-l, spotDirection[i]));
            if (cone <= 0.0) continue;
            if (i < spotShadowCount && i < MAX_SHADOW_SPOT && shadowed) cone *= yetiSpotShadow(i, position, n, l);
            yetiAddLight(n, v, l, spotColor[i] * (falloff * cone), diffuse, specular);
        }
    }

    vec3 color = albedo * (mix(ambientGround, ambient, n.y * 0.5 + 0.5) + diffuse) + specular;
    return yetiDebugOverlays(color, position);
}

// ---- PBR ----

// The atlas tile of roughness level `level` (0..YETI_IBL_LEVELS-1) in IBL row `row`: x, y, size in pixels. Mirrors
// IblAtlas in C#: a 256 x 128 row, level 0 128 px at the left, then 64, 32, 16, 8 along the top; the irradiance 32 px
// under level 1; the BRDF lookup table (row 0 only) 64 px at the lower right.
vec3 yetiIblTile(int row, int level)
{
    float y = float(row) * 128.0;
    if (level <= 0) return vec3(0.0, y, 128.0);
    if (level == 1) return vec3(128.0, y, 64.0);
    if (level == 2) return vec3(192.0, y, 32.0);
    if (level == 3) return vec3(224.0, y, 16.0);
    return vec3(240.0, y, 8.0);
}

vec3 yetiIblFetch(vec3 tile, vec3 dir)
{
    vec2 px = tile.xy + clamp(yetiOctEncode(dir) * tile.z, vec2(0.5), vec2(tile.z - 0.5));
    return textureLod(yetiIbl, px / vec2(256.0, 128.0 * yetiIblParams.w), 0.0).rgb;
}

// Prefiltered radiance along dir at a perceptual roughness, from one atlas row (levels blended).
vec3 yetiIblSpecularRow(int row, vec3 dir, float roughness)
{
    float level = clamp(roughness, 0.0, 1.0) * float(YETI_IBL_LEVELS - 1);
    int l0 = int(floor(level));
    int l1 = min(l0 + 1, YETI_IBL_LEVELS - 1);
    return mix(yetiIblFetch(yetiIblTile(row, l0), dir), yetiIblFetch(yetiIblTile(row, l1), dir), level - float(l0));
}

// Cosine-weighted irradiance / pi (the radiance a white Lambert surface reflects) facing n, from one atlas row.
vec3 yetiIblIrradianceRow(int row, vec3 n)
{
    return yetiIblFetch(vec3(128.0, float(row) * 128.0 + 64.0, 32.0), n);
}

// The split-sum scale and bias for f0 (Karis 2013), from the baked lookup table.
vec2 yetiEnvBrdf(float nv, float roughness)
{
    vec2 uv = vec2(clamp(nv, 0.0, 1.0), clamp(roughness, 0.0, 1.0)) * (63.0 / 64.0) + 0.5 / 64.0;
    vec2 px = vec2(192.0, 64.0) + uv * 64.0;
    return textureLod(yetiIbl, px / vec2(256.0, 128.0 * yetiIblParams.w), 0.0).rg;
}

// The same, analytic (Karis' mobile fit), for when no atlas is baked.
vec2 yetiEnvBrdfApprox(float nv, float roughness)
{
    const vec4 c0 = vec4(-1.0, -0.0275, -0.572, 0.022);
    const vec4 c1 = vec4(1.0, 0.0425, 1.04, -0.04);
    vec4 r = roughness * c0 + c1;
    float a004 = min(r.x * r.x, exp2(-9.28 * nv)) * r.x + r.y;
    return vec2(-1.04, 1.04) * a004 + r.zw;
}

// The weight of probe i at position (1 deep inside its box, falling to 0 at the box over its blend distance).
float yetiProbeWeight(int i, vec3 position)
{
    vec3 inside = min(position - yetiProbeMin[i].xyz, yetiProbeMax[i].xyz - position);
    float d = min(inside.x, min(inside.y, inside.z));
    if (d <= 0.0) return 0.0;
    float blend = yetiProbeMax[i].w;
    return blend > 0.0 ? clamp(d / blend, 0.0, 1.0) : 1.0;
}

// Parallax correction: the direction from probe i's capture point to where the ray position + t*dir leaves its box.
vec3 yetiProbeDirection(int i, vec3 position, vec3 dir)
{
    vec3 safe = vec3(abs(dir.x) > 1e-5 ? dir.x : 1e-5, abs(dir.y) > 1e-5 ? dir.y : 1e-5, abs(dir.z) > 1e-5 ? dir.z : 1e-5);
    vec3 t1 = (yetiProbeMax[i].xyz - position) / safe;
    vec3 t2 = (yetiProbeMin[i].xyz - position) / safe;
    vec3 far = max(t1, t2);
    float t = max(min(far.x, min(far.y, far.z)), 0.0);
    return position + dir * t - yetiProbeCenter[i].xyz;
}

// Indirect specular radiance (linear) along r: the probes around position, blended in order, then the sky's.
vec3 yetiEnvSpecular(vec3 position, vec3 r, float roughness)
{
    vec3 sum = vec3(0.0);
    float covered = 0.0;
    for (int i = 0; i < MAX_PROBES; i++)
    {
        if (i >= yetiProbeCount || covered >= 0.999) break;
        float w = yetiProbeWeight(i, position) * (1.0 - covered);
        if (w <= 0.0) continue;
        int row = int(yetiProbeMin[i].w + 0.5);
        sum += yetiIblSpecularRow(row, yetiProbeDirection(i, position, r), roughness) * (yetiProbeCenter[i].w * w);
        covered += w;
    }
    return sum + yetiIblSpecularRow(0, r, roughness) * (1.0 - covered);
}

// Indirect diffuse (irradiance / pi, linear) facing n: the probes around position, then the sky's.
vec3 yetiEnvDiffuse(vec3 position, vec3 n)
{
    vec3 sum = vec3(0.0);
    float covered = 0.0;
    for (int i = 0; i < MAX_PROBES; i++)
    {
        if (i >= yetiProbeCount || covered >= 0.999) break;
        float w = yetiProbeWeight(i, position) * (1.0 - covered);
        if (w <= 0.0) continue;
        sum += yetiIblIrradianceRow(int(yetiProbeMin[i].w + 0.5), n) * (yetiProbeCenter[i].w * w);
        covered += w;
    }
    return sum + yetiIblIrradianceRow(0, n) * (1.0 - covered);
}

#ifdef YETI_RT_GI
// M23b B7a: the share of the image-based light at position that comes from the sky, not from the reflection probes
// around it (whose captures already hold the scene's occlusion).
float yetiEnvSkyShare(vec3 position)
{
    float covered = 0.0;
    for (int i = 0; i < MAX_PROBES; i++)
    {
        if (i >= yetiProbeCount || covered >= 0.999) break;
        covered += yetiProbeWeight(i, position) * (1.0 - covered);
    }
    return 1.0 - covered;
}
#endif

// One light's Cook-Torrance contribution (linear): GGX, height-correlated Smith visibility, Schlick Fresnel, and a
// Lambert diffuse scaled by (1 - F), with pi folded into the light (a white surface facing a light of colour c shows c).
void yetiAddLightPbr(vec3 n, vec3 v, vec3 l, vec3 radiance, vec3 diffuseColor, vec3 f0, float a, inout vec3 total)
{
    float nl = dot(n, l);
    if (nl <= 0.0) return;
    vec3 h = normalize(l + v);
    float nv = max(dot(n, v), 1e-4);
    float nh = max(dot(n, h), 0.0);
    vec3 f = yetiF_Schlick(f0, dot(v, h));
    vec3 specular = f * (yetiD_GGX(nh, a) * yetiV_SmithGGXCorrelated(nv, nl, a));
    total += (diffuseColor * (vec3(1.0) - f) + YETI_PI * specular) * radiance * nl;
}

// M24 A1 (D-078): the light a thin surface (a leaf, a blade of grass) lets through from a light behind it (linear):
// diffuse transmission (the back face's N.L) plus a forward-scattering lobe towards the viewer looking into the light
// (Barre-Brisebois and Bouchard 2011, the light bent 0.2 towards the normal, power 4), both scaled by how thin the
// surface is (1 - thickness; the lobe twice), tinted by the surface's diffuse colour and translucency.rgb (the
// material's tint times its strength). The caller applies the light's shadow (seen from the lit side).
vec3 yetiTransmission(vec3 n, vec3 v, vec3 l, vec3 radiance, vec3 diffuseColor, vec4 translucency)
{
    float thin = 1.0 - clamp(translucency.a, 0.0, 1.0);
    float back = max(-dot(n, l), 0.0);
    float forward = pow(clamp(-dot(v, normalize(l + n * 0.2)), 0.0, 1.0), 4.0);
    return diffuseColor * translucency.rgb * radiance * (thin * (back + forward * thin));
}

// Lagarde and de Rousiers 2014: the reflection's share of an ambient occlusion, by view angle and roughness (rough and
// grazing reflections lose as much as the diffuse light, a mirror seen head-on less). 1 where occlusion is 1.
float yetiSpecularOcclusion(float nv, float occlusion, float a)
{
    return clamp(pow(nv + occlusion, exp2(-16.0 * a - 1.0)) - 1.0 + occlusion, 0.0, 1.0);
}

// PBR: every light, then the indirect light (image-based from the sky and the probes, or the hemispheric ambient), in
// linear light. albedo is a display colour; occlusion darkens the indirect light only.
vec3 yetiShadePbr(vec3 albedo, float metallic, float roughness, float occlusion, vec3 position, vec3 n);

// yetiShadePbr with the foliage inputs (M24 A1): translucency (rgb: the tint times the strength, linear, zero for an
// opaque surface; a: the thickness 0..1) lets the directional lights through (yetiTransmission), their shadow then seen
// from the lit side so a leaf doesn't shadow its own back; foliage turns the occlusion's darkening of the reflections
// into specular occlusion (yetiSpecularOcclusion), so dense grass and leaves lose the open sky's sheen with their
// occlusion. With translucency zero and foliage false, the same as yetiShadePbr.
vec3 yetiShadePbrFoliage(vec3 albedo, float metallic, float roughness, float occlusion, vec3 position, vec3 n, vec4 translucency, bool foliage)
{
    bool translucent = max(translucency.r, max(translucency.g, translucency.b)) > 0.0;
    vec3 c = yetiToLinear(albedo);
    metallic = clamp(metallic, 0.0, 1.0);
    float r = clamp(roughness, YETI_MIN_ROUGHNESS, 1.0);
    float a = r * r;
    vec3 f0 = mix(vec3(0.04), c, metallic);
    vec3 diffuseColor = c * (1.0 - metallic);
    vec3 v = normalize(viewPos - position);
    float nv = max(dot(n, v), 1e-4);
    vec3 total = vec3(0.0);
    bool shadowed = receiveShadows != 0;

    for (int i = 0; i < MAX_DIRECTIONAL; i++)
    {
        if (i >= dirCount) break;
        vec3 radiance = dirColor[i];
        // A translucent surface lit from behind takes the shadow on its lit side (the normal offset towards the light).
        bool transmits = translucent && dot(n, dirDirection[i]) > 0.0;
        // M24 A4: and no contact shadows there, so the leaf keeps its glow (its neighbours would shadow a ray towards the
        // sun). The mapped shadow is called the same way in every pixel (the ray-traced variant's quad filter).
        if (i == shadowLight && shadowed)
        {
            float sun = yetiDirectionalShadowMapped(position, transmits ? -n : n, -dirDirection[i]);
#ifdef YETI_V2
            if (!transmits && sun > 0.0) sun = min(sun, yetiContactShadow(position, n, -dirDirection[i]));
#endif
            radiance *= sun;
        }
        yetiAddLightPbr(n, v, -dirDirection[i], yetiToLinear(radiance), diffuseColor, f0, a, total);
        if (translucent) total += yetiTransmission(n, v, -dirDirection[i], yetiToLinear(radiance), diffuseColor, translucency);
    }
#ifdef YETI_CLUSTERS
    if (yetiClustered != 0)
    {
        uvec2 cell = yetiClusterAt(position, viewPos, viewDir);
        for (uint k = 0u; k < cell.y; k++)
        {
            vec3 l, radiance;
            if (yetiClusterLight(int(yetiClusterIndices[cell.x + k]), position, n, shadowed, l, radiance))
                yetiAddLightPbr(n, v, l, yetiToLinear(radiance), diffuseColor, f0, a, total);
        }
    }
    else
#endif
    {
        for (int i = 0; i < MAX_POINT; i++)
        {
            if (i >= pointCount) break;
            vec3 d = pointPosition[i] - position;
            float dist = length(d);
            float x = clamp(dist / max(pointRange[i], 0.0001), 0.0, 1.0);
            float falloff = (1.0 - x * x) * (1.0 - x * x);
            if (falloff <= 0.0 || dist <= 0.0) continue;
            vec3 l = d / dist;
            if (i < pointShadowCount && i < MAX_SHADOW_POINT && shadowed) falloff *= yetiPointShadow(i, position, n, l, pointPosition[i]);
            yetiAddLightPbr(n, v, l, yetiToLinear(pointColor[i] * falloff), diffuseColor, f0, a, total);
        }
        for (int i = 0; i < MAX_SPOT; i++)
        {
            if (i >= spotCount) break;
            vec3 d = spotPosition[i] - position;
            float dist = length(d);
            float x = clamp(dist / max(spotRange[i], 0.0001), 0.0, 1.0);
            float falloff = (1.0 - x * x) * (1.0 - x * x);
            if (falloff <= 0.0 || dist <= 0.0) continue;
            vec3 l = d / dist;
            float cone = smoothstep(spotCone[i].y, spotCone[i].x, dot(-l, spotDirection[i]));
            if (cone <= 0.0) continue;
            if (i < spotShadowCount && i < MAX_SHADOW_SPOT && shadowed) cone *= yetiSpotShadow(i, position, n, l);
            yetiAddLightPbr(n, v, l, yetiToLinear(spotColor[i] * (falloff * cone)), diffuseColor, f0, a, total);
        }
    }

    // Indirect light: split-sum image-based lighting, or the hemispheric ambient (diffuse, and reflected for specular).
    vec3 rdir = reflect(-v, n);
    vec3 irradiance, prefiltered;
    vec2 brdf;
    if (yetiIblParams.x > 0.5)
    {
        // Matched (the default): the diffuse light is scaled per channel so the sky's light from straight above has
        // Lighting.Ambient's colour and brightness (a game keeps its ambient and gains the sky's directions), the
        // reflections by brightness only. Mirror-like reflections keep the sky's own brightness (a lake shows the
        // sky); the scale takes over as the surface gets rougher.
        vec3 diffuseScale = vec3(1.0);
        float specularScale = 1.0;
        if (yetiIblParams.x > 1.5)
        {
            const vec3 luma = vec3(0.2126, 0.7152, 0.0722);
            vec3 up = yetiIblIrradianceRow(0, vec3(0.0, 1.0, 0.0));
            vec3 target = yetiToLinear(ambient);
            float scale = dot(target, luma) / max(dot(up, luma), 1e-4);
            diffuseScale = min(target / max(up, vec3(1e-4)), vec3(scale * 4.0));
            float glossy = (1.0 - r) * (1.0 - r);
            specularScale = mix(scale, 1.0, glossy * glossy);
        }
        irradiance = yetiEnvDiffuse(position, n) * (diffuseScale * yetiIblParams.z);
        prefiltered = yetiIblParams.y > 0.0 ? yetiEnvSpecular(position, rdir, r) * (yetiIblParams.y * specularScale) : yetiToLinear(mix(ambientGround, ambient, rdir.y * 0.5 + 0.5));
        brdf = yetiEnvBrdf(nv, r);
    }
    else
    {
        irradiance = yetiToLinear(mix(ambientGround, ambient, n.y * 0.5 + 0.5));
        prefiltered = yetiToLinear(mix(ambientGround, ambient, rdir.y * 0.5 + 0.5));
        brdf = yetiEnvBrdfApprox(nv, r);
    }
#ifdef YETI_RT_GI
    if (yetiGiCells.w != 0)
    {
        // M23b B3a: the probes' irradiance in place of the sky's and the probes' (or the hemispheric) diffuse ambient,
        // faded back to it at the volume's edge.
        float inside;
        vec3 gi = yetiGiIrradiance(YetiGi(yetiGiVolume, yetiGiCounts, yetiGiCells, yetiGiAtlas, yetiGiBias), position, n, v, inside) * yetiGiBias.z;
        // M23b B7a: specular occlusion. The reflected ambient still comes from the sky, which the probes see only part
        // of here. The share of the replaced diffuse ambient the probes give (at most all of it) stands for the sky's
        // visibility, turned into the reflection's by roughness and view angle (Lagarde and de Rousiers 2014: rough
        // and grazing reflections lose as much as the diffuse light, a mirror seen head-on less), and applied to the
        // sky's share of the reflection (the reflection probes' captures already hold the occlusion), scaled by
        // RayTracedGlobalIllumination.SpecularOcclusion (yetiGiAtlas.w, a float's bits). Without it a surface under a
        // canopy keeps the open sky's sheen over its darker diffuse light, a grey film.
        const vec3 giLuma = vec3(0.2126, 0.7152, 0.0722);
        float seen = clamp(dot(gi, giLuma) / max(dot(irradiance, giLuma), 1e-4), 0.0, 1.0);
        float specularSeen = clamp(pow(nv + seen, exp2(-16.0 * a - 1.0)) - 1.0 + seen, 0.0, 1.0);
        float skyShare = yetiIblParams.x > 0.5 ? yetiEnvSkyShare(position) : 1.0;
        prefiltered *= mix(1.0, specularSeen, inside * skyShare * intBitsToFloat(yetiGiAtlas.w));
        irradiance = mix(irradiance, gi, inside);
    }
#endif
#ifdef YETI_SPECULAR_HOOK
    prefiltered = YETI_SPECULAR_HOOK(prefiltered, r); // M22 S4: lit.frag blends in last frame's screen-space reflections
#endif
    if (foliage) total += diffuseColor * irradiance * occlusion + prefiltered * (f0 * brdf.x + brdf.y) * yetiSpecularOcclusion(nv, occlusion, a);
    else total += (diffuseColor * irradiance + prefiltered * (f0 * brdf.x + brdf.y)) * occlusion;
    return total;
}

vec3 yetiShadePbr(vec3 albedo, float metallic, float roughness, float occlusion, vec3 position, vec3 n)
{
    return yetiShadePbrFoliage(albedo, metallic, roughness, occlusion, position, n, vec4(0.0), false);
}

// The debug overlays (the shadow cascades' tints, the clusters' heat map), in either model; the PBR path's name for them.
vec3 yetiCascadeDebug(vec3 color, vec3 position)
{
    return yetiDebugOverlays(color, position);
}

// Every light and the indirect light on a surface with PBR inputs, as a display colour (fog not applied). Classic
// ignores metallic, roughness and occlusion.
vec3 yetiLightPbr(vec3 albedo, float metallic, float roughness, float occlusion, vec3 position, vec3 n)
{
    if (yetiLightModel == 0) return yetiLightClassic(albedo, position, n);
    return yetiCascadeDebug(yetiToDisplay(yetiShadePbr(albedo, metallic, roughness, occlusion, position, n)), position);
}

// Every light on a surface of the given albedo, as a display colour, in the current Lighting.Model (PBR: a dielectric of
// roughness YETI_DEFAULT_ROUGHNESS).
vec3 yetiLight(vec3 albedo, vec3 position, vec3 n)
{
    return yetiLightPbr(albedo, 0.0, YETI_DEFAULT_ROUGHNESS, 1.0, position, n);
}

// The fog between the camera and position over a display colour: the volumetric fog while the camera has one (M22 S8),
// else the distance fog (Lighting.Fog), else the colour unchanged.
vec3 yetiFog(vec3 color, vec3 position)
{
#ifdef YETI_FOG_VOLUME
    if (yetiFogVolumeActive()) return yetiFogVolumeApply(color, position);
#endif
    if (fogEnabled == 0) return color;
    float dist = length(viewPos - position);
    float f = clamp((fogEnd - dist) / max(fogEnd - fogStart, 0.0001), 0.0, 1.0);
    return mix(fogColor, color, f);
}

#endif
