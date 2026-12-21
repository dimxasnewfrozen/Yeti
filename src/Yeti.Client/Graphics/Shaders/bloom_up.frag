#version 330

// Yeti bloom: 3x3 tent upsample, added onto the next larger level (additive blending).
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;
uniform vec2 texelSize;     // of the source
uniform float radius;       // tent spread in source texels
#endif

out vec4 finalColor;

vec3 tap(vec2 offset) { return texture(texture0, fragTexCoord + offset * texelSize * radius).rgb; }

void main()
{
    vec3 c = tap(vec2(0, 0)) * 4.0
           + (tap(vec2(-1, 0)) + tap(vec2(1, 0)) + tap(vec2(0, -1)) + tap(vec2(0, 1))) * 2.0
           + tap(vec2(-1, -1)) + tap(vec2(1, -1)) + tap(vec2(-1, 1)) + tap(vec2(1, 1));
    finalColor = vec4(c / 16.0, 1.0);
}
