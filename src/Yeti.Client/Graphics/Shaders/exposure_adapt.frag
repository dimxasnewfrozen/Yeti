#version 330

// Yeti auto-exposure, fragment adaptation (M22 S3): the metered mean EV (the reduction's red / green), clamped to the
// exposure's range, moves the camera's adapted EV (the previous state, 1x1) exponentially: ExposureMath.Adapt.
// Writes the new adapted EV100 in red.
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;   // the metered mean, 1x1
uniform sampler2D previous;   // the camera's adapted EV last frame, 1x1
uniform vec2 evRange;         // the exposure's EV range (min, max)
uniform vec3 speed;           // x: up, y: down (per second), z: the frame's seconds
uniform int snap;             // 1: no history (the camera's first metered frame): take the target
#endif

out vec4 finalColor;

void main()
{
    vec2 m = texelFetch(texture0, ivec2(0), 0).rg;
    float last = texelFetch(previous, ivec2(0), 0).r;
    float target = m.g > 0.0 ? clamp(m.r / m.g, evRange.x, evRange.y) : (snap != 0 ? 0.0 : last);
    float ev = target;
    if (snap == 0)
    {
        float rate = target > last ? speed.x : speed.y;
        ev = rate > 0.0 && speed.z > 0.0 ? last + (target - last) * (1.0 - exp(-speed.z * rate)) : last;
    }
    finalColor = vec4(ev, 0.0, 0.0, 1.0);
}
