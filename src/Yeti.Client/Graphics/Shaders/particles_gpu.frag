#version 450
// GPU particles: the particle's texture (or built-in look) times its colour, as the CPU path's batch draws it.
in vec2 fragTexCoord;
in vec4 fragColor;
out vec4 finalColor;
#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23b B5a: texture0 is the record's combined heap slot
#else
uniform sampler2D texture0;
#endif

void main()
{
    finalColor = texture(texture0, fragTexCoord) * fragColor;
}
