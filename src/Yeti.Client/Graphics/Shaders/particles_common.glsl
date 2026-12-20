// particles_common.glsl: GPU particles (M22 S6, D-076): the structs every particle kernel and the draw share, the
// random numbers, the curves and the curl noise. Buffers are declared by each kernel (GpuParticles.cs keeps the slots).
// The layouts match GpuParticles.cs: change both together.

// One particle, 48 bytes (std430). meta: bits 0..7 the emitter slot, 8..23 the sprite-sheet start frame, bit 31 set
// while it is newborn (emitted this frame, not simulated yet).
struct Particle
{
    vec3 position;
    float age;
    vec3 velocity;
    float life;
    float size;
    float rotation;
    float spin;
    uint meta;
};

// One emitter slot's settings, 400 bytes (std430), uploaded every frame.
struct Emitter
{
    mat4 matrix;     // the emitter's world matrix: matrix * p is System.Numerics' Vector3.Transform(p, m)
    vec4 shape;      // x shape (0 point, 1 sphere, 2 box, 3 cone), y radius, z cone half-angle (radians), w space (0 world, 1 local)
    vec4 box;        // xyz box size, w unused
    vec4 direction;  // xyz normalized local direction, w speed min
    vec4 ranges0;    // lifetime min, lifetime max, speed max, size min
    vec4 ranges1;    // size max, rotation min, rotation max (radians), spin min (radians/s)
    vec4 ranges2;    // spin max, drag, sheet frames, random start frame (0/1)
    vec4 gravity;    // xyz gravity, w turbulence strength
    vec4 turbulence; // x frequency, y scroll speed, z collision (0 none, 1 bounce, 2 kill), w bounciness
    vec4 collision;  // x thickness, y frame rate, z sheet columns, w sheet rows
    vec4 tint;       // rgba 0..1
    vec4 colorTimes;
    vec4 color0;
    vec4 color1;
    vec4 color2;
    vec4 color3;
    vec4 sizeTimes;
    vec4 sizeValues;
    vec4 alphaTimes;
    vec4 alphaValues;
    vec4 counts;     // key counts: x color, y size, z alpha; w the local-space size scale
    vec4 misc;       // x sorted (0/1), y clear this frame (0/1), z additive (0/1), w unused
};

const uint NEWBORN = 0x80000000u;
const float PREWARM_STEP = 1.0 / 30.0;

uint pcgHash(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

// A uniform number in [0, 1) from a running state.
float random01(inout uint state)
{
    state = pcgHash(state);
    return float(state >> 8u) * (1.0 / 16777216.0);
}

// ParticleCurve.Evaluate: linear between up to four keys; 1 with no keys.
float evalCurve(vec4 times, vec4 values, int count, float t)
{
    if (count <= 0) return 1.0;
    float pt = times[0];
    float pv = values[0];
    if (count == 1 || t <= pt) return pv;
    for (int i = 1; i < 4; i++)
    {
        if (i >= count) break;
        float nt = times[i];
        float nv = values[i];
        if (t <= nt)
        {
            float span = nt - pt;
            return span > 1e-6 ? pv + (nv - pv) * ((t - pt) / span) : nv;
        }
        pt = nt;
        pv = nv;
    }
    return pv;
}

vec4 gradientKey(Emitter e, int i)
{
    if (i == 0) return e.color0;
    if (i == 1) return e.color1;
    if (i == 2) return e.color2;
    return e.color3;
}

// ColorGradient.Evaluate: linear between up to four keys; white with no keys.
vec4 evalGradient(Emitter e, int count, float t)
{
    if (count <= 0) return vec4(1.0);
    float pt = e.colorTimes[0];
    vec4 pc = e.color0;
    if (count == 1 || t <= pt) return pc;
    for (int i = 1; i < 4; i++)
    {
        if (i >= count) break;
        float nt = e.colorTimes[i];
        vec4 nc = gradientKey(e, i);
        if (t <= nt)
        {
            float span = nt - pt;
            float k = span > 1e-6 ? (t - pt) / span : 1.0;
            return mix(pc, nc, k);
        }
        pt = nt;
        pc = nc;
    }
    return pc;
}

// Gradient noise with its analytic derivatives (value in x, gradient in yzw).
vec3 noiseGradient(ivec3 cell)
{
    uint h = pcgHash(uint(cell.x) * 73856093u ^ uint(cell.y) * 19349663u ^ uint(cell.z) * 83492791u);
    vec3 g = vec3(float(h & 1023u), float((h >> 10) & 1023u), float((h >> 20) & 1023u)) * (2.0 / 1023.0) - 1.0;
    return g;
}

vec4 gradientNoise(vec3 p)
{
    ivec3 i = ivec3(floor(p));
    vec3 f = fract(p);
    vec3 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    vec3 du = 30.0 * f * f * (f * (f - 2.0) + 1.0);
    vec3 ga = noiseGradient(i + ivec3(0, 0, 0));
    vec3 gb = noiseGradient(i + ivec3(1, 0, 0));
    vec3 gc = noiseGradient(i + ivec3(0, 1, 0));
    vec3 gd = noiseGradient(i + ivec3(1, 1, 0));
    vec3 ge = noiseGradient(i + ivec3(0, 0, 1));
    vec3 gf = noiseGradient(i + ivec3(1, 0, 1));
    vec3 gg = noiseGradient(i + ivec3(0, 1, 1));
    vec3 gh = noiseGradient(i + ivec3(1, 1, 1));
    float va = dot(ga, f - vec3(0, 0, 0));
    float vb = dot(gb, f - vec3(1, 0, 0));
    float vc = dot(gc, f - vec3(0, 1, 0));
    float vd = dot(gd, f - vec3(1, 1, 0));
    float ve = dot(ge, f - vec3(0, 0, 1));
    float vf = dot(gf, f - vec3(1, 0, 1));
    float vg = dot(gg, f - vec3(0, 1, 1));
    float vh = dot(gh, f - vec3(1, 1, 1));
    float value = va + u.x * (vb - va) + u.y * (vc - va) + u.z * (ve - va) + u.x * u.y * (va - vb - vc + vd)
        + u.y * u.z * (va - vc - ve + vg) + u.z * u.x * (va - vb - ve + vf) + u.x * u.y * u.z * (-va + vb + vc - vd + ve - vf - vg + vh);
    vec3 grad = ga + u.x * (gb - ga) + u.y * (gc - ga) + u.z * (ge - ga) + u.x * u.y * (ga - gb - gc + gd)
        + u.y * u.z * (ga - gc - ge + gg) + u.z * u.x * (ga - gb - ge + gf) + u.x * u.y * u.z * (-ga + gb + gc - gd + ge - gf - gg + gh)
        + du * (vec3(vb - va, vc - va, ve - va) + u.yzx * vec3(va - vb - vc + vd, va - vc - ve + vg, va - vb - ve + vf)
        + u.zxy * vec3(va - vb - ve + vf, va - vb - vc + vd, va - vc - ve + vg) + u.yzx * u.zxy * (-va + vb + vc - vd + ve - vf - vg + vh));
    return vec4(value, grad);
}

// Curl noise: a divergence-free flow (Bridson) from three offset noise potentials, about -1..1 per axis.
vec3 curlNoise(vec3 p)
{
    vec3 a = gradientNoise(p).yzw;
    vec3 b = gradientNoise(p + vec3(31.416, -47.853, 12.793)).yzw;
    vec3 c = gradientNoise(p + vec3(-23.911, 17.137, 61.523)).yzw;
    return vec3(c.y - b.z, a.z - c.x, b.x - a.y);
}
