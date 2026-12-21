#version 330

// Yeti image-based lighting bake (fragment, M22 S2): one tile of the IBL atlas per draw, drawn with sky.vert's clip-space
// quad over the tile's viewport, so fragNdc spans the tile. The source (texture0) is an octahedral environment in linear
// light with mips (or, for mode 3, the six face views of a reflection probe).
//   mode 0: the specular level for `roughness` (GGX importance sampling, filtered by the source's mips)
//   mode 1: irradiance / pi (cosine-weighted)
//   mode 2: the split-sum BRDF lookup table (x: n.v, y: roughness), from no source
//   mode 3: a probe's six 90-degree face views (a 3 x 2 grid, +X -X +Y -Y +Z -Z) resampled into an octahedral map,
//           decoded to linear light
#include "yeti_brdf.glsl"

in vec2 fragNdc;

#ifdef YETI_V2
// M23 A6d: the engine's v2 program reads these from the draw's record (yeti_v2_draw.glsl: texture0 is its unit 0).
#include "yeti_v2_draw.glsl"
#else
uniform sampler2D texture0;
uniform int mode;
uniform float roughness;
uniform float sourceSize;   // the source's level-0 size in texels (octahedral: one side; faces: one face's side)
uniform int samples;
#endif

out vec4 finalColor;

const vec3 FACE_DIR[6] = vec3[6](vec3(1, 0, 0), vec3(-1, 0, 0), vec3(0, 1, 0), vec3(0, -1, 0), vec3(0, 0, 1), vec3(0, 0, -1));
const vec3 FACE_UP[6] = vec3[6](vec3(0, 1, 0), vec3(0, 1, 0), vec3(0, 0, 1), vec3(0, 0, 1), vec3(0, 1, 0), vec3(0, 1, 0));

vec3 source(vec3 dir, float lod)
{
    return textureLod(texture0, yetiOctEncode(dir), lod).rgb;
}

vec3 prefilter(vec3 n, float r)
{
    if (r <= 0.0) return source(n, 0.0);
    float a = r * r;
    float texelAngle = 4.0 * YETI_PI / (sourceSize * sourceSize);
    vec3 sum = vec3(0.0);
    float weight = 0.0;
    for (int i = 0; i < samples; i++)
    {
        vec3 h = yetiImportanceSampleGGX(yetiHammersley(i, samples), n, a);
        vec3 l = 2.0 * dot(n, h) * h - n; // view = normal (the split-sum assumption)
        float nl = dot(n, l);
        if (nl <= 0.0) continue;
        float nh = max(dot(n, h), 0.0);
        float pdf = yetiD_GGX(nh, a) * 0.25 + 1e-4;
        float sampleAngle = 1.0 / (float(samples) * pdf);
        float lod = max(0.5 * log2(sampleAngle / texelAngle) + 1.0, 0.0);
        sum += source(l, lod) * nl;
        weight += nl;
    }
    return weight > 0.0 ? sum / weight : source(n, 0.0);
}

vec3 irradiance(vec3 n)
{
    vec3 up = abs(n.y) < 0.999 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
    vec3 tx = normalize(cross(up, n));
    vec3 ty = cross(n, tx);
    float texelAngle = 4.0 * YETI_PI / (sourceSize * sourceSize);
    vec3 sum = vec3(0.0);
    for (int i = 0; i < samples; i++)
    {
        vec2 xi = yetiHammersley(i, samples);
        float phi = 2.0 * YETI_PI * xi.x;
        float cosTheta = sqrt(1.0 - xi.y);
        float sinTheta = sqrt(xi.y);
        vec3 l = tx * (sinTheta * cos(phi)) + ty * (sinTheta * sin(phi)) + n * cosTheta;
        float pdf = max(cosTheta, 1e-3) / YETI_PI;
        float lod = max(0.5 * log2(1.0 / (float(samples) * pdf) / texelAngle) + 1.0, 0.0);
        sum += source(l, lod);
    }
    return sum / float(samples);
}

vec2 integrateBrdf(float nv, float r)
{
    float a = r * r;
    vec3 v = vec3(sqrt(max(1.0 - nv * nv, 0.0)), 0.0, nv);
    vec3 n = vec3(0.0, 0.0, 1.0);
    float scale = 0.0;
    float bias = 0.0;
    for (int i = 0; i < samples; i++)
    {
        vec3 h = yetiImportanceSampleGGX(yetiHammersley(i, samples), n, a);
        vec3 l = 2.0 * dot(v, h) * h - v;
        float nl = l.z;
        float nh = max(h.z, 0.0);
        float vh = max(dot(v, h), 0.0);
        if (nl <= 0.0 || nh <= 0.0) continue;
        float gv = 4.0 * yetiV_SmithGGXCorrelated(nv, nl, a) * nl * vh / nh;
        float fc = pow(1.0 - vh, 5.0);
        scale += (1.0 - fc) * gv;
        bias += fc * gv;
    }
    return vec2(scale, bias) / float(samples);
}

vec3 faces(vec3 d)
{
    vec3 a = abs(d);
    int face = a.x >= a.y && a.x >= a.z ? (d.x > 0.0 ? 0 : 1) : a.y >= a.z ? (d.y > 0.0 ? 2 : 3) : (d.z > 0.0 ? 4 : 5);
    vec3 dir = FACE_DIR[face];
    // The face camera's axes, as Matrix4x4.CreateLookAt builds them; the views were drawn off-screen (row 0 at the top).
    vec3 zAxis = -dir;
    vec3 xAxis = normalize(cross(FACE_UP[face], zAxis));
    vec3 yAxis = cross(zAxis, xAxis);
    float along = dot(d, dir);
    vec2 ndc = vec2(dot(d, xAxis), dot(d, yAxis)) / max(along, 1e-5);
    vec2 local = clamp(vec2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5) * sourceSize, vec2(0.5), vec2(sourceSize - 0.5));
    vec2 tile = vec2(float(face - (face / 3) * 3), float(face / 3));
    return textureLod(texture0, (tile * sourceSize + local) / vec2(3.0 * sourceSize, 2.0 * sourceSize), 0.0).rgb;
}

void main()
{
    vec2 uv = fragNdc * 0.5 + 0.5;
    if (mode == 2)
    {
        // Texel i of 64 is n.v (or roughness) i / 63, so a lookup at uv * 63/64 + 0.5/64 lands on texel centres.
        vec2 t = clamp((uv * 64.0 - 0.5) / 63.0, 0.0, 1.0);
        finalColor = vec4(integrateBrdf(max(t.x, 1e-3), t.y), 0.0, 1.0);
        return;
    }
    vec3 d = yetiOctDecode(uv);
    vec3 color;
    if (mode == 1) color = irradiance(d);
    else if (mode == 3) color = yetiToLinear(faces(d)); // the views are display colours, like the window
    else color = prefilter(d, roughness);
    finalColor = vec4(color, 1.0);
}
