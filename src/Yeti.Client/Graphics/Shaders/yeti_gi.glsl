// yeti_gi.glsl (M23b B3a, B3b; D-077): the ray-traced global illumination's probe volume (RayTracedGlobalIllumination),
// on the native full tier: what the lit shaders' YETI_RT_GI variant and the probe kernels (rt_gi_trace.comp,
// rt_gi_blend.comp) share. ProbeVolume in C# is the mirror the tests check:
//   - probe (i, j, k) of the volume has its grid point at volume.xyz + (i, j, k) * volume.w; it is world cell
//     cells.xyz + (i, j, k), stored in slot (cell mod counts) (toroidal: the volume scrolls in whole cells);
//   - slot s is tile (linear % tilesPerRow, linear / tilesPerRow) of each atlas, linear = s.x + nx (s.y + ny s.z): 8x8
//     irradiance texels (6x6 octahedral, yetiOctEncode, plus a mirrored 1-texel border), 16x16 visibility texels (14x14:
//     the mean and mean square of the probe's ray distances), and one texel of the probe data (B3b: xyz the probe's
//     offset from its grid point in meters, relocation; w its state, classification: 1 on, 0.5 on and starting
//     again, 0.25 waking up, 0 off: rt_gi_probes.comp);
//   - a surface takes the eight probes around it that are on, weighted trilinearly, by how much they face it (backface)
//     and by a Chebyshev test of their distances (visibility), after moving its lookup off the surface (normal and view
//     bias).
// The atlases' slots are dynamically uniform (view constants, the kernels' parameters), so no nonuniformEXT.
// Include it after yeti_brdf.glsl (yetiOctEncode) on a v2 full-tier program (yetiHeapCombined).
#ifndef YETI_GI_GLSL
#define YETI_GI_GLSL

struct YetiGi
{
    vec4 volume;  // xyz the first probe's grid point (world), w the spacing (m)
    ivec4 counts; // xyz probes per axis, w atlas tiles per row
    ivec4 cells;  // xyz the first probe's world cell, w 1 while the volume is on
    ivec4 atlas;  // combined slots: x the irradiance atlas, y the visibility atlas (bilinear, clamped), z the probe data;
                  // w the lit shaders' specular occlusion (a float's bits; M23b B7a), 0 in the kernels
    vec4 bias;    // x normal bias (m), y view bias (m), z intensity, w the visibility's maximum distance (m)
};

const int YETI_GI_IRRADIANCE_TILE = 8;
const int YETI_GI_VISIBILITY_TILE = 16;

ivec3 yetiGiMod(ivec3 a, ivec3 n)
{
    return ((a % n) + n) % n;
}

// The atlas tile (in tiles; also the probe data's texel) of volume probe `local` (0..counts-1).
ivec2 yetiGiTile(YetiGi g, ivec3 local)
{
    ivec3 slot = yetiGiMod(g.cells.xyz + local, g.counts.xyz);
    int linear = slot.x + g.counts.x * (slot.y + g.counts.y * slot.z);
    return ivec2(linear % g.counts.w, linear / g.counts.w);
}

// An atlas's size in texels (ProbeVolume.AtlasSize), from the counts: no texture size query per fetch.
vec2 yetiGiExtent(YetiGi g, int size)
{
    int probes = g.counts.x * g.counts.y * g.counts.z;
    return vec2(g.counts.w, (probes + g.counts.w - 1) / g.counts.w) * float(size);
}

// A tile's bilinear sample along dir (tile: texels on a side, a 1-texel border; extent: the atlas's size).
vec4 yetiGiFetch(uint slot, ivec2 tile, int size, vec2 extent, vec3 dir)
{
    vec2 texel = vec2(tile * size) + 1.0 + yetiOctEncode(dir) * float(size - 2);
    return textureLod(yetiHeapCombined[slot], texel / extent, 0.0);
}

// A probe's data (its offset from its grid point, its state).
vec4 yetiGiProbeData(YetiGi g, ivec2 tile)
{
    return texelFetch(yetiHeapCombined[uint(g.atlas.z)], tile, 0);
}

// How far inside the volume position is: 1 from a cell inside its outer probes, 0 at them and beyond.
float yetiGiInside(YetiGi g, vec3 position)
{
    vec3 rel = (position - g.volume.xyz) / g.volume.w;
    vec3 edge = min(rel, vec3(g.counts.xyz - 1) - rel);
    return clamp(min(edge.x, min(edge.y, edge.z)), 0.0, 1.0);
}

// The probes' irradiance / pi (linear: the light a white Lambert surface reflects) at position facing n, seen from v
// (towards the viewer); `inside` is how far inside the volume it is (0: none of it, or no probe around is on: use
// another ambient).
vec3 yetiGiIrradiance(YetiGi g, vec3 position, vec3 n, vec3 v, out float inside)
{
    inside = g.cells.w != 0 ? yetiGiInside(g, position) : 0.0;
    if (inside <= 0.0) return vec3(0.0);
    float spacing = g.volume.w;
    vec3 biased = position + n * g.bias.x + v * g.bias.y;
    vec3 rel = (biased - g.volume.xyz) / spacing;
    ivec3 base = clamp(ivec3(floor(rel)), ivec3(0), g.counts.xyz - 2);
    vec3 alpha = clamp(rel - vec3(base), 0.0, 1.0);
    vec2 irradianceExtent = yetiGiExtent(g, YETI_GI_IRRADIANCE_TILE), visibilityExtent = yetiGiExtent(g, YETI_GI_VISIBILITY_TILE);
    vec3 sum = vec3(0.0);
    float total = 0.0;
    for (int i = 0; i < 8; i++)
    {
        ivec3 offset = ivec3(i, i >> 1, i >> 2) & 1;
        ivec3 local = base + offset;
        ivec2 tile = yetiGiTile(g, local);
        vec4 data = yetiGiProbeData(g, tile);
        if (data.w < 0.4) continue; // off (classification), or waking up: no light of its own yet
        vec3 probe = g.volume.xyz + vec3(local) * spacing + data.xyz; // relocated
        vec3 trilinear = mix(1.0 - alpha, alpha, vec3(offset));
        float weight = 1.0;
        // Backface: a probe behind the surface counts less (smoothly, so a probe in the surface's plane still counts).
        vec3 toProbe = normalize(probe - position);
        float wrap = (dot(toProbe, n) + 1.0) * 0.5;
        weight *= wrap * wrap + 0.2;
        // Visibility: a Chebyshev bound on whether the probe sees the (biased) point, from its distances that way.
        vec3 fromProbe = biased - probe;
        float d = length(fromProbe);
        vec2 moments = yetiGiFetch(uint(g.atlas.y), tile, YETI_GI_VISIBILITY_TILE, visibilityExtent, d > 1e-4 ? fromProbe / d : n).xy;
        if (d > moments.x)
        {
            float variance = abs(moments.y - moments.x * moments.x);
            float excess = d - moments.x;
            float chebyshev = variance / (variance + excess * excess);
            weight *= max(chebyshev * chebyshev * chebyshev, 0.0);
        }
        weight = max(weight, 1e-6);
        // Crush tiny weights further: light from a probe that barely sees the point leaks.
        const float crush = 0.2;
        if (weight < crush) weight *= weight * weight / (crush * crush);
        // A floor on the trilinear weight (DDGI's), so a probe that is on never drops out abruptly when its neighbours are off.
        weight *= trilinear.x * trilinear.y * trilinear.z + 0.001;
        sum += yetiGiFetch(uint(g.atlas.x), tile, YETI_GI_IRRADIANCE_TILE, irradianceExtent, n).rgb * weight;
        total += weight;
    }
    if (total <= 0.0) inside = 0.0;
    return total > 0.0 ? sum / total : vec3(0.0);
}
#ifdef YETI_GI_KERNEL
// ---- the probe kernels' shared parameters and helpers (RayTracedFrame.GiParams in C#) ----
layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer YetiGiParams
{
    mat4 rotation;    // this frame's rotation of the blended rays (ProbeVolume.RayRotation)
    vec4 volume;      // YetiGi.volume
    ivec4 counts;     // YetiGi.counts
    ivec4 cells;      // xyz YetiGi.cells, w this frame's subset (frame mod the update period)
    ivec4 atlas;      // YetiGi.atlas (combined slots, sampled: last frame's)
    vec4 bias;        // YetiGi.bias
    ivec4 previous;   // xyz last frame's first world cell, w 1: every probe starts again
    uvec4 images;     // x the ray texture, y the IBL atlas's combined slot (0: none), z rays per probe, w 1: the atlases hold last frame's light
    ivec4 storage;    // storage images: x the irradiance atlas, y the visibility atlas, z the probe data; w the update period
    ivec4 probes;     // x fixed rays per probe, y flags (1 relocation, 2 classification, 4 emission), z the probe data's
                      // texture (texel fetches of this frame's states), w 1: compact (only this frame's subset is dispatched)
    vec4 relocation;  // x the most a probe moves (m), y the clearance (m), z the back-face share that means inside
    vec4 toSun;       // xyz towards the directional light, w 1: its light at a hit is shadowed by a ray
    vec4 sunColor;    // rgb the directional light (linear; 0: none), w the shadow rays' length (m)
    vec4 ambientUp;   // rgb the ambient from above (linear), w the IBL mode (0 none, 1 the sky's, 2 matched to the ambient)
    vec4 ambientDown; // rgb the ambient from below (linear), w the IBL atlas's rows
    vec4 blend;       // x hysteresis, y the visibility's maximum distance (m), z the rays' length (m), w multi-bounce
    vec4 sky;         // x the IBL's diffuse intensity
};

const int YETI_GI_RELOCATION = 1;
const int YETI_GI_CLASSIFICATION = 2;
const int YETI_GI_EMISSION = 4;

// The volume as the kernels sample it (at ray hits): on only while the atlases hold last frame's light.
YetiGi yetiGiOf(YetiGiParams p)
{
    return YetiGi(p.volume, p.counts, ivec4(p.cells.xyz, int(p.images.w)), p.atlas, p.bias);
}

// Slot `linear`'s coordinates (linear = x + nx (y + ny z)).
ivec3 yetiGiSlot(int linear, ivec3 counts)
{
    return ivec3(linear % counts.x, (linear / counts.x) % counts.y, linear / (counts.x * counts.y));
}

// The world cell slot holds while the volume starts at cell origin.
ivec3 yetiGiCellOf(ivec3 slot, ivec3 origin, ivec3 counts)
{
    return origin + yetiGiMod(slot - origin, counts);
}

// Whether a slot's probe starts again this frame: every probe on a reset, or the slot now holds another world cell.
bool yetiGiReset(YetiGiParams p, ivec3 slot)
{
    return p.previous.w != 0 || any(notEqual(yetiGiCellOf(slot, p.previous.xyz, p.counts.xyz), yetiGiCellOf(slot, p.cells.xyz, p.counts.xyz)));
}

// The slot of dispatched probe i: itself, or (compact: the volume didn't move, so no probe starts again) the i-th of
// this frame's subset.
int yetiGiLinear(YetiGiParams p, int i)
{
    return p.probes.w != 0 ? i * p.storage.w + p.cells.w : i;
}

// Whether slot `linear` traces and blends this frame (ProbeVolume.InSubset): its turn in the update period, or a reset.
bool yetiGiUpdates(YetiGiParams p, int linear, bool reset)
{
    return reset || p.storage.w <= 1 || linear % p.storage.w == p.cells.w;
}

// Point i of n spherical Fibonacci directions (ProbeVolume.SphericalFibonacci).
vec3 yetiGiFibonacci(int i, int n)
{
    const float goldenFraction = 0.618034;
    float phi = 2.0 * 3.14159265 * fract(float(i) * goldenFraction);
    float cosTheta = 1.0 - (2.0 * float(i) + 1.0) / float(n);
    float sinTheta = sqrt(clamp(1.0 - cosTheta * cosTheta, 0.0, 1.0));
    return vec3(cos(phi) * sinTheta, sin(phi) * sinTheta, cosTheta);
}

// Ray i's direction (ProbeVolume.RayDirection): the fixed rays (relocation, classification) are their own unrotated
// set; the rest, which the probe's light blends, a set rotated by this frame's rotation.
vec3 yetiGiRay(YetiGiParams p, int i)
{
    int rays = int(p.images.z), fixedRays = p.probes.x;
    if (i < fixedRays) return yetiGiFibonacci(i, fixedRays);
    return normalize(mat3(p.rotation) * yetiGiFibonacci(i - fixedRays, rays - fixedRays));
}

// Where ray i of slot `linear`'s probe is stored in the ray texture (16 probes per row).
ivec2 yetiGiRayTexel(int linear, int i, int rays)
{
    return ivec2((linear % 16) * rays + i, linear / 16);
}

// The value texel a tile texel holds (ProbeVolume.BorderSource): itself inside, the octahedral mirror on the border.
ivec2 yetiGiBorderSource(ivec2 t, int size)
{
    int last = size - 1;
    bool left = t.x == 0, right = t.x == last, top = t.y == 0, bottom = t.y == last;
    if ((left || right) && (top || bottom)) return ivec2(left ? last - 1 : 1, top ? last - 1 : 1);
    if (top || bottom) return ivec2(last - t.x, top ? 1 : last - 1);
    if (left || right) return ivec2(left ? 1 : last - 1, last - t.y);
    return t;
}
#endif
#endif
