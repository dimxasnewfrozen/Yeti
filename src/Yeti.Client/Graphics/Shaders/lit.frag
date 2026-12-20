#version 330

// Yeti built-in lit shader (fragment): metallic-roughness PBR (GGX) with normal, metalness, roughness, occlusion and
// emission maps and image-based lighting (M22 S2), or Classic (Lambert diffuse plus a little Blinn-Phong specular,
// Lighting.Model); directional, point and spot lights, ambient, emissive, unlit, linear distance fog, cascaded
// directional shadows and spot/point light shadows, all from yeti_lighting.glsl. The engine injects the light limits (MAX_DIRECTIONAL, MAX_POINT, MAX_SPOT,
// MAX_SHADOW_SPOT, MAX_SHADOW_POINT, MAX_CASCADES) after the #version line. Also: alpha cutout (alphaCutoff > 0) and
// the LOD dither crossfade (fragFade >= 0), and the camera-occluder dither (occluderFade > 0, M18 phase B).
#include "yeti_lighting.glsl"

in vec3 fragPosition;
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;
in float fragFade;
in vec4 fragTangent;

uniform sampler2D texture0;
uniform vec4 colDiffuse;
uniform float emissive;
uniform int unlit;
uniform float alphaCutoff;   // > 0: alpha test at this threshold, and the surface is opaque
uniform float occluderFade;  // > 0: drop this fraction of the pixels (an object between the camera and its target)

// PBR inputs (M22 S2). The maps sit on raylib's material map units, as model files bring them.
uniform sampler2D yetiMetalnessMap;   // unit 1: metalness in blue (a glTF metallic-roughness texture)
uniform sampler2D yetiNormalMap;      // unit 2: tangent-space normal, OpenGL convention
uniform sampler2D yetiRoughnessMap;   // unit 3: roughness in green
uniform sampler2D yetiOcclusionMap;   // unit 4: occlusion in red
uniform sampler2D yetiEmissionMap;    // unit 5: emitted colour
uniform vec4 yetiPbr;                 // metallic, roughness, normal scale, occlusion strength
uniform vec4 yetiEmission;            // rgb: emitted colour (linear, times intensity)
uniform int yetiPbrMaps;              // bit 1 metalness, 2 normal, 3 roughness, 4 occlusion, 5 emission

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

// The shading normal: the interpolated normal facing the viewer, bent by the normal map when there is one (the mesh's
// tangents, or a tangent frame from the screen-space derivatives of the position and UVs when it has none).
vec3 yetiSurfaceNormal()
{
    vec3 n = yetiFacingNormal(fragNormal);
    if ((yetiPbrMaps & 4) == 0) return n;
    vec3 m = texture(yetiNormalMap, fragTexCoord).xyz * 2.0 - 1.0;
    m.xy *= yetiPbr.z;
    vec3 t, b;
    if (dot(fragTangent.xyz, fragTangent.xyz) > 0.25)
    {
        t = normalize(fragTangent.xyz - n * dot(n, fragTangent.xyz));
        b = cross(n, t) * fragTangent.w;
    }
    else
    {
        // Schüler's cotangent frame, signed by the screen axes' orientation (off-screen passes flip Y). The bitangent
        // points up the image (against increasing v: UVs start at the image's top-left), as glTF's tangents do.
        vec3 dp1 = dFdx(fragPosition);
        vec3 dp2 = dFdy(fragPosition);
        vec2 duv1 = dFdx(fragTexCoord);
        vec2 duv2 = dFdy(fragTexCoord);
        vec3 dp2perp = cross(dp2, n);
        vec3 dp1perp = cross(n, dp1);
        float s = dot(dp1, dp2perp) < 0.0 ? -1.0 : 1.0;
        t = (dp2perp * duv1.x + dp1perp * duv2.x) * s;
        b = (dp2perp * duv1.y + dp1perp * duv2.y) * -s;
        float scale = inversesqrt(max(max(dot(t, t), dot(b, b)), 1e-20));
        t *= scale;
        b *= scale;
    }
    vec3 bent = t * m.x + b * m.y + n * max(m.z, 1e-3);
    return dot(bent, bent) > 1e-12 ? normalize(bent) : n;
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
        if (yetiLightModel == 0)
        {
            color = yetiLightClassic(albedo.rgb, fragPosition, yetiFacingNormal(fragNormal));
        }
        else
        {
            vec3 n = yetiSurfaceNormal();
            float metallic = yetiPbr.x;
            float roughness = yetiPbr.y;
            if ((yetiPbrMaps & 2) != 0) metallic *= texture(yetiMetalnessMap, fragTexCoord).b;
            if ((yetiPbrMaps & 8) != 0) roughness *= texture(yetiRoughnessMap, fragTexCoord).g;
            float occlusion = (yetiPbrMaps & 16) != 0 ? mix(1.0, texture(yetiOcclusionMap, fragTexCoord).r, yetiPbr.w) : 1.0;
            vec3 linear = yetiShadePbr(albedo.rgb, metallic, roughness, occlusion, fragPosition, n);
            vec3 emission = yetiEmission.rgb;
            if ((yetiPbrMaps & 32) != 0) emission *= yetiToLinear(texture(yetiEmissionMap, fragTexCoord).rgb);
            color = yetiCascadeDebug(yetiToDisplay(linear + emission), fragPosition);
        }
        color = mix(color, albedo.rgb, clamp(emissive, 0.0, 1.0));
    }

    finalColor = vec4(yetiFog(color, fragPosition), albedo.a);
}
