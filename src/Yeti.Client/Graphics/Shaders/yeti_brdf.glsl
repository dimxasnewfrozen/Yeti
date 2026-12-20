// Yeti BRDF helpers (M22 S2, D-076 D2): the metallic-roughness GGX model the PBR lighting and the image-based lighting
// bakes share, plus the octahedral direction mapping of the IBL atlas. Included by yeti_lighting.glsl and the IBL bake
// shaders; a surface shader gets it through yeti_lighting.glsl. No uniforms.
//     float yetiD_GGX(float nh, float a)               normal distribution (a = roughness²)
//     float yetiV_SmithGGXCorrelated(float nv, float nl, float a)
//     vec3  yetiF_Schlick(vec3 f0, float vh)
//     vec2  yetiOctEncode(vec3 d)  / vec3 yetiOctDecode(vec2 uv)   unit direction <-> 0..1 square, +Y at the centre
//     vec3  yetiToLinear(vec3 c) / vec3 yetiToDisplay(vec3 c)       the engine's display colours <-> linear light
// The C# mirror (BrdfMath) is what the unit tests check.
#ifndef YETI_BRDF_GLSL
#define YETI_BRDF_GLSL

const float YETI_PI = 3.14159265359;

// The smallest perceptual roughness lit surfaces use: below it the GGX lobe is narrower than a pixel and aliases.
const float YETI_MIN_ROUGHNESS = 0.045;

// The roughness levels of the IBL atlas: level i is roughness i / (YETI_IBL_LEVELS - 1).
const int YETI_IBL_LEVELS = 5;

// Trowbridge-Reitz (GGX) normal distribution.
float yetiD_GGX(float nh, float a)
{
    float a2 = a * a;
    float d = nh * nh * (a2 - 1.0) + 1.0;
    return a2 / (YETI_PI * d * d);
}

// Height-correlated Smith-GGX visibility, V = G / (4 nl nv) (Heitz 2014).
float yetiV_SmithGGXCorrelated(float nv, float nl, float a)
{
    float a2 = a * a;
    float lv = nl * sqrt(nv * nv * (1.0 - a2) + a2);
    float ll = nv * sqrt(nl * nl * (1.0 - a2) + a2);
    return 0.5 / max(lv + ll, 1e-5);
}

// Schlick's Fresnel.
vec3 yetiF_Schlick(vec3 f0, float vh)
{
    float f = pow(1.0 - clamp(vh, 0.0, 1.0), 5.0);
    return f0 + (vec3(1.0) - f0) * f;
}

vec2 yetiSignNotZero(vec2 v)
{
    return vec2(v.x >= 0.0 ? 1.0 : -1.0, v.y >= 0.0 ? 1.0 : -1.0);
}

// A unit direction as a point of the 0..1 square: the upper hemisphere (+Y) in the inner diamond, the lower folded
// into the corners.
vec2 yetiOctEncode(vec3 d)
{
    d /= max(abs(d.x) + abs(d.y) + abs(d.z), 1e-8);
    vec2 p = d.xz;
    if (d.y < 0.0) p = (1.0 - abs(p.yx)) * yetiSignNotZero(p);
    return p * 0.5 + 0.5;
}

vec3 yetiOctDecode(vec2 uv)
{
    vec2 p = uv * 2.0 - 1.0;
    vec3 d = vec3(p.x, 1.0 - abs(p.x) - abs(p.y), p.y);
    if (d.y < 0.0) d.xz = (1.0 - abs(d.zx)) * yetiSignNotZero(d.xz);
    return normalize(d);
}

// The engine's colours (light, ambient, albedo, sky) are display values; PBR lights in linear light and encodes the
// result back, so a surface facing a light keeps the brightness Classic gives it.
vec3 yetiToLinear(vec3 c)
{
    return pow(max(c, vec3(0.0)), vec3(2.2));
}

vec3 yetiToDisplay(vec3 c)
{
    return pow(max(c, vec3(0.0)), vec3(1.0 / 2.2));
}

// Hammersley point i of n (radical inverse in base 2).
vec2 yetiHammersley(int i, int n)
{
    uint bits = uint(i);
    bits = (bits << 16u) | (bits >> 16u);
    bits = ((bits & 0x55555555u) << 1u) | ((bits & 0xAAAAAAAAu) >> 1u);
    bits = ((bits & 0x33333333u) << 2u) | ((bits & 0xCCCCCCCCu) >> 2u);
    bits = ((bits & 0x0F0F0F0Fu) << 4u) | ((bits & 0xF0F0F0F0u) >> 4u);
    bits = ((bits & 0x00FF00FFu) << 8u) | ((bits & 0xFF00FF00u) >> 8u);
    return vec2(float(i) / float(n), float(bits) * 2.3283064365386963e-10);
}

// A GGX-distributed half vector around n for the sample point xi.
vec3 yetiImportanceSampleGGX(vec2 xi, vec3 n, float a)
{
    float phi = 2.0 * YETI_PI * xi.x;
    float cosTheta = sqrt((1.0 - xi.y) / (1.0 + (a * a - 1.0) * xi.y));
    float sinTheta = sqrt(max(1.0 - cosTheta * cosTheta, 0.0));
    vec3 h = vec3(sinTheta * cos(phi), sinTheta * sin(phi), cosTheta);
    vec3 up = abs(n.z) < 0.999 ? vec3(0.0, 0.0, 1.0) : vec3(1.0, 0.0, 0.0);
    vec3 tx = normalize(cross(up, n));
    vec3 ty = cross(n, tx);
    return normalize(tx * h.x + ty * h.y + n * h.z);
}

#endif
