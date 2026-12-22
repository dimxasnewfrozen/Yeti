#version 330
#include "yeti_platform.glsl" // yetiDepth: the scene depth as standard depth (M23 A6b: reverse-Z on the native backend)

// Yeti SSAO blur: a 9-tap Gaussian along one axis whose weights fall off with the depth difference (bilateral), so the
// occlusion doesn't bleed across silhouettes. Run twice, horizontally then vertically.
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;   // the occlusion
uniform sampler2D depthTex;   // the scene depth
uniform vec2 direction;       // one occlusion texel along the blur axis, in uv
uniform mat4 invProjection;
uniform vec4 viewRect;
uniform float sharpness;      // how strongly depth differences cut the blur
uniform vec2 depthTexel;      // 1 / depth size
#endif

out vec4 finalColor;

// The depth of the texel under uv, at its centre: a quarter-texel shift keeps half-resolution pixel centres, which fall
// exactly on texel edges, from picking either neighbour by rounding (M20; as ssao.frag).
float viewZ(vec2 uv)
{
    // Clamped: texelFetch outside the texture is undefined.
    ivec2 t = clamp(ivec2(floor(uv / depthTexel + 0.25)), ivec2(0), textureSize(depthTex, 0) - 1);
    float d = yetiDepth(texelFetch(depthTex, t, 0).r);
    uv = (vec2(t) + 0.5) * depthTexel;
    vec2 ndc = (uv - viewRect.xy) / viewRect.zw * 2.0 - 1.0;
    vec4 p = invProjection * vec4(ndc, d * 2.0 - 1.0, 1.0);
#ifdef YETI_V2
    // w is 1 / distance, 0 on the sky with the infinite far plane (M23b B5c part 3): clamped, the sky is 10,000 km away.
    return p.z / max(p.w, 1e-7);
#else
    return p.z / p.w;
#endif
}

void main()
{
    const float g[5] = float[5](0.2270270, 0.1945946, 0.1216216, 0.0540540, 0.0162162);
    float z = viewZ(fragTexCoord);
    float total = 0.0, weight = 0.0;
    for (int i = -4; i <= 4; i++)
    {
        vec2 uv = fragTexCoord + direction * float(i);
        float w = g[abs(i)] * exp(-abs(viewZ(uv) - z) / max(abs(z), 0.1) * sharpness);
        total += texture(texture0, uv).r * w;
        weight += w;
    }
    finalColor = vec4(vec3(total / max(weight, 1e-4)), 1.0);
}
