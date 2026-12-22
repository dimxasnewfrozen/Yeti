#version 330

// Yeti projected decal (vertex): the decal's box, drawn with its inner faces so it also works with the camera inside.
in vec3 vertexPosition;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23b B5b: the engine's v2 program reads mvp from its draw record (LitInterface2.Decal)
#else
uniform mat4 mvp;
#endif

void main()
{
    gl_Position = mvp * vec4(vertexPosition, 1.0);
#ifdef YETI_V2
    // M23b B5b: v1's 0..1 depth fix-up (yetiClipPosition's), so the box clips as the v1 program's does.
    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;
#endif
}
