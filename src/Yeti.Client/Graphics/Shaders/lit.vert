#version 330

// Yeti built-in lit shader (vertex). Attribute and matrix names are raylib's defaults, so DrawMesh binds them; the
// instancing attributes, model/normal matrices and the skinning hook come from yeti_vertex.glsl.
#define YETI_MOTION_OUTPUTS 1 // M22 S4 (with YETI_GBUFFER): the motion vector and reflection inputs of lit.frag
#include "yeti_vertex.glsl"
#ifdef YETI_V2
#include "yeti_wind.glsl" // M24 A3: hierarchical wind (the draw's yetiWindResponse; zero for ordinary meshes)
#endif

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;
in vec4 vertexTangent;    // xyz tangent, w the bitangent's sign; (0,0,0,1) when the mesh has none

#ifndef YETI_V2
uniform int lodFade;      // 1 in LOD draws: the instance alpha is a crossfade code (see lit.frag), not a tint
#endif

out vec3 fragPosition;
out vec2 fragTexCoord;
out vec4 fragColor;
out vec3 fragNormal;
out float fragFade;       // the crossfade code, or -1 for none
out vec4 fragTangent;     // world tangent and the bitangent's sign; zero when the mesh has no tangents

void main()
{
    vec3 position = vertexPosition;
    vec3 normal = vertexNormal;
    vec3 tangent = vertexTangent.xyz;
    yetiDeform(position, normal, tangent); // skinning hook
    mat4 model = yetiModelMatrix();
    vec4 world = model * vec4(position, 1.0);
#ifdef YETI_V2
    // M24 A3 (D-078): the wind moves the vertex in the world, from the object's origin; last frame's wind goes into the
    // motion vector below. The clip position then comes from the world position.
    vec3 ywNow = vec3(0.0), ywBefore = vec3(0.0);
    bool ywOn = yetiWindOn();
    if (ywOn)
    {
        ywNow = yetiWindOffset(position, vertexColor, model[3].xyz, yetiWind.w);
        ywBefore = yetiWindGust.w > 0.0 ? yetiWindOffset(position, vertexColor, model[3].xyz, yetiWind.w - yetiWindGust.w) : ywNow;
        world.xyz += ywNow;
    }
#endif
    vec4 tint = yetiInstanceColor();
    fragFade = -1.0;
    if (lodFade != 0)
    {
        fragFade = tint.a;
        tint.a = 1.0;
    }
    fragPosition = world.xyz;
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor * tint;
    fragNormal = normalize(yetiNormalMatrix() * normal);
    vec3 t = mat3(model) * tangent;
    fragTangent = dot(t, t) > 1e-12 ? vec4(normalize(t), vertexTangent.w < 0.0 ? -1.0 : 1.0) : vec4(0.0);
#ifdef YETI_V2
    if (ywOn)
    {
        gl_Position = matProjection * (matView * world);
        gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5; // yetiClipPosition's v2 depth fix-up
    }
    else gl_Position = yetiClipPosition(position, world.xyz);
#else
    gl_Position = yetiClipPosition(position, world.xyz);
#endif
#ifdef YETI_GBUFFER
    vec3 previous = vertexPosition;
    yetiDeformPrevious(previous);
    vec3 ywPrevious = (yetiPrevModelMatrix() * vec4(previous, 1.0)).xyz;
#ifdef YETI_V2
    ywPrevious += ywBefore;
#endif
    yetiWriteMotion(world.xyz, ywPrevious); // M22 S4: last frame's position
#endif
}
