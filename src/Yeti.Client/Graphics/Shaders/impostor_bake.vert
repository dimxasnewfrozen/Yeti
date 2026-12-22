#version 330

// Yeti impostor baking (vertex): draws a model or mesh in model space into one atlas view.
in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23b B5b: the engine's v2 program reads these from its draw record (LitInterface2.ImpostorBake)
#else
uniform mat4 mvp;
uniform mat4 matNormal;
#endif

out vec2 fragTexCoord;
out vec4 fragColor;
out vec3 fragNormal;

void main()
{
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor;
    fragNormal = mat3(matNormal) * vertexNormal;
    gl_Position = mvp * vec4(vertexPosition, 1.0);
#ifdef YETI_V2
    // M23b B5b: v1's 0..1 depth fix-up, so the bake's depth test keeps the same surfaces as the v1 program's.
    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;
#endif
}
