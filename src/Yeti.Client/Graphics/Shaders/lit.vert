#version 330

// Yeti built-in lit shader (vertex). Attribute and matrix names are raylib's defaults, so DrawMesh binds them; the
// instancing attributes, model/normal matrices and the skinning hook come from yeti_vertex.glsl.
#include "yeti_vertex.glsl"

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;

uniform int lodFade;      // 1 in LOD draws: the instance alpha is a crossfade code (see lit.frag), not a tint

out vec3 fragPosition;
out vec2 fragTexCoord;
out vec4 fragColor;
out vec3 fragNormal;
out float fragFade;       // the crossfade code, or -1 for none

void main()
{
    vec3 position = vertexPosition;
    vec3 normal = vertexNormal;
    yetiDeform(position, normal); // skinning hook
    vec4 world = yetiModelMatrix() * vec4(position, 1.0);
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
    gl_Position = yetiClipPosition(position, world.xyz);
}
