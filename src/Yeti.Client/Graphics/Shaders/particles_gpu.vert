#version 450
// GPU particles: one emitter's particles as camera-facing quads, an instance each, read from the particle storage
// (M22 S6). Matches ParticleRenderer.Draw: colour and size over life, sprite-sheet frames, rotation, and the lit and
// fogged colour of ParticleLights (evaluated at the particle's center, half-Lambert, the strongest lights per emitter).
// M22 S5: while the view lights from its light clusters (yetiClustered), a lit particle takes every light of the
// cluster its center is in instead of the emitter's uniform lights.
// M22 S8: a fogged particle takes the camera's volumetric fog at its center while it has one (yeti_fog.glsl).
#ifdef YETI_V2
// M23b B5a: the v2 twin reads its values from its draw record (BatchInterface2.ParticleFamily); the record's `eye` waits
// until after the includes, whose structs and parameters use that name.
#include "yeti_v2_draw.glsl"
#undef eye
#endif
#include "particles_common.glsl"
#include "yeti_clusters.glsl"
#include "yeti_fog.glsl"

#ifdef YETI_V2
#define eye (yetiDraw.eye)
// Vulkan GLSL's names; the arguments start at vertex 0 and instance 0 (particles_prefix.comp), so they count the same.
#define gl_InstanceID gl_InstanceIndex
#define gl_VertexID gl_VertexIndex
// The particle buffers through the heap, at record buffer slots 4-7 (0-2 are the clusters', 3 the fog header's).
layout(set = 0, binding = 3, std430) readonly buffer YetiPParticles { Particle particles[]; } yetiPParticles[];
layout(set = 0, binding = 3, std430) readonly buffer YetiPRanges { uint rangeStart[256]; uint rangeCount[256]; } yetiPRanges[];
layout(set = 0, binding = 3, std430) readonly buffer YetiPEmitters { Emitter emitters[]; } yetiPEmitters[];
layout(set = 0, binding = 3, std430) readonly buffer YetiPDrawList { uint drawList[]; } yetiPDrawList[];
#define particles (yetiPParticles[yetiDraw.yetiBuffers[4]].particles)
#define rangeStart (yetiPRanges[yetiDraw.yetiBuffers[5]].rangeStart)
#define rangeCount (yetiPRanges[yetiDraw.yetiBuffers[5]].rangeCount)
#define emitters (yetiPEmitters[yetiDraw.yetiBuffers[6]].emitters)
#define drawList (yetiPDrawList[yetiDraw.yetiBuffers[7]].drawList)
#else
layout(std430, binding = 0) readonly buffer Particles { Particle particles[]; };
layout(std430, binding = 5) readonly buffer Ranges { uint rangeStart[256]; uint rangeCount[256]; };
layout(std430, binding = 6) readonly buffer Emitters { Emitter emitters[]; };
layout(std430, binding = 10) readonly buffer DrawList { uint drawList[]; };

uniform mat4 mvp;
uniform vec3 cameraRight;
uniform vec3 cameraUp;
uniform vec3 eye;
uniform int emitterSlot;
uniform int lit;
uniform int fogged;
uniform vec3 ambient;
uniform int dirCount;
uniform vec4 dirDirection[4];
uniform vec4 dirColor[4];
uniform int pointCount;
uniform vec4 pointPosRange[8];
uniform vec4 pointColor[8];
uniform int spotCount;
uniform vec4 spotPosRange[8];
uniform vec4 spotDirection[8]; // w: cos(inner half-angle)
uniform vec4 spotColor[8];     // w: cos(outer half-angle)
uniform vec3 fogColor;
uniform vec2 fogRange;         // start, end
uniform vec3 viewForward;      // the camera's forward axis (clustered lighting)
#endif

out vec2 fragTexCoord;
out vec4 fragColor;

float halfLambert(float nDotL)
{
    return clamp(nDotL * 0.5 + 0.5, 0.0, 1.0);
}

float falloff(vec3 lightPosition, float range, vec3 position, vec3 normal, out vec3 toLight)
{
    vec3 d = lightPosition - position;
    float dist = length(d);
    toLight = dist > 1e-5 ? d / dist : normal;
    float x = clamp(dist / max(range, 1e-4), 0.0, 1.0);
    float k = 1.0 - x * x;
    return k * k;
}

void main()
{
    Emitter e = emitters[emitterSlot];
    uint index = drawList[rangeStart[emitterSlot] + uint(gl_InstanceID)];
    Particle p = particles[index];
    float t = p.age / p.life;
    vec4 color = e.tint * evalGradient(e, int(e.counts.x + 0.5), t);
    color.a *= evalCurve(e.alphaTimes, e.alphaValues, int(e.counts.z + 0.5), t);
    float half_ = p.size * evalCurve(e.sizeTimes, e.sizeValues, int(e.counts.y + 0.5), t) * e.counts.w * 0.5;
    if (color.a <= 0.002 || !(half_ > 0.0))
    {
        gl_Position = vec4(0.0, 0.0, 2.0, 1.0); // dropped, as ParticleRenderer skips it: a degenerate quad behind the far plane
        fragTexCoord = vec2(0.0);
        fragColor = vec4(0.0);
        return;
    }

    int columns = max(1, int(e.collision.z + 0.5));
    int rows = max(1, int(e.collision.w + 0.5));
    int frames = columns * rows;
    int start = int((p.meta >> 8) & 0xFFFFu);
    int frame = 0;
    if (frames > 1)
    {
        if (e.collision.y > 0.0) frame = (start + int(p.age * e.collision.y)) % frames;
        else if (e.ranges2.w > 0.5) frame = start;
        else frame = min(int(t * float(frames)), frames - 1);
    }
    float du = 1.0 / float(columns);
    float dv = 1.0 / float(rows);
    vec2 uv0 = vec2(float(frame % columns) * du, float(frame / columns) * dv);

    vec3 center = e.shape.w > 0.5 ? (e.matrix * vec4(p.position, 1.0)).xyz : p.position;
    bool additive = e.misc.z > 0.5;
    vec3 toEye = eye - center;
    float distance = length(toEye);
    if (lit != 0)
    {
        vec3 normal = distance > 1e-5 ? toEye / distance : vec3(0.0, 1.0, 0.0);
        vec3 light = ambient;
        for (int i = 0; i < dirCount; i++)
            light += dirColor[i].rgb * halfLambert(-dot(normal, dirDirection[i].xyz));
        if (yetiClustered != 0)
        {
            uvec2 cell = yetiClusterAt(center, eye, viewForward);
            for (uint k = 0u; k < cell.y; k++)
            {
                YetiLight c = yetiLights[yetiClusterIndices[cell.x + k]];
                vec3 l;
                float f = falloff(c.posRange.xyz, c.posRange.w, center, normal, l);
                if (!(f > 0.0)) continue;
                if (c.colorType.w > 0.5) f *= smoothstep(c.extra.x, c.dirInner.w, -dot(l, c.dirInner.xyz));
                if (f > 0.0) light += c.colorType.rgb * (f * halfLambert(dot(normal, l)));
            }
        }
        else
        {
            for (int i = 0; i < pointCount; i++)
            {
                vec3 l;
                float f = falloff(pointPosRange[i].xyz, pointPosRange[i].w, center, normal, l);
                if (f > 0.0) light += pointColor[i].rgb * (f * halfLambert(dot(normal, l)));
            }
            for (int i = 0; i < spotCount; i++)
            {
                vec3 l;
                float f = falloff(spotPosRange[i].xyz, spotPosRange[i].w, center, normal, l);
                if (!(f > 0.0)) continue;
                float cone = smoothstep(spotColor[i].w, spotDirection[i].w, -dot(l, spotDirection[i].xyz));
                if (cone > 0.0) light += spotColor[i].rgb * (f * cone * halfLambert(dot(normal, l)));
            }
        }
        color.rgb *= light;
    }
#ifdef YETI_FOG_VOLUME
    if (fogged != 0 && yetiFogVolumeActive())
    {
        vec4 fog = yetiFogAt(center);
        color.rgb = additive ? color.rgb * fog.a : yetiToDisplay(yetiToLinear(color.rgb) * fog.a + fog.rgb);
    }
    else
#endif
    if (fogged != 0)
    {
        float visibility = clamp((fogRange.y - distance) / max(fogRange.y - fogRange.x, 1e-4), 0.0, 1.0);
        color.rgb = additive ? color.rgb * visibility : mix(fogColor, color.rgb, visibility);
    }

    // The corners as Batch3D.EmitBillboard winds them: top-left, bottom-left, bottom-right, top-right.
    int corner = gl_VertexID & 3;
    float sx = corner >= 2 ? 1.0 : -1.0;
    float sy = (corner == 0 || corner == 3) ? 1.0 : -1.0;
    float c = cos(p.rotation);
    float s = sin(p.rotation);
    vec3 ax = (cameraRight * c + cameraUp * s) * half_;
    vec3 ay = (cameraUp * c - cameraRight * s) * half_;
    vec3 world = center + ax * sx + ay * sy;
    fragTexCoord = uv0 + vec2(sx > 0.0 ? du : 0.0, sy > 0.0 ? 0.0 : dv);
    fragColor = clamp(color, 0.0, 1.0);
    gl_Position = mvp * vec4(world, 1.0);
#ifdef YETI_V2
    // v1's 0..1 depth fix-up (yetiClipPosition's): the twin draws in v1-convention passes and must test against the depth
    // v1 programs stored there (a dropped particle's z = 2 stays clipped either way).
    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;
#endif
}
