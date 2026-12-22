#version 330
#include "yeti_platform.glsl"

// Yeti SSAO: screen-space ambient occlusion from the scene depth. Positions are rebuilt from depth, the normal from the
// depth's slope (the smaller of the two one-sided differences, so edges don't smear), and a kernel of hemisphere
// samples, turned by a 4x4 noise tile, is tested against the depth. Writes the visibility (1 = open) to red.
// The occlusion fades out (M20) where fog covers the surface (occlusion darkens the surface's own light, not the fog
// in front of it), where one step of the depth buffer is no longer small next to the radius, and where the radius
// spans only a few pixels (far away the depth can't resolve the radius: the test turns into stripes, seams and noise
// that follow the depth's rounding).
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;   // the scene depth
uniform sampler2D noiseTex;   // 4x4 random rotations in xy
uniform vec3 kernel[64];
uniform int sampleCount;
uniform mat4 projection;      // the camera projection as drawn (Y flipped off-screen)
uniform mat4 invProjection;
uniform vec4 viewRect;        // the camera's viewport in the buffer: uv min, uv size
uniform vec2 depthTexel;      // 1 / depth size
uniform vec2 noiseScale;      // output size / 4
uniform float radius;
uniform float bias;
uniform float intensity;
uniform vec3 fog;             // x: 1 when the scene has fog, y: start, z: end (meters from the eye, as yetiFog)
uniform float depthStep;      // one step of the depth buffer (1 / 2^24 for 24-bit depth)
#endif

out vec4 finalColor;

vec3 viewPosAt(vec2 uv, float d)
{
    vec2 ndc = (uv - viewRect.xy) / viewRect.zw * 2.0 - 1.0;
    vec4 p = invProjection * vec4(ndc, d * 2.0 - 1.0, 1.0);
#ifdef YETI_V2
    // w is 1 / distance, 0 on the sky with the infinite far plane (M23b B5c part 3): clamped, the sky is 10,000 km away.
    return p.xyz / max(p.w, 1e-7);
#else
    return p.xyz / p.w;
#endif
}

// The depth texel under uv (M20). At half resolution every occlusion pixel's centre falls exactly on the edge between
// two depth texels, where nearest sampling picks either one depending on the last bit of rounding: banding, and a
// different picture per GPU API. The quarter-texel shift moves the choice away from the edge. Clamped to the texture:
// texelFetch outside it is undefined (the image's first and last columns and rows reach one texel past it).
ivec2 depthTexelAt(vec2 uv)
{
    return clamp(ivec2(floor(uv / depthTexel + 0.25)), ivec2(0), textureSize(texture0, 0) - 1);
}

// The view-space position of the depth texel under uv, rebuilt at that texel's centre.
vec3 viewPosAt(vec2 uv)
{
    ivec2 t = depthTexelAt(uv);
    return viewPosAt((vec2(t) + 0.5) * depthTexel, yetiDepth(texelFetch(texture0, t, 0).r));
}

void main()
{
    vec2 uv = (vec2(depthTexelAt(fragTexCoord)) + 0.5) * depthTexel; // this pixel's depth texel, at its centre
    float depth = yetiDepth(texelFetch(texture0, depthTexelAt(uv), 0).r);
    if (depth >= 1.0)
    {
        finalColor = vec4(1.0); // the sky isn't occluded
        return;
    }
    vec3 p = viewPosAt(uv);
    vec3 pr = viewPosAt(uv + vec2(depthTexel.x, 0.0));
    vec3 pl = viewPosAt(uv - vec2(depthTexel.x, 0.0));
    vec3 pu = viewPosAt(uv + vec2(0.0, depthTexel.y));
    vec3 pd = viewPosAt(uv - vec2(0.0, depthTexel.y));
    // The smaller one-sided difference, or the only one at the image's edge (where the clamped neighbour is this texel).
    ivec2 at = depthTexelAt(uv), last = textureSize(texture0, 0) - 1;
    bool right = at.x == 0 || (at.x < last.x && abs(pr.z - p.z) < abs(p.z - pl.z));
    bool up = at.y == 0 || (at.y < last.y && abs(pu.z - p.z) < abs(p.z - pd.z));
    vec3 dx = right ? pr - p : p - pl;
    vec3 dy = up ? pu - p : p - pd;
    vec3 n = normalize(cross(dx, dy));
    if (dot(n, -p) < 0.0) n = -n; // face the camera

    vec3 r = vec3(texture(noiseTex, uv * noiseScale).xy * 2.0 - 1.0, 0.0);
    vec3 t = normalize(r - n * dot(r, n));
    mat3 tbn = mat3(t, cross(n, t), n);

    float occlusion = 0.0;
    vec2 lo = viewRect.xy, hi = viewRect.xy + viewRect.zw;
    for (int i = 0; i < 64; i++)
    {
        if (i >= sampleCount) break;
        vec3 s = p + tbn * kernel[i] * radius;
        vec4 c = projection * vec4(s, 1.0);
        vec2 suv = yetiNdcToUv(c.xy / c.w) * viewRect.zw + viewRect.xy;
        if (any(lessThan(suv, lo)) || any(greaterThan(suv, hi))) continue;
        float sceneZ = viewPosAt(suv).z;
        float range = smoothstep(0.0, 1.0, radius / max(abs(p.z - sceneZ), 1e-4));
        occlusion += (sceneZ >= s.z + bias ? 1.0 : 0.0) * range;
    }
    float stepZ = abs(viewPosAt(uv, depth + depthStep).z - p.z); // one depth step here, in view-space depth
    // How much of the occlusion can show: none under full fog, none where a depth step is a sizeable part of the radius.
    float visible = fog.x > 0.5 ? clamp((fog.z - length(p)) / max(fog.z - fog.y, 0.0001), 0.0, 1.0) : 1.0;
    visible *= 1.0 - smoothstep(0.02 * radius, 0.1 * radius, stepZ);
    // ...and none where the radius spans too few pixels to resolve (far away it would be the depth's noise).
    float radiusPixels = radius * abs(projection[1][1]) / max(-p.z, 1e-4) * 0.5 / depthTexel.y;
    visible *= smoothstep(1.5, 4.0, radiusPixels);
    float ao = 1.0 - occlusion / float(max(sampleCount, 1)) * intensity * visible;
    finalColor = vec4(vec3(clamp(ao, 0.0, 1.0)), 1.0);
}
