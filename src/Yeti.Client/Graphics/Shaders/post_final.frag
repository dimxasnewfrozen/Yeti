#version 330
#include "yeti_platform.glsl" // yetiDepth: the scene depth as standard depth (M23 A6b: reverse-Z on the native backend)
#include "yeti_brdf.glsl"

// Yeti post-processing composite: ambient occlusion, depth of field, bloom (with lens dirt), exposure (manual and
// adapted), tone mapping, color grading and vignette in one pass.
// M22 S3: with decode on (3D cameras with PBR lighting), the scene's display values are decoded to linear HDR light
// first (yetiToLinear: exact for values above 1 too, so nothing the lit shader wrote is lost), exposure and the curve
// work on linear light, and the result is encoded for the display (yetiToDisplay). With decode off (Classic lighting,
// 2D cameras) the curve is applied to display values, as before M22.
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;
uniform sampler2D bloomTex;
uniform sampler2D aoTex;       // the occlusion's visibility in red (M18)
uniform sampler2D exposureTex; // the adapted EV100 in red, 1x1 (M22)
uniform sampler2D dofTex;      // the half-resolution bokeh: rgb colour, a the gathered blur size (M22)
uniform sampler2D depthTex;    // the scene depth, for the depth of field's blend (M22)
uniform sampler2D dirtTex;     // the lens dirt (M22)
uniform int aoEnabled;
uniform int bloomEnabled;
uniform float bloomIntensity;
uniform int bloomMix;          // 1: energy conserving (mix towards the bloom), 0: added
uniform float bloomScale;      // normalises the bloom chain's sum (1 / mip count when energy conserving)
uniform int dirtEnabled;
uniform float dirtIntensity;
uniform float exposure;        // the manual exposure, times 0.18 · 8 · 2^compensation with auto exposure
uniform int autoExposure;
uniform int decode;
uniform int toneMapper;        // 0 none, 1 Reinhard, 2 ACES (Narkowicz), 3 ACES fitted (Hill), 4 AgX
uniform int grading;
uniform float contrast;
uniform float saturation;
uniform float brightness;
uniform vec3 tint;
uniform float vignette;
uniform float vignetteSmoothness;
uniform vec4 viewRect;         // the viewport inside texture0, as uv min (xy) and size (zw)
uniform int dofEnabled;
uniform vec4 dofLens;          // x: focus distance (m; < 0 auto focus), y: focus range, z: aperture · projection y · height / 4, w: max radius (px)
uniform mat4 invProjection;    // for the depth of field's view distance
uniform vec2 depthTexel;
#endif

out vec4 finalColor;

vec3 acesNarkowicz(vec3 x)
{
    // Narkowicz's fit of the ACES filmic curve.
    const float a = 2.51, b = 0.03, c = 2.43, d = 0.59, e = 0.14;
    return clamp((x * (a * x + b)) / (x * (c * x + d) + e), 0.0, 1.0);
}

vec3 acesFitted(vec3 c)
{
    // Stephen Hill's fit of the ACES RRT + sRGB ODT, with the AP1 matrices and the 1/0.6 exposure bias.
    const mat3 inputMat = mat3(0.59719, 0.07600, 0.02840, 0.35458, 0.90834, 0.13383, 0.04823, 0.01566, 0.83777);
    const mat3 outputMat = mat3(1.60475, -0.10208, -0.00327, -0.53108, 1.10813, -0.07276, -0.07367, -0.00605, 1.07602);
    c = inputMat * (c / 0.6);
    vec3 a = c * (c + 0.0245786) - 0.000090537;
    vec3 b = c * (0.983729 * c + 0.4329510) + 0.238081;
    return clamp(outputMat * (a / b), 0.0, 1.0);
}

vec3 agxContrast(vec3 x)
{
    vec3 x2 = x * x;
    vec3 x4 = x2 * x2;
    return 15.5 * x4 * x2 - 40.14 * x4 * x + 31.96 * x4 - 6.868 * x2 * x + 0.4298 * x2 + 0.1191 * x - 0.00232;
}

vec3 agx(vec3 c)
{
    // Troy Sobotka's AgX, the minimal fit: inset, log2 encode, sigmoid, outset, then its 2.2 display decode.
    const mat3 inset = mat3(0.842479062253094, 0.0423282422610123, 0.0423756549057051, 0.0784335999999992, 0.878468636469772,
        0.0784336, 0.0792237451477643, 0.0791661274605434, 0.879142973793104);
    const mat3 outset = mat3(1.19687900512017, -0.0528968517574562, -0.0529716355144438, -0.0980208811401368, 1.15190312990417,
        -0.0980434501171241, -0.0990297440797205, -0.0989611768448433, 1.15107367264116);
    const float minEv = -12.47393, maxEv = 4.026069;
    c = inset * c;
    c = (clamp(log2(max(c, vec3(1e-10))), minEv, maxEv) - minEv) / (maxEv - minEv);
    c = clamp(outset * agxContrast(c), 0.0, 1.0);
    return pow(c, vec3(2.2));
}

vec3 toneMap(vec3 c)
{
    if (toneMapper == 1) return c / (1.0 + c);
    if (toneMapper == 2) return acesNarkowicz(c);
    if (toneMapper == 3) return acesFitted(c);
    if (toneMapper == 4) return agx(c);
    return c;
}

float viewDistance(vec2 uv)
{
    ivec2 t = clamp(ivec2(floor(uv / depthTexel)), ivec2(0), textureSize(depthTex, 0) - 1);
    float d = yetiDepth(texelFetch(depthTex, t, 0).r);
    vec2 ndc = ((vec2(t) + 0.5) * depthTexel - viewRect.xy) / viewRect.zw * 2.0 - 1.0;
    vec4 p = invProjection * vec4(ndc, d * 2.0 - 1.0, 1.0);
#ifdef YETI_V2
    // w is 1 / distance, 0 on the sky with the infinite far plane (M23b B5c part 3): clamped, the sky is 10,000 km away.
    return -p.z / max(p.w, 1e-7);
#else
    return -p.z / p.w;
#endif
}

// The blur radius in pixels at view distance z (PostLensMath.CocPixels), signed: negative in front of the focus.
float coc(float z, float focus)
{
    float d = z - focus;
    d = sign(d) * max(abs(d) - dofLens.y, 0.0);
    float zb = max(focus + d, 1e-3);
    return clamp((1.0 / focus - 1.0 / zb) * dofLens.z, -dofLens.w, dofLens.w);
}

void main()
{
    vec3 color = texture(texture0, fragTexCoord).rgb;
    if (aoEnabled != 0) color *= texture(aoTex, fragTexCoord).r;
    if (decode != 0) color = yetiToLinear(color);
    if (dofEnabled != 0)
    {
        float focus = dofLens.x;
        if (focus < 0.0) focus = viewDistance(viewRect.xy + viewRect.zw * 0.5);
        focus = max(focus, 1e-3);
        vec4 blurred = texture(dofTex, fragTexCoord);
        // The full-resolution blur size (in half-resolution pixels, as the gather) or the near field's spread over it.
        float size = max(abs(coc(viewDistance(fragTexCoord), focus)) * 0.5, blurred.a);
        color = mix(color, blurred.rgb, smoothstep(0.25, 1.0, size));
    }
    if (bloomEnabled != 0)
    {
        vec3 bloom = texture(bloomTex, fragTexCoord).rgb * bloomScale;
        if (dirtEnabled != 0) bloom += bloom * texture(dirtTex, (fragTexCoord - viewRect.xy) / max(viewRect.zw, vec2(0.00001))).rgb * dirtIntensity;
        color = bloomMix != 0 ? mix(color, bloom, clamp(bloomIntensity, 0.0, 1.0)) : color + bloom * bloomIntensity;
    }
    float e = exposure;
    if (autoExposure != 0) e *= exp2(-texelFetch(exposureTex, ivec2(0), 0).r);
    color = toneMap(color * e);
    if (decode != 0) color = yetiToDisplay(color);

    if (grading != 0)
    {
        color *= brightness * tint;
        color = (color - 0.5) * contrast + 0.5;
        float l = dot(color, vec3(0.2126, 0.7152, 0.0722));
        color = mix(vec3(l), color, saturation);
        if (vignette > 0.0)
        {
            vec2 uv = (fragTexCoord - viewRect.xy) / max(viewRect.zw, vec2(0.00001)) - 0.5;
            float r = length(uv) * 1.41421356;
            float edge = 1.0 - vignette;
            color *= 1.0 - smoothstep(edge, edge + max(vignetteSmoothness, 0.001), r) * vignette;
        }
    }
    finalColor = vec4(clamp(color, 0.0, 1.0), 1.0);
}
