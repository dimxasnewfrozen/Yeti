#version 330

// Yeti built-in terrain shader (fragment): up to 8 splat-blended layers, each tiled in world space and tinted, with an
// optional height blend (each texture's brightness sharpens the transitions), triplanar mapping per layer for cliffs,
// and normal maps while the terrain has at most 4 layers. Per-pixel normals come from the height texture. Lit, shadowed
// and fogged by yeti_lighting.glsl. M24: anti-tiling per layer (layerParams.w > 0): the layer's colour is read twice,
// each read shifted by a random offset that changes smoothly across the ground (a value noise over a few repeats), and
// the two are blended (Quilez's "texture repetition", technique 3), so the texture no longer repeats in a visible grid;
// in the distance (from 16 to 64 repeats away) a third read at a rotated, about 6x larger scale is blended in, so far
// slopes don't show the repeat's own pattern as a fine honeycomb.
#include "yeti_lighting.glsl"

in vec3 fragPosition;
in vec2 fragSample;

#ifndef YETI_V2 // M23 A6d: the engine's v2 program reads these from the draw's record (yeti_v2_draw.glsl)
uniform sampler2D terrainHeight;
uniform sampler2D terrainSplat0;   // weights of layers 0..3
uniform sampler2D terrainSplat1;   // weights of layers 4..7
uniform sampler2D layerAlbedo0;
uniform sampler2D layerAlbedo1;
uniform sampler2D layerAlbedo2;
uniform sampler2D layerAlbedo3;
uniform sampler2D layerAlbedo4;
uniform sampler2D layerAlbedo5;
uniform sampler2D layerAlbedo6;
uniform sampler2D layerAlbedo7;
uniform sampler2D layerNormal0;    // normal maps, used only while useNormals is set (at most 4 layers)
uniform sampler2D layerNormal1;
uniform sampler2D layerNormal2;
uniform sampler2D layerNormal3;
uniform vec4 layerTint[8];
uniform vec4 layerParams[8];       // x: 1 / tiling, y: triplanar, z: has a normal map, w: anti-tiling (0 off .. 1)
uniform int layerCount;
uniform int useNormals;
uniform float terrainBlend;        // height-blend sharpness, 0 for linear blending
uniform vec2 terrainCell;
uniform vec2 terrainSamples;
uniform vec2 terrainSplatScale;    // splat texels per sample, minus the end
uniform vec2 terrainSplatSize;
uniform vec3 terrainBaseColor;     // the color with no layers
#endif

#ifdef YETI_V2
// M23 A6d: the v2 program declares what the v1 toolchain injects: zero G-buffer-lite outputs (camera motion only, no
// reflections) for camera passes with motion-vector and surface targets.
layout(location = 0) out vec4 finalColor;
#ifdef YETI_GBUFFER
layout(location = 1) out vec4 yetiGBufferVelocity;
layout(location = 2) out vec4 yetiGBufferSurface;
#endif
#else
out vec4 finalColor;
#endif

float heightAt(vec2 s)
{
    return texture(terrainHeight, (s + 0.5) / terrainSamples).r;
}

// Anti-tiling (M24): a smooth value noise over the texture's repeats, which picks the offsets.
float yetiTileHash(vec2 p)
{
    return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453);
}

float yetiTileNoise(vec2 p)
{
    vec2 i = floor(p);
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    return mix(mix(yetiTileHash(i), yetiTileHash(i + vec2(1.0, 0.0)), f.x), mix(yetiTileHash(i + vec2(0.0, 1.0)), yetiTileHash(i + vec2(1.0, 1.0)), f.x), f.y);
}

// The two offsets at uv (in repeats), scaled by amount, and the blend between them.
void yetiTileOffsets(vec2 uv, float amount, out vec2 a, out vec2 b, out float f)
{
    float k = yetiTileNoise(uv * 0.125) * 8.0;
    float i = floor(k);
    f = k - i;
    a = sin(vec2(3.0, 7.0) * i) * amount;
    b = sin(vec2(3.0, 7.0) * (i + 1.0)) * amount;
}

// The two reads blended, with a contrast term that hides the crossfade (the brighter read wins sooner).
vec3 yetiTileBlend(vec3 a, vec3 b, float f)
{
    return mix(a, b, smoothstep(0.2, 0.8, f - 0.1 * dot(a - b, vec3(1.0))));
}

// The distant scale: uv rotated by about 37 degrees and 6.3x larger (an odd ratio, so the two repeats never line up).
vec2 yetiTileFar(vec2 uv)
{
    return mat2(0.1272, -0.0959, 0.0959, 0.1272) * uv;
}

// How much of the distant scale shows at p for a layer of 1 / tiling scale (0 near, up to 0.5 far), times amount.
float yetiTileDistance(vec3 p, float scale, float amount)
{
    if (amount <= 0.0) return 0.0;
    float repeats = length(p - viewPos) * scale;
    return 0.5 * amount * smoothstep(16.0, 64.0, repeats);
}

#ifdef YETI_V2
// M23 A6d: Vulkan GLSL builds a sampler at its point of use, so the v2 program passes the layer's v1 unit
// (layerAlbedoN, layerNormalN are unit numbers there) and builds the sampler from the draw record here.
vec3 tiled(int unit, vec2 uv, float amount, float far)
{
    if (amount <= 0.0) return texture(yetiDrawTexture(unit), uv).rgb;
    vec2 a, b;
    float f;
    yetiTileOffsets(uv, amount, a, b, f);
    vec2 dx = dFdx(uv), dy = dFdy(uv);
    vec3 c = yetiTileBlend(textureGrad(yetiDrawTexture(unit), uv + a, dx, dy).rgb, textureGrad(yetiDrawTexture(unit), uv + b, dx, dy).rgb, f);
    vec2 uvFar = yetiTileFar(uv);
    return mix(c, textureGrad(yetiDrawTexture(unit), uvFar, yetiTileFar(dx), yetiTileFar(dy)).rgb, far);
}

vec3 sampleLayer(int unit, int i, vec3 p, vec3 n)
{
    vec4 prm = layerParams[i];
    float far = yetiTileDistance(p, prm.x, prm.w);
    if (prm.y > 0.5)
    {
        vec3 w = pow(abs(n), vec3(4.0));
        w /= (w.x + w.y + w.z);
        return tiled(unit, p.zy * prm.x, prm.w, far) * w.x + tiled(unit, p.xz * prm.x, prm.w, far) * w.y + tiled(unit, p.xy * prm.x, prm.w, far) * w.z;
    }
    return tiled(unit, p.xz * prm.x, prm.w, far);
}

vec3 sampleNormal(int unit, int i, vec3 p)
{
    if (layerParams[i].z < 0.5) return vec3(0.0, 0.0, 1.0);
    // Z rebuilt from X and Y, as in lit.frag (two-channel formats such as BC5 don't store it).
    vec2 xy = texture(yetiDrawTexture(unit), p.xz * layerParams[i].x).xy * 2.0 - 1.0;
    return vec3(xy, sqrt(max(0.0, 1.0 - dot(xy, xy))));
}
#else
vec3 tiled(sampler2D tex, vec2 uv, float amount, float far)
{
    if (amount <= 0.0) return texture(tex, uv).rgb;
    vec2 a, b;
    float f;
    yetiTileOffsets(uv, amount, a, b, f);
    vec2 dx = dFdx(uv), dy = dFdy(uv);
    vec3 c = yetiTileBlend(textureGrad(tex, uv + a, dx, dy).rgb, textureGrad(tex, uv + b, dx, dy).rgb, f);
    vec2 uvFar = yetiTileFar(uv);
    return mix(c, textureGrad(tex, uvFar, yetiTileFar(dx), yetiTileFar(dy)).rgb, far);
}

vec3 sampleLayer(sampler2D tex, int i, vec3 p, vec3 n)
{
    vec4 prm = layerParams[i];
    float far = yetiTileDistance(p, prm.x, prm.w);
    if (prm.y > 0.5)
    {
        vec3 w = pow(abs(n), vec3(4.0));
        w /= (w.x + w.y + w.z);
        return tiled(tex, p.zy * prm.x, prm.w, far) * w.x + tiled(tex, p.xz * prm.x, prm.w, far) * w.y + tiled(tex, p.xy * prm.x, prm.w, far) * w.z;
    }
    return tiled(tex, p.xz * prm.x, prm.w, far);
}

vec3 sampleNormal(sampler2D tex, int i, vec3 p)
{
    if (layerParams[i].z < 0.5) return vec3(0.0, 0.0, 1.0);
    // Z rebuilt from X and Y, as in lit.frag (two-channel formats such as BC5 don't store it).
    vec2 xy = texture(tex, p.xz * layerParams[i].x).xy * 2.0 - 1.0;
    return vec3(xy, sqrt(max(0.0, 1.0 - dot(xy, xy))));
}
#endif

void main()
{
    float hl = heightAt(fragSample - vec2(1.0, 0.0));
    float hr = heightAt(fragSample + vec2(1.0, 0.0));
    float hd = heightAt(fragSample - vec2(0.0, 1.0));
    float hu = heightAt(fragSample + vec2(0.0, 1.0));
    vec3 n = normalize(vec3((hl - hr) / (2.0 * terrainCell.x), 1.0, (hd - hu) / (2.0 * terrainCell.y)));

    vec3 albedo = terrainBaseColor;
    if (layerCount > 0)
    {
        vec2 splatUv = (fragSample * terrainSplatScale + 0.5) / terrainSplatSize;
        vec4 w0 = texture(terrainSplat0, splatUv);
        vec4 w1 = layerCount > 4 ? texture(terrainSplat1, splatUv) : vec4(0.0);
        float w[8] = float[8](w0.x, w0.y, w0.z, w0.w, w1.x, w1.y, w1.z, w1.w);
        vec3 c[8];
        c[0] = sampleLayer(layerAlbedo0, 0, fragPosition, n);
        c[1] = layerCount > 1 ? sampleLayer(layerAlbedo1, 1, fragPosition, n) : vec3(0.0);
        c[2] = layerCount > 2 ? sampleLayer(layerAlbedo2, 2, fragPosition, n) : vec3(0.0);
        c[3] = layerCount > 3 ? sampleLayer(layerAlbedo3, 3, fragPosition, n) : vec3(0.0);
        c[4] = layerCount > 4 ? sampleLayer(layerAlbedo4, 4, fragPosition, n) : vec3(0.0);
        c[5] = layerCount > 5 ? sampleLayer(layerAlbedo5, 5, fragPosition, n) : vec3(0.0);
        c[6] = layerCount > 6 ? sampleLayer(layerAlbedo6, 6, fragPosition, n) : vec3(0.0);
        c[7] = layerCount > 7 ? sampleLayer(layerAlbedo7, 7, fragPosition, n) : vec3(0.0);

        float total = 0.0;
        for (int i = 0; i < 8; i++)
        {
            if (i >= layerCount) w[i] = 0.0;
            total += w[i];
        }
        if (total <= 0.0) { w[0] = 1.0; total = 1.0; }
        if (terrainBlend > 0.0)
        {
            // Height blend: each layer's brightness raises it, and only the layers near the top show.
            float top = 0.0;
            float score[8];
            for (int i = 0; i < 8; i++)
            {
                score[i] = w[i] > 0.0 ? w[i] / total + dot(c[i], vec3(0.299, 0.587, 0.114)) * terrainBlend : -1.0;
                top = max(top, score[i]);
            }
            total = 0.0;
            for (int i = 0; i < 8; i++)
            {
                w[i] = max(score[i] - top + terrainBlend, 0.0);
                total += w[i];
            }
            total = max(total, 1e-5);
        }
        albedo = vec3(0.0);
        for (int i = 0; i < 8; i++) albedo += c[i] * layerTint[i].rgb * (w[i] / total);

        if (useNormals != 0)
        {
            vec3 t = sampleNormal(layerNormal0, 0, fragPosition) * w[0]
                   + (layerCount > 1 ? sampleNormal(layerNormal1, 1, fragPosition) * w[1] : vec3(0.0))
                   + (layerCount > 2 ? sampleNormal(layerNormal2, 2, fragPosition) * w[2] : vec3(0.0))
                   + (layerCount > 3 ? sampleNormal(layerNormal3, 3, fragPosition) * w[3] : vec3(0.0));
            t = normalize(t / total + vec3(0.0, 0.0, 1e-4));
            vec3 tangent = normalize(vec3(1.0, 0.0, 0.0) - n * n.x);
            vec3 bitangent = normalize(vec3(0.0, 0.0, 1.0) - n * n.z);
            n = normalize(tangent * t.x + bitangent * t.y + n * t.z);
        }
    }

    vec3 color = yetiLight(albedo, fragPosition, yetiFacingNormal(n));
    finalColor = vec4(yetiFog(color, fragPosition), 1.0);
#ifdef YETI_V2
#ifdef YETI_GBUFFER
    yetiGBufferVelocity = vec4(0.0);
    yetiGBufferSurface = vec4(0.0);
#endif
#endif
}
