// yeti_gi.glsl (M23b B3a, D-077): the ray-traced global illumination's probe volume (RayTracedGlobalIllumination), on the
// native full tier: what the lit shaders' YETI_RT_GI variant and the probe kernels (rt_gi_trace.comp, rt_gi_blend.comp)
// share. ProbeVolume in C# is the mirror the tests check:
//   - probe (i, j, k) of the volume stands at volume.xyz + (i, j, k) * volume.w; it is world cell cells.xyz + (i, j, k),
//     stored in slot (cell mod counts) (toroidal: the volume scrolls in whole cells);
//   - slot s is tile (linear % tilesPerRow, linear / tilesPerRow) of each atlas, linear = s.x + nx (s.y + ny s.z): 8x8
//     irradiance texels (6x6 octahedral, yetiOctEncode, plus a mirrored 1-texel border), 16x16 visibility texels (14x14:
//     the mean and mean square of the probe's ray distances);
//   - a surface takes the eight probes around it, weighted trilinearly, by how much they face it (backface) and by a
//     Chebyshev test of their distances (visibility), after moving its lookup off the surface (normal and view bias).
// Include it after yeti_brdf.glsl (yetiOctEncode) on a v2 full-tier program (yetiHeapCombined).
#ifndef YETI_GI_GLSL
#define YETI_GI_GLSL

struct YetiGi
{
    vec4 volume;  // xyz the first probe's position (world), w the spacing (m)
    ivec4 counts; // xyz probes per axis, w atlas tiles per row
    ivec4 cells;  // xyz the first probe's world cell, w 1 while the volume is on
    ivec4 atlas;  // x the irradiance atlas's combined slot, y the visibility atlas's (bilinear, clamped)
    vec4 bias;    // x normal bias (m), y view bias (m), z intensity, w the visibility's maximum distance (m)
};

const int YETI_GI_IRRADIANCE_TILE = 8;
const int YETI_GI_VISIBILITY_TILE = 16;

ivec3 yetiGiMod(ivec3 a, ivec3 n)
{
    return ((a % n) + n) % n;
}

// The atlas tile (in tiles) of volume probe `local` (0..counts-1).
ivec2 yetiGiTile(YetiGi g, ivec3 local)
{
    ivec3 slot = yetiGiMod(g.cells.xyz + local, g.counts.xyz);
    int linear = slot.x + g.counts.x * (slot.y + g.counts.y * slot.z);
    return ivec2(linear % g.counts.w, linear / g.counts.w);
}

// A tile's bilinear sample along dir (tile: texels on a side, a 1-texel border).
vec4 yetiGiFetch(uint slot, ivec2 tile, int size, vec3 dir)
{
    vec2 texel = vec2(tile * size) + 1.0 + yetiOctEncode(dir) * float(size - 2);
    vec2 extent = vec2(textureSize(yetiHeapCombined[nonuniformEXT(slot)], 0));
    return textureLod(yetiHeapCombined[nonuniformEXT(slot)], texel / extent, 0.0);
}

// How far inside the volume position is: 1 from a cell inside its outer probes, 0 at them and beyond.
float yetiGiInside(YetiGi g, vec3 position)
{
    vec3 rel = (position - g.volume.xyz) / g.volume.w;
    vec3 edge = min(rel, vec3(g.counts.xyz - 1) - rel);
    return clamp(min(edge.x, min(edge.y, edge.z)), 0.0, 1.0);
}

// The probes' irradiance / pi (linear: the light a white Lambert surface reflects) at position facing n, seen from v
// (towards the viewer); `inside` is how far inside the volume it is (0: none of it, use another ambient).
vec3 yetiGiIrradiance(YetiGi g, vec3 position, vec3 n, vec3 v, out float inside)
{
    inside = g.cells.w != 0 ? yetiGiInside(g, position) : 0.0;
    if (inside <= 0.0) return vec3(0.0);
    float spacing = g.volume.w;
    vec3 biased = position + n * g.bias.x + v * g.bias.y;
    vec3 rel = (biased - g.volume.xyz) / spacing;
    ivec3 base = clamp(ivec3(floor(rel)), ivec3(0), g.counts.xyz - 2);
    vec3 alpha = clamp(rel - vec3(base), 0.0, 1.0);
    vec3 sum = vec3(0.0);
    float total = 0.0;
    for (int i = 0; i < 8; i++)
    {
        ivec3 offset = ivec3(i, i >> 1, i >> 2) & 1;
        ivec3 local = base + offset;
        vec3 probe = g.volume.xyz + vec3(local) * spacing;
        vec3 trilinear = mix(1.0 - alpha, alpha, vec3(offset));
        float weight = 1.0;
        // Backface: a probe behind the surface counts less (smoothly, so a probe in the surface's plane still counts).
        vec3 toProbe = normalize(probe - position);
        float wrap = (dot(toProbe, n) + 1.0) * 0.5;
        weight *= wrap * wrap + 0.2;
        // Visibility: a Chebyshev bound on whether the probe sees the (biased) point, from its distances that way.
        ivec2 tile = yetiGiTile(g, local);
        vec3 fromProbe = biased - probe;
        float d = length(fromProbe);
        vec2 moments = yetiGiFetch(uint(g.atlas.y), tile, YETI_GI_VISIBILITY_TILE, d > 1e-4 ? fromProbe / d : n).xy;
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
        weight *= trilinear.x * trilinear.y * trilinear.z;
        sum += yetiGiFetch(uint(g.atlas.x), tile, YETI_GI_IRRADIANCE_TILE, n).rgb * weight;
        total += weight;
    }
    return total > 0.0 ? sum / total : vec3(0.0);
}
#ifdef YETI_GI_KERNEL
// ---- the probe kernels' shared parameters and helpers (RayTracedFrame.GiParams in C#) ----
layout(buffer_reference, std430, buffer_reference_align = 16) readonly buffer YetiGiParams
{
    mat4 rotation;    // this frame's ray rotation (ProbeVolume.RayRotation)
    vec4 volume;      // YetiGi.volume
    ivec4 counts;     // YetiGi.counts
    ivec4 cells;      // xyz YetiGi.cells, w unused
    ivec4 atlas;      // x, y the atlases' combined slots (sampled); z, w their storage images
    vec4 bias;        // YetiGi.bias
    ivec4 previous;   // xyz last frame's first world cell, w 1: every probe starts again
    uvec4 images;     // x the ray texture, y the IBL atlas's combined slot (0: none), z rays per probe, w 1: the atlases hold last frame's light
    vec4 toSun;       // xyz towards the directional light, w 1: its light at a hit is shadowed by a ray
    vec4 sunColor;    // rgb the directional light (linear; 0: none), w the shadow rays' length (m)
    vec4 ambientUp;   // rgb the ambient from above (linear), w the IBL mode (0 none, 1 the sky's, 2 matched to the ambient)
    vec4 ambientDown; // rgb the ambient from below (linear), w the IBL atlas's rows
    vec4 blend;       // x hysteresis, y the visibility's maximum distance (m), z the rays' length (m), w multi-bounce
    vec4 sky;         // x the IBL's diffuse intensity
};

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

// Ray i of n: a spherical Fibonacci direction (ProbeVolume.SphericalFibonacci), rotated by this frame's rotation.
vec3 yetiGiRay(mat4 rotation, int i, int n)
{
    const float goldenFraction = 0.618034;
    float phi = 2.0 * 3.14159265 * fract(float(i) * goldenFraction);
    float cosTheta = 1.0 - (2.0 * float(i) + 1.0) / float(n);
    float sinTheta = sqrt(clamp(1.0 - cosTheta * cosTheta, 0.0, 1.0));
    return normalize(mat3(rotation) * vec3(cos(phi) * sinTheta, sin(phi) * sinTheta, cosTheta));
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
