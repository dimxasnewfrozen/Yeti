#version 330

// Yeti SSAO blur: a 9-tap Gaussian along one axis whose weights fall off with the depth difference (bilateral), so the
// occlusion doesn't bleed across silhouettes. Run twice, horizontally then vertically.
in vec2 fragTexCoord;

uniform sampler2D texture0;   // the occlusion
uniform sampler2D depthTex;   // the scene depth
uniform vec2 direction;       // one occlusion texel along the blur axis, in uv
uniform mat4 invProjection;
uniform vec4 viewRect;
uniform float sharpness;      // how strongly depth differences cut the blur

out vec4 finalColor;

float viewZ(vec2 uv)
{
    float d = texture(depthTex, uv).r;
    vec2 ndc = (uv - viewRect.xy) / viewRect.zw * 2.0 - 1.0;
    vec4 p = invProjection * vec4(ndc, d * 2.0 - 1.0, 1.0);
    return p.z / p.w;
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
