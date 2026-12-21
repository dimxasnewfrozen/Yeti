#version 330
#include "yeti_brdf.glsl"

// Yeti bloom: 13-tap downsample (Jimenez 2014). With prefilter on (the first pass), keeps only what is brighter than
// the threshold, with a soft knee, and tames single very bright pixels (Karis average). With decode on (M22: the first
// pass of a camera whose post stack works in linear light), the scene's display values are decoded to linear first.
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;
uniform vec2 texelSize;     // of the source
uniform int prefilter;
uniform float threshold;
uniform float knee;         // threshold * soft knee
uniform int decode;
#endif

out vec4 finalColor;

vec3 tap(vec2 offset)
{
    vec3 c = texture(texture0, fragTexCoord + offset * texelSize).rgb;
    return decode != 0 ? yetiToLinear(c) : c;
}

float luma(vec3 c) { return dot(c, vec3(0.2126, 0.7152, 0.0722)); }

vec3 bright(vec3 c)
{
    float b = max(c.r, max(c.g, c.b));
    float soft = clamp(b - threshold + knee, 0.0, 2.0 * knee);
    soft = soft * soft / (4.0 * knee + 0.00001);
    float contribution = max(soft, b - threshold) / max(b, 0.00001);
    return c * contribution;
}

void main()
{
    vec3 a = tap(vec2(-2, -2)), b = tap(vec2(0, -2)), c = tap(vec2(2, -2));
    vec3 d = tap(vec2(-2, 0)),  e = tap(vec2(0, 0)),  f = tap(vec2(2, 0));
    vec3 g = tap(vec2(-2, 2)),  h = tap(vec2(0, 2)),  i = tap(vec2(2, 2));
    vec3 j = tap(vec2(-1, -1)), k = tap(vec2(1, -1));
    vec3 l = tap(vec2(-1, 1)),  m = tap(vec2(1, 1));

    vec3 color;
    if (prefilter != 0)
    {
        // Karis average per block: weights 1/(1+luma) keep fireflies from flickering.
        vec3 g0 = (a + b + d + e) * 0.25, g1 = (b + c + e + f) * 0.25;
        vec3 g2 = (d + e + g + h) * 0.25, g3 = (e + f + h + i) * 0.25;
        vec3 g4 = (j + k + l + m) * 0.25;
        float w0 = 1.0 / (1.0 + luma(g0)), w1 = 1.0 / (1.0 + luma(g1)), w2 = 1.0 / (1.0 + luma(g2));
        float w3 = 1.0 / (1.0 + luma(g3)), w4 = 1.0 / (1.0 + luma(g4));
        color = (g0 * w0 * 0.125 + g1 * w1 * 0.125 + g2 * w2 * 0.125 + g3 * w3 * 0.125 + g4 * w4 * 0.5)
              / (w0 * 0.125 + w1 * 0.125 + w2 * 0.125 + w3 * 0.125 + w4 * 0.5);
        color = bright(color);
    }
    else
    {
        color = e * 0.125 + (a + c + g + i) * 0.03125 + (b + d + f + h) * 0.0625 + (j + k + l + m) * 0.125;
    }
    finalColor = vec4(max(color, vec3(0.0)), 1.0);
}
