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

// 4x4 ordered dither threshold in (0, 1) for this pixel.
float yetiBayer(vec2 p)
{
    const float m[16] = float[16](0.0, 8.0, 2.0, 10.0, 12.0, 4.0, 14.0, 6.0, 3.0, 11.0, 1.0, 9.0, 15.0, 7.0, 13.0, 5.0);
    ivec2 i = ivec2(mod(p, 4.0));
    return (m[i.x + i.y * 4] + 0.5) / 16.0;
}

// LOD crossfade code (an RGBA8 alpha): 0..127 keeps the fraction a/127 of the pixels, 128..255 keeps (a-128)/127 of
// the complementary pattern, so a level fading out and the next fading in cover every pixel exactly once.
bool yetiFadeDiscard(float code)
{
    float a = floor(code * 255.0 + 0.5);
    bool mirror = a >= 128.0;
    float keep = (mirror ? a - 128.0 : a) / 127.0;
    float t = yetiBayer(gl_FragCoord.xy);
    return (mirror ? 1.0 - t : t) > keep;
}

void main()
{
    if (fragFade >= 0.0 && yetiFadeDiscard(fragFade)) discard;
    if (occluderFade > 0.0 && yetiBayer(gl_FragCoord.xy) > 1.0 - occluderFade) discard;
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
