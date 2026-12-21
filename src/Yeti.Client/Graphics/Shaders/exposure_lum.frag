#version 330
#include "yeti_brdf.glsl"

// Yeti auto-exposure, fragment meter pass 1 (M22 S3; the GL path, and lower quality tiers): the camera's viewport
// metered into a 64x64 image. Each texel reads four bilinear taps of its part of the scene, in linear light, and writes
// the metering-weighted EV100 (log2(L * 100 / 12.5), clamped to the meter's range) in red and the weight in green, so
// averaging the chain down to one pixel gives the weighted mean EV (red / green). ExposureMath mirrors the arithmetic.
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;   // the scene colour; fragTexCoord spans the camera's viewport
uniform vec4 viewRect;        // the viewport in the scene: uv min, uv size
uniform vec2 cell;            // one output texel, in scene uv
uniform vec2 meterRange;      // the meter's EV range
uniform int metering;         // 0 average, 1 centre weighted
uniform int decode;
#endif

out vec4 finalColor;

float ev(vec2 uv)
{
    vec3 c = texture(texture0, uv).rgb;
    if (decode != 0) c = yetiToLinear(c);
    float l = dot(c, vec3(0.2126, 0.7152, 0.0722));
    return l > 0.0 ? clamp(log2(l * 8.0), meterRange.x, meterRange.y) : meterRange.x;
}

void main()
{
    vec2 q = cell * 0.25;
    float e = 0.25 * (ev(fragTexCoord + vec2(-q.x, -q.y)) + ev(fragTexCoord + vec2(q.x, -q.y))
                    + ev(fragTexCoord + vec2(-q.x, q.y)) + ev(fragTexCoord + vec2(q.x, q.y)));
    float w = 1.0;
    if (metering == 1)
    {
        vec2 uv = (fragTexCoord - viewRect.xy) / max(viewRect.zw, vec2(1e-5));
        float r = clamp(length(uv - 0.5) * 1.41421356, 0.0, 1.0);
        w = max(1.0 - smoothstep(0.0, 1.0, r), 1e-4);
    }
    finalColor = vec4(e * w, w, 0.0, 1.0);
}
