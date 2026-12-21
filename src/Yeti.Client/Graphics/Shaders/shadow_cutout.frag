#version 330

// Yeti shadow-map depth pass for alpha-cutout surfaces (fragment): skips the pixels the lit pass discards, so leaves
// and fences cast their holes. Depth is written by the rasterizer.
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6c: the engine's v2 program reads these from the draw's record
#else
uniform sampler2D texture0;
uniform vec4 colDiffuse;
uniform float alphaCutoff;
#endif

out vec4 finalColor;

void main()
{
    if (texture(texture0, fragTexCoord).a * colDiffuse.a < alphaCutoff) discard;
    finalColor = vec4(1.0);
}
