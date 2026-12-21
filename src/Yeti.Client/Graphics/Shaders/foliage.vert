#version 330

// Yeti foliage shader (vertex, M22 S7): lit.vert plus wind and interaction for foliage layers (FoliageLayer), on both
// backends. Each instance bends as a whole from its root (the instance origin): the displacement grows with the square
// of the vertex's object-space height over the prototype's bend height, and the vertex sinks a little to keep the
// length. Wind is a travelling wave along the wind direction plus gusts; interactors (FoliageInteractor) push the
// instance away from them within their radius. FoliageWind.Offset is the same math in C#. Compiled a second time with
// SHADOW_PASS defined for the shadow maps (with shadow.frag or shadow_cutout.frag), so shadows sway too.
#ifndef SHADOW_PASS
#define YETI_MOTION_OUTPUTS 1 // M22 S4 (with YETI_GBUFFER): the motion vector and reflection inputs of lit.frag
#endif
#include "yeti_vertex.glsl"

in vec3 vertexPosition;
in vec2 vertexTexCoord;
#ifndef SHADOW_PASS
in vec3 vertexNormal;
in vec4 vertexColor;
in vec4 vertexTangent;    // xyz tangent, w the bitangent's sign; (0,0,0,1) when the mesh has none

#ifndef YETI_V2
uniform int lodFade;      // 1 in LOD draws: the instance alpha is a crossfade code (see lit.frag), not a tint
#endif
#endif

#ifndef YETI_V2 // M23b B5a: the v2 twins read these from their draw record (LitInterface2.Foliage)
uniform vec4 foliageWind;      // xy: the wind direction on XZ (unit), z: strength (m), w: time (s)
uniform vec4 foliageWave;      // x: wave angular frequency (rad/s), y: wave number (rad/m), z: gust strength (m), w: gust angular frequency (rad/s)
uniform vec4 foliageBend;      // x: wind response (1 / stiffness), y: bend height (object space, > 0), z: gust wave number (rad/m), w: largest bend (m)
uniform int foliageInteractorCount;
uniform vec4 foliageInteractors[32];       // xyz position, w radius
uniform vec4 foliageInteractorStrength[8]; // the 32 strengths (m), four per vec4
#if defined(YETI_GBUFFER) && !defined(SHADOW_PASS)
uniform float foliageWindStep;             // M22 S4: seconds since last frame's wind (0: no history, camera motion only)
#endif
#endif

#ifndef SHADOW_PASS
out vec3 fragPosition;
out vec4 fragColor;
out vec3 fragNormal;
out float fragFade;       // the crossfade code, or -1 for none
out vec4 fragTangent;     // world tangent and the bitangent's sign; zero when the mesh has no tangents
#endif
out vec2 fragTexCoord;

// The horizontal displacement (m) of an instance rooted at root at full bend at a time (s); see FoliageWind.Offset.
vec2 foliageOffset(vec3 root, float time)
{
    vec2 direction = foliageWind.xy;
    float along = dot(root.xz, direction);
    float wave = sin(time * foliageWave.x - along * foliageWave.y);
    float gust = max(sin(time * foliageWave.w - along * foliageBend.z), 0.0);
    float amount = foliageWind.z * (0.65 + 0.35 * wave) + foliageWave.z * gust * gust;
    vec2 offset = direction * (amount * foliageBend.x);
    for (int i = 0; i < foliageInteractorCount; i++)
    {
        vec4 interactor = foliageInteractors[i];
        vec2 away = root.xz - interactor.xz;
        float distance = length(away);
        if (!(distance < interactor.w)) continue;
        float f = 1.0 - distance / interactor.w;
        f = f * f * (3.0 - 2.0 * f);
        float strength = foliageInteractorStrength[i >> 2][i & 3];
        vec2 push = distance > 1e-4 ? away / distance : direction;
        offset += push * (strength * f * foliageBend.x);
    }
    float length_ = length(offset);
    if (length_ > foliageBend.w) offset *= foliageBend.w / length_;
    return offset;
}

void main()
{
    vec3 position = vertexPosition;
#ifndef SHADOW_PASS
    vec3 normal = vertexNormal;
    vec3 tangent = vertexTangent.xyz;
    yetiDeform(position, normal, tangent); // skinning hook
#else
    vec3 normal = vec3(0.0, 1.0, 0.0);
    yetiDeform(position, normal);
#endif
    mat4 model = yetiModelMatrix();
    vec4 world = model * vec4(position, 1.0);

    // Wind and interaction: bend the instance from its root, more towards its top.
    float h = clamp(position.y / foliageBend.y, 0.0, 1.0);
    float bend = h * h;
#if defined(YETI_GBUFFER) && !defined(SHADOW_PASS)
    vec4 before = world; // last frame: the same instance under last frame's wind (the interactors as they are now)
#endif
    if (bend > 0.0)
    {
        vec3 root = model[3].xyz;
        vec2 offset = foliageOffset(root, foliageWind.w) * bend;
        float height = max(world.y - root.y, 0.05);
        world.xz += offset;
        world.y -= min(dot(offset, offset) / (2.0 * height), height * 0.9);
#if defined(YETI_GBUFFER) && !defined(SHADOW_PASS)
        vec2 last = foliageWindStep > 0.0 ? foliageOffset(root, foliageWind.w - foliageWindStep) * bend : offset;
        before.xz += last;
        before.y -= min(dot(last, last) / (2.0 * height), height * 0.9);
#endif
    }
#if defined(YETI_GBUFFER) && !defined(SHADOW_PASS)
    yetiWriteMotion(world.xyz, before.xyz);
#endif

#ifndef SHADOW_PASS
    vec4 tint = yetiInstanceColor();
    fragFade = -1.0;
    if (lodFade != 0)
    {
        fragFade = tint.a;
        tint.a = 1.0;
    }
    fragPosition = world.xyz;
    fragColor = vertexColor * tint;
    fragNormal = normalize(yetiNormalMatrix() * normal);
    vec3 t = mat3(model) * tangent;
    fragTangent = dot(t, t) > 1e-12 ? vec4(normalize(t), vertexTangent.w < 0.0 ? -1.0 : 1.0) : vec4(0.0);
#endif
    fragTexCoord = vertexTexCoord;
    gl_Position = instancing != 0 ? matProjection * (matView * world) : mvp * vec4(position, 1.0);
#ifdef YETI_V2
    // M23b B5a: v1's 0..1 depth fix-up (yetiClipPosition's), so the twin stores exactly what the v1 program stores.
    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;
#endif
}
