#version 330

// Yeti full-screen pass (vertex), the same interface as raylib's default shader, so post effects only need a fragment
// shader: in vec2 fragTexCoord, in vec4 fragColor, uniform sampler2D texture0, out vec4 finalColor.
in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec4 vertexColor;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform mat4 mvp;
#endif

out vec2 fragTexCoord;
out vec4 fragColor;

void main()
{
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor;
    gl_Position = mvp * vec4(vertexPosition, 1.0);
#ifdef YETI_V2
    // M23 A6d: v1's 0..1 depth fix-up, so the v2 screen passes match their v1 twins.
    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;
#endif
}
