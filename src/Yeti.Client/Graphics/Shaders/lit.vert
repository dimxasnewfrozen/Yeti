#version 330

// Yeti built-in lit shader (vertex). Attribute and matrix names are raylib's defaults, so DrawMesh binds them; the
// instancing attributes, model/normal matrices and the skinning hook come from yeti_vertex.glsl.
#define YETI_MOTION_OUTPUTS 1 // M22 S4 (with YETI_GBUFFER): the motion vector and reflection inputs of lit.frag
#include "yeti_vertex.glsl"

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
    gl_Position = yetiClipPosition(position, world.xyz);
#ifdef YETI_GBUFFER
    vec3 previous = vertexPosition;
    yetiDeformPrevious(previous);
    yetiWriteMotion(world.xyz, (yetiPrevModelMatrix() * vec4(previous, 1.0)).xyz); // M22 S4: last frame's position
#endif
}
