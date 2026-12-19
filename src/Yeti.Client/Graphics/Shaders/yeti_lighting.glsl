// Yeti lighting, shared by the built-in lit.frag and any surface shader that wants the engine's lights and shadows:
//     #include "yeti_lighting.glsl"
// after the #version line (the engine expands the include). It declares the camera, light, fog and shadow uniforms
// listed in Lighting's docs, and provides:
//     vec3 yetiFacingNormal(vec3 n)                       flips n on back faces (handles off-screen passes)
//     vec3 yetiLight(vec3 albedo, vec3 position, vec3 n)  ambient + every light (with shadows) + specular
//     vec3 yetiFog(vec3 color, vec3 position)
// It includes yeti_platform.glsl (flipFacing, yetiFragCoord, yetiFrontFacing, yetiNdcToUv).
// Don't redeclare these uniforms in a shader that includes it.
#ifndef YETI_LIGHTING_GLSL
#define YETI_LIGHTING_GLSL
#include "yeti_platform.glsl"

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
    float lit = 0.0;
    float taps = 0.0;
    for (int y = -2; y <= 2; y++)
    {
        if (abs(y) > shadowKernel) continue;
        for (int x = -2; x <= 2; x++)
        {
            if (abs(x) > shadowKernel) continue;
            float d = texture(shadowMap, clamp(uv + vec2(x, y) * shadowAtlasTexel, lo, hi)).r;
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

// 1 = fully lit, 0 = fully shadowed by the directional shadow light.
float yetiDirectionalShadow(vec3 position, vec3 n, vec3 l)
{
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
    int kernel = int(localShadowBias.w + 0.5);
    float lit = 0.0;
    float taps = 0.0;
    for (int y = -2; y <= 2; y++)
    {
        if (abs(y) > kernel) continue;
        for (int x = -2; x <= 2; x++)
        {
            if (abs(x) > kernel) continue;
            float d = yetiLinearDepth(texture(localShadowMap, clamp(uv + vec2(x, y) * localShadowTexel, lo, hi)).r, near, far);
            lit += current <= d ? 1.0 : 0.0;
            taps += 1.0;
        }
    }
    return mix(1.0, lit / max(taps, 1.0), localShadowBias.z);
}

float yetiSpotShadow(int i, vec3 position, vec3 n, vec3 l)
{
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

// Ambient + every light (directional, point, spot, with their shadows) on a surface of the given albedo.
vec3 yetiLight(vec3 albedo, vec3 position, vec3 n)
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

    vec3 color = albedo * (mix(ambientGround, ambient, n.y * 0.5 + 0.5) + diffuse) + specular;
    if (shadowDebug != 0 && shadowLight >= 0)
    {
        const vec3 tints[4] = vec3[4](vec3(1.0, 0.35, 0.35), vec3(0.35, 1.0, 0.35), vec3(0.4, 0.5, 1.0), vec3(1.0, 1.0, 0.3));
        if (dot(position - viewPos, viewDir) < shadowDistance) color *= tints[yetiCascadeIndex(position)];
    }
    return color;
}

vec3 yetiFog(vec3 color, vec3 position)
{
    if (fogEnabled == 0) return color;
    float dist = length(viewPos - position);
    float f = clamp((fogEnd - dist) / max(fogEnd - fogStart, 0.0001), 0.0, 1.0);
    return mix(fogColor, color, f);
}

#endif
