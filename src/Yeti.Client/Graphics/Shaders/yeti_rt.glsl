// yeti_rt.glsl (M23b B2, D-077): what the ray-traced effects share, on the native full tier with ray queries
// (#define YETI_RAY_QUERY 1). The ray-tracing scene's per-instance records (RayTracingRecord in C#: the geometry's buffer
// addresses and the material's base colour), attribute fetches at a hit, the alpha test of a candidate hit, the shadow
// (any-hit) query, and the sampling helpers: discs, cones and cosine-weighted hemispheres from two 0..1 numbers.
#ifndef YETI_RT_GLSL
#define YETI_RT_GLSL

struct YetiRtRecord
{
    uvec2 positions;
    uvec2 normals;
    uvec2 texcoords;
    uvec2 indices;
    uint flags;
    uint baseColorTexture;
    uint baseColor;
    float cutoff; // the alpha cutoff (not "alphaCutoff": the lit draw record's macro)
    uint vertexCount;
    uint kind;
    uint emission0; // the emitted colour (linear), half floats: red and green (M23b B3b; RayTracingRecord.Emission)
    uint emission1; // blue in the low half
};

layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer YetiRtRecords { YetiRtRecord records[]; };
layout(buffer_reference, std430, buffer_reference_align = 4) readonly buffer YetiRtWords { uint words[]; };
layout(buffer_reference, scalar, buffer_reference_align = 4) readonly buffer YetiRtFloats { float values[]; };

const uint YETI_RT_INDICES16 = 1u;
const uint YETI_RT_INDICES32 = 2u;

// The instance mask bits (RayTracingMask in C#).
const uint YETI_RT_OPAQUE = 1u;
const uint YETI_RT_ALPHA_TESTED = 2u;
const uint YETI_RT_TRANSPARENT = 4u;
const uint YETI_RT_TERRAIN = 8u;
const uint YETI_RT_CASTS_SHADOWS = 16u;
const uint YETI_RT_SHADOW_RAYS = YETI_RT_CASTS_SHADOWS;
const uint YETI_RT_SURFACE_RAYS = YETI_RT_OPAQUE | YETI_RT_ALPHA_TESTED | YETI_RT_TERRAIN;

// Occlusion rays pass through the back faces of one-sided surfaces (two-sided instances disable the culling). The drawn
// surface can lie just under the traced one (wood swaying in the wind against its rest pose, a coarser level of detail):
// from there every ray would hit the traced surface's inside, a black patch. A solid's outside always shows front faces.
const uint YETI_RT_OCCLUSION_FLAGS = gl_RayFlagsCullBackFacingTrianglesEXT;

const float YETI_RT_PI = 3.14159265;

YetiRtRecord yetiRtRecord(uvec2 records, uint index)
{
    return YetiRtRecords(records).records[index];
}

// The vertex of corner k of the hit's triangles (16-bit indices are read two per word: index buffers are padded to whole words).
uint yetiRtIndex(YetiRtRecord r, uint k)
{
    if ((r.flags & YETI_RT_INDICES32) != 0u) return YetiRtWords(r.indices).words[k];
    if ((r.flags & YETI_RT_INDICES16) != 0u)
    {
        uint word = YetiRtWords(r.indices).words[k >> 1u];
        return (k & 1u) != 0u ? word >> 16u : word & 0xFFFFu;
    }
    return k;
}

uvec3 yetiRtTriangle(YetiRtRecord r, uint primitive)
{
    return uvec3(yetiRtIndex(r, primitive * 3u), yetiRtIndex(r, primitive * 3u + 1u), yetiRtIndex(r, primitive * 3u + 2u));
}

vec3 yetiRtPosition(YetiRtRecord r, uint v)
{
    YetiRtFloats p = YetiRtFloats(r.positions);
    return vec3(p.values[v * 3u], p.values[v * 3u + 1u], p.values[v * 3u + 2u]);
}

vec3 yetiRtNormal(YetiRtRecord r, uint v)
{
    YetiRtFloats p = YetiRtFloats(r.normals);
    return vec3(p.values[v * 3u], p.values[v * 3u + 1u], p.values[v * 3u + 2u]);
}

vec2 yetiRtTexcoord(YetiRtRecord r, uint v)
{
    YetiRtFloats t = YetiRtFloats(r.texcoords);
    return vec2(t.values[v * 2u], t.values[v * 2u + 1u]);
}

vec3 yetiRtWeights(vec2 barycentrics)
{
    return vec3(1.0 - barycentrics.x - barycentrics.y, barycentrics.x, barycentrics.y);
}

// The base colour's texture coordinates at a hit (0 without texcoords).
vec2 yetiRtUv(YetiRtRecord r, uvec3 tri, vec2 barycentrics)
{
    if (r.texcoords == uvec2(0u)) return vec2(0.0);
    vec3 w = yetiRtWeights(barycentrics);
    return yetiRtTexcoord(r, tri.x) * w.x + yetiRtTexcoord(r, tri.y) * w.y + yetiRtTexcoord(r, tri.z) * w.z;
}

// The base colour (display values, alpha) at a hit: the tint times the texture, sampled at its top level.
vec4 yetiRtBaseColor(YetiRtRecord r, uvec3 tri, vec2 barycentrics)
{
    vec4 tint = vec4(float(r.baseColor & 255u), float((r.baseColor >> 8u) & 255u), float((r.baseColor >> 16u) & 255u), float(r.baseColor >> 24u)) / 255.0;
    if (r.baseColorTexture == 0u || r.texcoords == uvec2(0u)) return tint;
    return textureLod(yetiHeapCombined[nonuniformEXT(r.baseColorTexture)], yetiRtUv(r, tri, barycentrics), 0.0) * tint;
}

// Whether a candidate hit on an alpha-tested surface is solid: the base colour's alpha at the hit against the cutoff.
bool yetiRtSolid(YetiRtRecord r, uint primitive, vec2 barycentrics)
{
    if (r.cutoff <= 0.0 || r.texcoords == uvec2(0u) || r.baseColorTexture == 0u) return true;
    uvec3 tri = yetiRtTriangle(r, primitive);
    float alpha = textureLod(yetiHeapCombined[nonuniformEXT(r.baseColorTexture)], yetiRtUv(r, tri, barycentrics), 0.0).a * (float(r.baseColor >> 24u) / 255.0);
    return alpha >= r.cutoff;
}

// Whether anything solid of `mask` lies along origin + t dir, t in tmin..tmax: the first confirmed hit ends the query
// (alpha-tested candidates go through yetiRtSolid).
bool yetiRtOccluded(uvec2 tlas, uvec2 records, vec3 origin, vec3 dir, float tmin, float tmax, uint mask)
{
    rayQueryEXT query;
    rayQueryInitializeEXT(query, yetiTlas(tlas), gl_RayFlagsTerminateOnFirstHitEXT, mask, origin, tmin, dir, tmax);
    while (rayQueryProceedEXT(query))
    {
        if (rayQueryGetIntersectionTypeEXT(query, false) != gl_RayQueryCandidateIntersectionTriangleEXT) continue;
        YetiRtRecord r = yetiRtRecord(records, uint(rayQueryGetIntersectionInstanceCustomIndexEXT(query, false)));
        if (yetiRtSolid(r, uint(rayQueryGetIntersectionPrimitiveIndexEXT(query, false)), rayQueryGetIntersectionBarycentricsEXT(query, false)))
            rayQueryConfirmIntersectionEXT(query);
    }
    return rayQueryGetIntersectionTypeEXT(query, true) != gl_RayQueryCommittedIntersectionNoneEXT;
}

// An orthonormal basis around n (Duff et al. 2017).
void yetiRtBasis(vec3 n, out vec3 t, out vec3 b)
{
    float s = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (s + n.z);
    float c = n.x * n.y * a;
    t = vec3(1.0 + s * n.x * n.x * a, s * c, -s * n.x);
    b = vec3(c, s + n.y * n.y * a, -n.y);
}

// A point of the unit disc, area-uniform, from u in 0..1² (Shirley and Chiu's concentric mapping).
vec2 yetiRtDisc(vec2 u)
{
    vec2 o = u * 2.0 - 1.0;
    if (o.x == 0.0 && o.y == 0.0) return vec2(0.0);
    float r, phi;
    if (abs(o.x) > abs(o.y))
    {
        r = o.x;
        phi = (YETI_RT_PI / 4.0) * (o.y / o.x);
    }
    else
    {
        r = o.y;
        phi = (YETI_RT_PI / 2.0) - (YETI_RT_PI / 4.0) * (o.x / o.y);
    }
    return r * vec2(cos(phi), sin(phi));
}

// A direction in the cone around `axis` whose half-angle has tangent tanHalf, uniform over the disc it subtends.
vec3 yetiRtCone(vec3 axis, float tanHalf, vec2 u)
{
    if (tanHalf <= 0.0) return axis;
    vec3 t, b;
    yetiRtBasis(axis, t, b);
    vec2 d = yetiRtDisc(u) * tanHalf;
    return normalize(axis + t * d.x + b * d.y);
}

// A cosine-weighted direction of the hemisphere around n.
vec3 yetiRtCosine(vec3 n, vec2 u)
{
    vec3 t, b;
    yetiRtBasis(n, t, b);
    vec2 d = yetiRtDisc(u);
    return normalize(t * d.x + b * d.y + n * sqrt(max(0.0, 1.0 - dot(d, d))));
}

// A GGX visible-normal sample (Heitz 2018, by Dupuy and Benyoub's spherical caps) of roughness alpha, viewed from v
// (towards the eye) around n: the microfacet normal to reflect v about.
vec3 yetiRtGgxNormal(vec3 n, vec3 v, float alpha, vec2 u)
{
    vec3 t, b;
    yetiRtBasis(n, t, b);
    vec3 vl = vec3(dot(v, t), dot(v, b), dot(v, n));
    vec3 vh = normalize(vec3(alpha * vl.x, alpha * vl.y, vl.z));
    float phi = 2.0 * YETI_RT_PI * u.x;
    float z = (1.0 - u.y) * (1.0 + vh.z) - vh.z;
    float sinTheta = sqrt(clamp(1.0 - z * z, 0.0, 1.0));
    vec3 c = vec3(sinTheta * cos(phi), sinTheta * sin(phi), z);
    vec3 h = c + vh;
    vec3 m = normalize(vec3(alpha * h.x, alpha * h.y, max(h.z, 1e-6)));
    return normalize(t * m.x + b * m.y + n * m.z);
}

// A 0..1² number for ray k of a pixel: its blue-noise texel's channels (xy or zw) stepped by the R2 sequence, from the
// frame's offset (BlueNoise.Sample in C# for k = 0).
vec2 yetiRtNoise(vec4 texel, bool second, vec2 frameOffset, int k)
{
    vec2 base = second ? texel.zw : texel.xy;
    return fract(base + frameOffset + float(k) * vec2(0.7548776662, 0.5698402910));
}
#endif
