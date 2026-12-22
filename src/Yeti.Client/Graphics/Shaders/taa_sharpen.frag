#version 330
#include "yeti_brdf.glsl"

// Yeti temporal anti-aliasing, the sharpening (M22 S4, D-076; SDL3): contrast-adaptive sharpening after AMD's CAS on
// the resolved history, which the blend of jittered frames softens a little. M24: the full CAS, whose amount comes from
// the 3x3 neighbourhood's soft minimum and maximum (the cross plus the diagonals), so edges at full contrast get none
// and no halos, while texture detail at low contrast gets the most. CAS works on 0..1 values, so the HDR
// colour goes through a reversible Reinhard (c / (1 + max(c))) first and back after. Then the result is encoded for the
// rest of the post stack (yetiToDisplay when encode is on, as the scene buffer holds it), so the passes after TAA read
// it exactly as they read the scene.
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;   // the resolved history (linear)
uniform vec4 viewRect;        // the viewport in the buffer: uv min, size
uniform vec2 texel;           // 1 / buffer size
uniform float sharpness;      // 0 none .. 1 most
uniform int encode;
#endif

out vec4 finalColor;

vec3 squash(vec3 c)
{
    return c / (1.0 + max(max(c.r, c.g), c.b));
}

vec3 unsquash(vec3 c)
{
    return c / max(1.0 - max(max(c.r, c.g), c.b), 1e-4);
}

vec3 tap(vec2 uv)
{
    vec2 lo = viewRect.xy + 0.5 * texel, hi = viewRect.xy + viewRect.zw - 0.5 * texel;
    return squash(max(textureLod(texture0, clamp(uv, lo, hi), 0.0).rgb, vec3(0.0)));
}

void main()
{
    vec2 uv = fragTexCoord;
    vec3 e = tap(uv);
    vec3 result = e;
    if (sharpness > 0.0)
    {
        vec3 a = tap(uv + vec2(-texel.x, -texel.y));
        vec3 b = tap(uv + vec2(0.0, -texel.y));
        vec3 c = tap(uv + vec2(texel.x, -texel.y));
        vec3 d = tap(uv + vec2(-texel.x, 0.0));
        vec3 f = tap(uv + vec2(texel.x, 0.0));
        vec3 g = tap(uv + vec2(-texel.x, texel.y));
        vec3 h = tap(uv + vec2(0.0, texel.y));
        vec3 i = tap(uv + vec2(texel.x, texel.y));
        // Soft minimum and maximum (0..2): the cross's, plus the cross's and the diagonals' together.
        vec3 crossLo = min(e, min(min(b, d), min(f, h)));
        vec3 crossHi = max(e, max(max(b, d), max(f, h)));
        vec3 lo = crossLo + min(crossLo, min(min(a, c), min(g, i)));
        vec3 hi = crossHi + max(crossHi, max(max(a, c), max(g, i)));
        // The amount per channel: strong where the neighbourhood has headroom, none at full contrast.
        vec3 amount = sqrt(clamp(min(lo, 2.0 - hi) / max(hi, vec3(1e-5)), 0.0, 1.0));
        vec3 w = -amount / mix(8.0, 5.0, clamp(sharpness, 0.0, 1.0));
        result = clamp(((b + d + f + h) * w + e) / (1.0 + 4.0 * w), vec3(0.0), vec3(0.999));
    }
    vec3 c = unsquash(result);
    finalColor = vec4(encode != 0 ? yetiToDisplay(c) : c, 1.0);
}
