#version 330
#include "yeti_platform.glsl" // yetiDepth: the scene depth as standard depth (M23 A6b: reverse-Z on the native backend)

// Yeti GTAO (M22 S3): ground-truth ambient occlusion (Jimenez et al. 2016, after XeGTAO's formulation). For a few
// slice directions around the pixel (turned by the 4x4 noise tile), it searches the depth buffer both ways for the
// highest horizon, clamps the horizons to the hemisphere around the normal projected into the slice, and integrates the
// cosine-weighted visible arc analytically. Positions and the normal are rebuilt from the depth as in ssao.frag, and the
// occlusion fades the same way under fog and where the depth can't resolve the radius. Writes the visibility to red;
// ssao_blur.frag denoises it.
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;   // the scene depth
uniform sampler2D noiseTex;   // 4x4 random rotations in xy
uniform mat4 projection;      // the camera projection as drawn (Y flipped off-screen)
uniform mat4 invProjection;
uniform vec4 viewRect;        // the camera's viewport in the buffer: uv min, uv size
uniform vec2 depthTexel;      // 1 / depth size
uniform vec2 noiseScale;      // output size / 4
uniform float radius;         // metres
uniform float intensity;
uniform vec3 fog;             // x: 1 when the scene has fog, y: start, z: end
uniform float depthStep;      // one step of the depth buffer
uniform int slices;           // 1..4
uniform int steps;            // 1..16 per side
uniform float falloffStart;   // fraction of the radius where an occluder's weight starts to fall
uniform float maxScreenRadius; // fraction of the viewport height
#endif

out vec4 finalColor;

const float PI = 3.14159265359;
const float HALF_PI = 1.57079632679;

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

ivec2 depthTexelAt(vec2 uv)
{
    return clamp(ivec2(floor(uv / depthTexel + 0.25)), ivec2(0), textureSize(texture0, 0) - 1);
}

vec3 viewPosAt(vec2 uv)
{
    ivec2 t = depthTexelAt(uv);
    return viewPosAt((vec2(t) + 0.5) * depthTexel, yetiDepth(texelFetch(texture0, t, 0).r));
}

void main()
{
    vec2 uv = (vec2(depthTexelAt(fragTexCoord)) + 0.5) * depthTexel;
    float depth = yetiDepth(texelFetch(texture0, depthTexelAt(uv), 0).r);
    if (depth >= 1.0)
    {
        finalColor = vec4(1.0);
        return;
    }
    vec3 p = viewPosAt(uv);
    vec3 pr = viewPosAt(uv + vec2(depthTexel.x, 0.0));
    vec3 pl = viewPosAt(uv - vec2(depthTexel.x, 0.0));
    vec3 pu = viewPosAt(uv + vec2(0.0, depthTexel.y));
    vec3 pd = viewPosAt(uv - vec2(0.0, depthTexel.y));
    ivec2 at = depthTexelAt(uv), last = textureSize(texture0, 0) - 1;
    bool right = at.x == 0 || (at.x < last.x && abs(pr.z - p.z) < abs(p.z - pl.z));
    bool up = at.y == 0 || (at.y < last.y && abs(pu.z - p.z) < abs(p.z - pd.z));
    vec3 n = normalize(cross(right ? pr - p : p - pl, up ? pu - p : p - pd));
    vec3 v = normalize(-p);
    if (dot(n, v) < 0.0) n = -n; // face the camera

    // The search radius on screen, in depth texels, capped.
    float radiusPixels = radius * abs(projection[1][1]) / max(-p.z, 1e-4) * 0.5 / depthTexel.y;
    float screenRadius = min(radiusPixels, maxScreenRadius * viewRect.w / depthTexel.y);
    vec2 rotation = texture(noiseTex, uv * noiseScale).xy * 2.0 - 1.0;
    float noise = atan(rotation.y, rotation.x) / (2.0 * PI) + 0.5;
    // Interleaved gradient noise jitters the step positions (the blur removes the pattern).
    float jitter = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
    float falloffRange = max(radius * (1.0 - falloffStart), 1e-4);
    vec2 lo = viewRect.xy, hi = viewRect.xy + viewRect.zw;

    float visibility = 0.0;
    int sliceCount = clamp(slices, 1, 4);
    int stepCount = clamp(steps, 1, 16);
    for (int s = 0; s < 4; s++)
    {
        if (s >= sliceCount) break;
        float phi = (float(s) + noise) / float(sliceCount) * PI;
        vec2 dir = vec2(cos(phi), sin(phi));
        // The slice's plane: the screen direction unprojected at this depth (so its sign matches the samples on every
        // backend), made orthogonal to the view vector.
        vec3 lateral = viewPosAt(uv + dir * depthTexel, depth) - p;
        vec3 ortho = lateral - dot(lateral, v) * v;
        float orthoLength = length(ortho);
        if (orthoLength < 1e-8) continue;
        ortho /= orthoLength;
        vec3 axis = normalize(cross(ortho, v));
        vec3 pn = n - axis * dot(n, axis);
        float pnLength = length(pn);
        if (pnLength < 1e-4) continue;
        float cosN = clamp(dot(pn, v) / pnLength, 0.0, 1.0);
        float nAngle = (dot(ortho, pn) < 0.0 ? -1.0 : 1.0) * acos(cosN);
        float low0 = cos(nAngle + HALF_PI), low1 = cos(nAngle - HALF_PI);
        float h0 = low0, h1 = low1; // the horizons' cosines on the +dir and -dir sides

        for (int i = 0; i < 16; i++)
        {
            if (i >= stepCount) break;
            float t = (float(i) + jitter) / float(stepCount);
            float offset = 1.0 + t * t * max(screenRadius - 1.0, 0.0);
            vec2 delta = dir * offset * depthTexel;
            vec2 uv0 = uv + delta, uv1 = uv - delta;
            if (all(greaterThanEqual(uv0, lo)) && all(lessThanEqual(uv0, hi)))
            {
                vec3 d0 = viewPosAt(uv0) - p;
                float l0 = length(d0);
                float c0 = mix(low0, dot(d0, v) / max(l0, 1e-6), clamp((radius - l0) / falloffRange, 0.0, 1.0));
                h0 = max(h0, c0);
            }
            if (all(greaterThanEqual(uv1, lo)) && all(lessThanEqual(uv1, hi)))
            {
                vec3 d1 = viewPosAt(uv1) - p;
                float l1 = length(d1);
                float c1 = mix(low1, dot(d1, v) / max(l1, 1e-6), clamp((radius - l1) / falloffRange, 0.0, 1.0));
                h1 = max(h1, c1);
            }
        }
        float a0 = -acos(clamp(h1, -1.0, 1.0));
        float a1 = acos(clamp(h0, -1.0, 1.0));
        a0 = nAngle + clamp(a0 - nAngle, -HALF_PI, HALF_PI);
        a1 = nAngle + clamp(a1 - nAngle, -HALF_PI, HALF_PI);
        float sinN = sin(nAngle);
        float arc0 = 0.25 * (cosN + 2.0 * a0 * sinN - cos(2.0 * a0 - nAngle));
        float arc1 = 0.25 * (cosN + 2.0 * a1 * sinN - cos(2.0 * a1 - nAngle));
        visibility += pnLength * (arc0 + arc1);
    }
    visibility = clamp(visibility / float(sliceCount), 0.0, 1.0);

    float stepZ = abs(viewPosAt(uv, depth + depthStep).z - p.z);
    float visible = fog.x > 0.5 ? clamp((fog.z - length(p)) / max(fog.z - fog.y, 0.0001), 0.0, 1.0) : 1.0;
    visible *= 1.0 - smoothstep(0.02 * radius, 0.1 * radius, stepZ);
    visible *= smoothstep(1.5, 4.0, radiusPixels);
    float ao = 1.0 - (1.0 - visibility) * intensity * visible;
    finalColor = vec4(vec3(clamp(ao, 0.0, 1.0)), 1.0);
}
