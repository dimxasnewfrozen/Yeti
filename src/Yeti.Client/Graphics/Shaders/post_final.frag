#version 330

// Yeti post-processing composite: ambient occlusion, bloom, exposure, tone mapping, color grading and vignette in one pass.
in vec2 fragTexCoord;

uniform sampler2D texture0;
uniform sampler2D bloomTex;
uniform sampler2D aoTex;     // SSAO visibility in red (M18)
uniform int aoEnabled;
uniform int bloomEnabled;
uniform float bloomIntensity;
uniform float exposure;
uniform int toneMapper;      // 0 none, 1 Reinhard, 2 ACES
uniform int grading;
uniform float contrast;
uniform float saturation;
uniform float brightness;
uniform vec3 tint;
uniform float vignette;
uniform float vignetteSmoothness;
uniform vec4 viewRect;       // the viewport inside texture0, as uv min (xy) and size (zw), for the vignette

out vec4 finalColor;

vec3 aces(vec3 x)
{
    // Narkowicz's fit of the ACES filmic curve.
    const float a = 2.51, b = 0.03, c = 2.43, d = 0.59, e = 0.14;
    return clamp((x * (a * x + b)) / (x * (c * x + d) + e), 0.0, 1.0);
}

void main()
{
    vec3 color = texture(texture0, fragTexCoord).rgb;
    if (aoEnabled != 0) color *= texture(aoTex, fragTexCoord).r;
    if (bloomEnabled != 0) color += texture(bloomTex, fragTexCoord).rgb * bloomIntensity;
    color *= exposure;
    if (toneMapper == 1) color = color / (1.0 + color);
    else if (toneMapper == 2) color = aces(color);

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
