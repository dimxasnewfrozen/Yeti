#version 330

// Yeti built-in lit shader (fragment): Lambert diffuse plus a little Blinn-Phong specular, directional, point and spot
// lights, ambient, emissive, unlit, linear distance fog, cascaded directional shadows and spot/point light shadows, all
// from yeti_lighting.glsl. The engine injects the light limits (MAX_DIRECTIONAL, MAX_POINT, MAX_SPOT,
// MAX_SHADOW_SPOT, MAX_SHADOW_POINT, MAX_CASCADES) after the #version line. Also: alpha cutout (alphaCutoff > 0) and
// the LOD dither crossfade (fragFade >= 0), and the camera-occluder dither (occluderFade > 0, M18 phase B).
#include "yeti_lighting.glsl"

in vec3 fragPosition;
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;
in float fragFade;

uniform sampler2D texture0;
uniform vec4 colDiffuse;
uniform float emissive;
uniform int unlit;
uniform float alphaCutoff;   // > 0: alpha test at this threshold, and the surface is opaque
uniform float occluderFade;  // > 0: drop this fraction of the pixels (an object between the camera and its target)

out vec4 finalColor;

// Dither threshold in [0, 1) for this pixel: interleaved gradient noise (Jimenez 2014), mirrored by LodMath.Dither.
// Unlike a small ordered matrix it has no visible repeating grid, so a screen-door fade close to the camera reads as
// an even veil rather than a coarse checker.
//
// Computed in fixed point (M20): the float form, fract(52.9829189 * fract(dot(p, vec2(0.06711056, 0.00583715)))),
// rounds differently per compiler (fused or separate multiply-adds), which moved pixels between kept and discarded
// from one GPU API to another. Here the inner fraction (at the pixel centre) is 17-bit and the outer 24-bit, all in
// integers, and the result is exact and never 0, so every backend (and the C# mirror) dithers the same pixels.
float yetiDither(vec2 p)
{
    uvec2 c = uvec2(floor(p)) * 2u + 1u;                  // twice the pixel centre
    uint inner = (c.x * 4398u + c.y * 383u) & 131071u;    // fract(dot(centre, (0.06711056, 0.00583715))), 17-bit
    return float(((inner * 13564u) >> 1) & 16777215u) / 16777216.0; // fract(52.9829189 * inner), 24-bit
}

// LOD crossfade code (an RGBA8 alpha): 0..127 keeps the fraction a/127 of the pixels, 128..255 keeps (a-128)/127 of
// the complementary pattern, so a level fading out and the next fading in cover every pixel exactly once.
bool yetiFadeDiscard(float code)
{
    float a = floor(code * 255.0 + 0.5);
    bool mirror = a >= 128.0;
    float keep = (mirror ? a - 128.0 : a) / 127.0;
    float t = yetiDither(gl_FragCoord.xy);
    return (mirror ? 1.0 - t : t) > keep;
}

void main()
{
    if (fragFade >= 0.0 && yetiFadeDiscard(fragFade)) discard;
    // The occluder fade samples the noise transposed and offset, so it doesn't correlate with a LOD crossfade's pattern.
    if (occluderFade > 0.0 && yetiDither(gl_FragCoord.yx + vec2(37.0, 17.0)) > 1.0 - occluderFade) discard;
    vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
    if (alphaCutoff > 0.0)
    {
        if (albedo.a < alphaCutoff) discard;
        albedo.a = 1.0;
    }
    vec3 color = albedo.rgb;

    if (unlit == 0)
    {
        color = yetiLight(albedo.rgb, fragPosition, yetiFacingNormal(fragNormal));
        color = mix(color, albedo.rgb, clamp(emissive, 0.0, 1.0));
    }

    finalColor = vec4(yetiFog(color, fragPosition), albedo.a);
}
