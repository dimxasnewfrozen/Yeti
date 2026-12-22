#version 330

// Yeti sky (fragment): procedural (gradient, sun disk, a scattering glow), an equirectangular panorama, or six cube
// faces as 2D textures. Output is linear colour; with post-processing it is HDR, so the sun disk can bloom.
// With YETI_SKY_CAPTURE defined (M22 S2, the image-based lighting bake) it draws the whole sphere of directions into an
// octahedral map instead (fragNdc spans the target), in linear light (yetiToLinear of what the camera would show).
#include "yeti_brdf.glsl"
#ifdef YETI_V2
// M23 A6d: the engine's v2 program reads its uniforms (and the camera's fog) from the draw's record.
#include "yeti_v2_draw.glsl"
#endif
#ifndef YETI_SKY_CAPTURE
// M22 S8: the camera's volumetric fog over the sky at the volume's far end (yeti_fog.glsl; empty without 3D storage).
#include "yeti_fog.glsl"
#endif
in vec2 fragNdc;

#ifndef YETI_V2
uniform mat4 invViewProj;    // inverse of the camera's view-projection (as drawn: Y flipped off-screen)
uniform int mode;            // 0 procedural, 1 panorama, 2 cube faces
uniform vec3 zenith;
uniform vec3 horizon;
uniform vec3 ground;
uniform float horizonCurve;
uniform vec3 sunDir;         // towards the sun, normalized
uniform vec3 sunColor;       // linear, times intensity
uniform float sunCos;        // cos of the disk's angular radius; 2 for no disk
uniform float sunGlow;
uniform float rotation;      // radians around +Y (panorama and cube)
uniform vec3 tint;           // tint times exposure
uniform vec4 fog;            // rgb: the scene's fog colour (as the lit shaders mix it), a: 1 when the scene has fog
uniform sampler2D panorama;  // unit 5
uniform sampler2D faces[6];  // units 5..10: +X -X +Y -Y +Z -Z
#endif

#ifdef YETI_V2
// M23 A6d: the v2 program declares what the v1 toolchain injects: zero G-buffer-lite outputs for camera passes with
// motion-vector and surface targets (a blended pipeline leaves them as they are).
layout(location = 0) out vec4 finalColor;
#ifdef YETI_GBUFFER
layout(location = 1) out vec4 yetiGBufferVelocity;
layout(location = 2) out vec4 yetiGBufferSurface;
#endif
#else
out vec4 finalColor;
#endif

const float PI = 3.14159265;

vec3 worldDir()
{
#ifdef YETI_SKY_CAPTURE
    return yetiOctDecode(fragNdc * 0.5 + 0.5);
#endif
    vec4 nearPoint = invViewProj * vec4(fragNdc, -1.0, 1.0);
    vec4 farPoint = invViewProj * vec4(fragNdc, 1.0, 1.0);
#ifdef YETI_V2
    // M23b B5c part 3: the native full tier's far plane is at infinity, where farPoint.w is 0: the direction in
    // homogeneous form (both points scaled by the other's w, which is positive in front of the camera).
    return normalize(farPoint.xyz * nearPoint.w - nearPoint.xyz * farPoint.w);
#else
    return normalize(farPoint.xyz / farPoint.w - nearPoint.xyz / nearPoint.w);
#endif
}

vec3 procedural(vec3 d)
{
    float up = d.y;
    vec3 sky = mix(horizon, zenith, pow(clamp(up, 0.0, 1.0), horizonCurve));
    vec3 below = mix(horizon, ground, pow(clamp(-up * 4.0, 0.0, 1.0), 0.5));
    vec3 color = up >= 0.0 ? sky : below;

    // Scattering, roughly: a Henyey-Greenstein (Mie) lobe around the sun plus a warm band along the horizon under it,
    // both fading as the sun sets below the horizon.
    float mu = dot(d, sunDir);
    float sunUp = clamp(sunDir.y * 4.0 + 0.5, 0.0, 1.0);
    const float g = 0.76;
    float hg = (1.0 - g * g) / pow(max(1.0 + g * g - 2.0 * g * mu, 1e-4), 1.5) / (4.0 * PI);
    float band = pow(max(mu, 0.0), 6.0) * pow(1.0 - clamp(abs(up), 0.0, 1.0), 4.0);
    color += sunColor * sunGlow * (hg * 0.25 + band * 0.5) * sunUp;

    // The disk: soft-edged, bright enough to bloom, hidden by the ground.
    if (sunCos < 1.5)
    {
        float edge = (1.0 - sunCos) * 0.25;
        float disk = smoothstep(sunCos - edge, sunCos + edge, mu) * smoothstep(-0.01, 0.01, up);
        color += sunColor * disk * 12.0;
    }
    return color;
}

vec3 rotateY(vec3 d, float a)
{
    float c = cos(a), s = sin(a);
    return vec3(c * d.x + s * d.z, d.y, -s * d.x + c * d.z);
}

vec3 cubeFace(vec3 d)
{
    vec3 a = abs(d);
    int face;
    float sc, tc, ma;
    if (a.x >= a.y && a.x >= a.z) { ma = a.x; face = d.x > 0.0 ? 0 : 1; sc = d.x > 0.0 ? -d.z : d.z; tc = -d.y; }
    else if (a.y >= a.z) { ma = a.y; face = d.y > 0.0 ? 2 : 3; sc = d.x; tc = d.y > 0.0 ? d.z : -d.z; }
    else { ma = a.z; face = d.z > 0.0 ? 4 : 5; sc = d.z > 0.0 ? d.x : -d.x; tc = -d.y; }
    vec2 uv = vec2(sc, tc) / ma * 0.5 + 0.5;
    // Dynamic indexing of a sampler array isn't allowed in GLSL 330: branch on the face.
#ifdef YETI_V2
    if (face == 0) return textureLod(yetiSkyFace(0), uv, 0.0).rgb;
    if (face == 1) return textureLod(yetiSkyFace(1), uv, 0.0).rgb;
    if (face == 2) return textureLod(yetiSkyFace(2), uv, 0.0).rgb;
    if (face == 3) return textureLod(yetiSkyFace(3), uv, 0.0).rgb;
    if (face == 4) return textureLod(yetiSkyFace(4), uv, 0.0).rgb;
    return textureLod(yetiSkyFace(5), uv, 0.0).rgb;
#else
    if (face == 0) return textureLod(faces[0], uv, 0.0).rgb;
    if (face == 1) return textureLod(faces[1], uv, 0.0).rgb;
    if (face == 2) return textureLod(faces[2], uv, 0.0).rgb;
    if (face == 3) return textureLod(faces[3], uv, 0.0).rgb;
    if (face == 4) return textureLod(faces[4], uv, 0.0).rgb;
    return textureLod(faces[5], uv, 0.0).rgb;
#endif
}

void main()
{
    vec3 d = worldDir();
    vec3 color;
    if (mode == 1)
    {
        vec3 r = rotateY(d, -rotation);
        vec2 uv = vec2(atan(r.x, -r.z) / (2.0 * PI) + 0.5, acos(clamp(r.y, -1.0, 1.0)) / PI);
        color = textureLod(panorama, uv, 0.0).rgb;
    }
    else if (mode == 2)
    {
        color = cubeFace(rotateY(d, -rotation));
    }
    else
    {
        color = procedural(d);
    }
    color *= tint;
    // Below the horizon the sky stands for ground infinitely far away, which fog covers completely: with fog on it is
    // the fog colour, so it meets fogged terrain without a seam (M20: an elevated camera saw the darker ground colour
    // as "bowls" between distant, fogged mountains). Blended over the first degree below the horizon.
    if (fog.a > 0.5) color = mix(color, fog.rgb, smoothstep(0.0, 0.02, -d.y));
#ifdef YETI_SKY_CAPTURE
    color = yetiToLinear(color);
#elif defined(YETI_FOG_VOLUME)
    if (yetiFogVolumeActive()) color = yetiFogVolumeApply(color, yetiFogView.eye.xyz + d * (yetiFogView.forward.w / max(dot(d, yetiFogView.forward.xyz), 1e-3)));
#endif
    finalColor = vec4(color, 1.0);
#ifdef YETI_V2
#ifdef YETI_GBUFFER
    yetiGBufferVelocity = vec4(0.0);
    yetiGBufferSurface = vec4(0.0);
#endif
#endif
}
