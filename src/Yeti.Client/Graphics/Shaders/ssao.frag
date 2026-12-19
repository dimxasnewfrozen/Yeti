#version 330
#include "yeti_platform.glsl"

// Yeti SSAO: screen-space ambient occlusion from the scene depth. Positions are rebuilt from depth, the normal from the
// depth's slope (the smaller of the two one-sided differences, so edges don't smear), and a kernel of hemisphere
// samples, turned by a 4x4 noise tile, is tested against the depth. Writes the visibility (1 = open) to red.
in vec2 fragTexCoord;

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

out vec4 finalColor;

vec3 viewPosAt(vec2 uv)
{
    float d = texture(texture0, uv).r;
    vec2 ndc = (uv - viewRect.xy) / viewRect.zw * 2.0 - 1.0;
    vec4 p = invProjection * vec4(ndc, d * 2.0 - 1.0, 1.0);
    return p.xyz / p.w;
}

void main()
{
    vec2 uv = fragTexCoord;
    float depth = texture(texture0, uv).r;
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
    vec3 dx = abs(pr.z - p.z) < abs(p.z - pl.z) ? pr - p : p - pl;
    vec3 dy = abs(pu.z - p.z) < abs(p.z - pd.z) ? pu - p : p - pd;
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
    float ao = 1.0 - occlusion / float(max(sampleCount, 1)) * intensity;
    finalColor = vec4(vec3(clamp(ao, 0.0, 1.0)), 1.0);
}
