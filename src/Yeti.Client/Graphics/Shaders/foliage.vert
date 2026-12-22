#version 330

// Yeti foliage shader (vertex, M22 S7): lit.vert plus wind and interaction for foliage layers (FoliageLayer), on both
// backends. Each instance bends as a whole from its root (the instance origin): the displacement grows with the square
// of the vertex's object-space height over the prototype's bend height, and the vertex sinks a little to keep the
// length. Wind is a travelling wave along the wind direction plus gusts; interactors (FoliageInteractor) push the
// instance away from them within their radius. FoliageWind.Offset is the same math in C#. Compiled a second time with
// SHADOW_PASS defined for the shadow maps (with shadow.frag or shadow_cutout.frag), so shadows sway too. M24 A3: the v2
// twins add the world wind's branch bend and leaf flutter (yeti_wind.glsl, FoliagePrototype.Wind).
#ifndef SHADOW_PASS
#define YETI_MOTION_OUTPUTS 1 // M22 S4 (with YETI_GBUFFER): the motion vector and reflection inputs of lit.frag
#endif
#include "yeti_vertex.glsl"
#ifdef YETI_V2
#include "yeti_wind.glsl" // M24 A3: branch bend and leaf flutter (FoliagePrototype.Wind) on top of the bend below
#endif

in vec3 vertexPosition;
in vec2 vertexTexCoord;
#if defined(YETI_V2) && defined(SHADOW_PASS)
in vec4 vertexColor;      // M24 A3: the wind's vertex-colour weights
#endif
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
uniform vec4 foliageBlade;     // M24 A1: x blade width (m, 0 off), y fewest pixels (0 off), z pixels per meter at 1 m (< 0: orthographic, no depth), w root occlusion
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
out float fragOcclusion;  // M24 A1: the plant's own occlusion (lit.frag reads it in the foliage programs, YETI_FOLIAGE)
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
#ifndef SHADOW_PASS
    // M24 A1 (D-078): distance-aware blade width. Where a blade (FoliagePrototype.BladeWidth at the instance's scale) would
    // be thinner on screen than FoliageSettings.MinBladePixels, the instance widens across (object-space X and Z, at most
    // 8 times) and keeps only that fraction of its pixels (the dither crossfade below), so its coverage stays and thin
    // blades stop falling between pixels. Off (y = 0) unless the camera has motion vectors to average the dither.
    float coverage = 1.0;
    if (foliageBlade.x > 0.0 && foliageBlade.y > 0.0 && foliageBlade.z != 0.0)
    {
        float depth = foliageBlade.z > 0.0 ? max(-(matView * vec4(model[3].xyz, 1.0)).z, 1e-3) : 1.0;
        float pixels = foliageBlade.x * length(model[0].xyz) * abs(foliageBlade.z) / depth;
        float widen = clamp(foliageBlade.y / max(pixels, 1e-6), 1.0, 8.0);
        position.xz *= widen;
        coverage = 1.0 / widen;
    }
#endif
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
#ifdef YETI_V2
    // M24 A3 (D-078): the prototype's branch bend and leaf flutter in the world wind (its trunk is the bend above).
    if (yetiWindOn())
    {
        vec3 root = model[3].xyz;
        vec3 ywNow = yetiWindOffset(position, vertexColor, root, yetiWind.w);
        world.xyz += ywNow;
#if defined(YETI_GBUFFER) && !defined(SHADOW_PASS)
        before.xyz += yetiWindGust.w > 0.0 ? yetiWindOffset(position, vertexColor, root, yetiWind.w - yetiWindGust.w) : ywNow;
#endif
    }
#endif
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
    if (coverage < 1.0)
    {
        // Keep the coverage's fraction of the pixels: the crossfade code's kept fraction (lit.frag's yetiFadeDiscard)
        // times the coverage, on the same side of its pattern.
        float code = fragFade < 0.0 ? 127.0 : floor(fragFade * 255.0 + 0.5);
        float side = code >= 128.0 ? 128.0 : 0.0;
        fragFade = (floor((code - side) * coverage + 0.5) + side) / 255.0;
    }
    fragOcclusion = mix(1.0 - clamp(foliageBlade.w, 0.0, 1.0), 1.0, h);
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
