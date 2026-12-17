#version 330

// Yeti built-in lit shader (fragment): Lambert diffuse plus a little Blinn-Phong specular, directional, point and spot
// lights, ambient, emissive, unlit, linear distance fog, and a PCF-filtered shadow map for one directional light.
// The engine injects MAX_DIRECTIONAL, MAX_POINT and MAX_SPOT (Lighting's limits) after the #version line.

#ifndef MAX_DIRECTIONAL
#define MAX_DIRECTIONAL 4
#endif
#ifndef MAX_POINT
#define MAX_POINT 8
#endif
#ifndef MAX_SPOT
#define MAX_SPOT 4
#endif

in vec3 fragPosition;
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;

uniform sampler2D texture0;
uniform vec4 colDiffuse;

uniform vec3 viewPos;
uniform vec3 ambient;               // color * intensity

uniform int dirCount;
uniform vec3 dirDirection[MAX_DIRECTIONAL]; // direction the light travels, normalized
uniform vec3 dirColor[MAX_DIRECTIONAL];     // color * intensity

uniform int pointCount;
uniform vec3 pointPosition[MAX_POINT];
uniform vec3 pointColor[MAX_POINT];         // color * intensity
uniform float pointRange[MAX_POINT];

uniform int spotCount;
uniform vec3 spotPosition[MAX_SPOT];
uniform vec3 spotDirection[MAX_SPOT];       // direction the light shines, normalized
uniform vec3 spotColor[MAX_SPOT];           // color * intensity
uniform float spotRange[MAX_SPOT];
uniform vec2 spotCone[MAX_SPOT];            // cos(inner half-angle), cos(outer half-angle)

uniform float emissive;
uniform int unlit;

uniform int fogEnabled;
uniform vec3 fogColor;
uniform float fogStart;
uniform float fogEnd;

// Off-screen passes flip Y, which swaps which side GL calls front-facing.
uniform int flipFacing;

// Directional shadow map (one light). shadowLight is the index into dirDirection, or -1 for none.
uniform int shadowLight;
uniform int receiveShadows;
uniform sampler2D shadowMap;
uniform mat4 lightVP;
uniform float shadowTexel;       // 1 / resolution
uniform float shadowDepthBias;   // in light depth units (0..1), per texel of bias
uniform float shadowNormalBias;  // in meters
uniform float shadowStrength;
uniform float shadowDistance;
uniform int shadowKernel;        // PCF radius in texels: 0, 1 or 2

out vec4 finalColor;

const float SPECULAR_STRENGTH = 0.25;
const float SHININESS = 32.0;

void addLight(vec3 n, vec3 v, vec3 l, vec3 radiance, inout vec3 diffuse, inout vec3 specular)
{
    float ndl = max(dot(n, l), 0.0);
    if (ndl <= 0.0) return;
    diffuse += radiance * ndl;
    vec3 h = normalize(l + v);
    specular += radiance * pow(max(dot(n, h), 0.0), SHININESS) * SPECULAR_STRENGTH;
}

float shadowFactor(vec3 n, vec3 l)
{
    float ndl = clamp(dot(n, l), 0.0, 1.0);
    vec3 p = fragPosition + n * shadowNormalBias * (1.0 - ndl * 0.5);
    vec4 ls = lightVP * vec4(p, 1.0);
    vec3 c = ls.xyz / ls.w * 0.5 + 0.5;
    if (c.z >= 1.0 || c.x <= 0.0 || c.y <= 0.0 || c.x >= 1.0 || c.y >= 1.0) return 1.0;
    // Slope-scaled: grazing surfaces need more offset.
    float bias = shadowDepthBias * (1.0 + 2.0 * sqrt(max(1.0 - ndl * ndl, 0.0)) / max(ndl, 0.2));
    float current = c.z - bias;
    float lit = 0.0;
    float taps = 0.0;
    for (int y = -2; y <= 2; y++)
    {
        if (abs(y) > shadowKernel) continue;
        for (int x = -2; x <= 2; x++)
        {
            if (abs(x) > shadowKernel) continue;
            float d = texture(shadowMap, c.xy + vec2(x, y) * shadowTexel).r;
            lit += current <= d ? 1.0 : 0.0;
            taps += 1.0;
        }
    }
    lit /= max(taps, 1.0);
    float fade = smoothstep(shadowDistance * 0.9, shadowDistance, length(viewPos - fragPosition));
    return mix(1.0, lit, shadowStrength * (1.0 - fade));
}

void main()
{
    vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
    vec3 color = albedo.rgb;

    if (unlit == 0)
    {
        vec3 n = normalize(fragNormal);
        if (gl_FrontFacing == (flipFacing != 0)) n = -n;
        vec3 v = normalize(viewPos - fragPosition);
        vec3 diffuse = vec3(0.0);
        vec3 specular = vec3(0.0);

        for (int i = 0; i < MAX_DIRECTIONAL; i++)
        {
            if (i >= dirCount) break;
            vec3 radiance = dirColor[i];
            if (i == shadowLight && receiveShadows != 0) radiance *= shadowFactor(n, -dirDirection[i]);
            addLight(n, v, -dirDirection[i], radiance, diffuse, specular);
        }
        for (int i = 0; i < MAX_POINT; i++)
        {
            if (i >= pointCount) break;
            vec3 d = pointPosition[i] - fragPosition;
            float dist = length(d);
            float x = clamp(dist / max(pointRange[i], 0.0001), 0.0, 1.0);
            float falloff = (1.0 - x * x) * (1.0 - x * x); // smooth, reaches 0 at the range
            if (falloff <= 0.0 || dist <= 0.0) continue;
            addLight(n, v, d / dist, pointColor[i] * falloff, diffuse, specular);
        }
        for (int i = 0; i < MAX_SPOT; i++)
        {
            if (i >= spotCount) break;
            vec3 d = spotPosition[i] - fragPosition;
            float dist = length(d);
            float x = clamp(dist / max(spotRange[i], 0.0001), 0.0, 1.0);
            float falloff = (1.0 - x * x) * (1.0 - x * x);
            if (falloff <= 0.0 || dist <= 0.0) continue;
            vec3 l = d / dist;
            float cone = smoothstep(spotCone[i].y, spotCone[i].x, dot(-l, spotDirection[i]));
            if (cone <= 0.0) continue;
            addLight(n, v, l, spotColor[i] * (falloff * cone), diffuse, specular);
        }

        color = albedo.rgb * (ambient + diffuse) + specular;
        color = mix(color, albedo.rgb, clamp(emissive, 0.0, 1.0));
    }

    if (fogEnabled != 0)
    {
        float dist = length(viewPos - fragPosition);
        float f = clamp((fogEnd - dist) / max(fogEnd - fogStart, 0.0001), 0.0, 1.0);
        color = mix(fogColor, color, f);
    }

    finalColor = vec4(color, albedo.a);
}
