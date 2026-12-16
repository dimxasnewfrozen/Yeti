#version 330

// Yeti built-in lit shader (fragment): Lambert diffuse plus a little Blinn-Phong specular, up to 4 directional and
// 8 point lights, ambient, emissive, unlit, and linear distance fog.

#define MAX_DIRECTIONAL 4
#define MAX_POINT 8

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

uniform float emissive;
uniform int unlit;

uniform int fogEnabled;
uniform vec3 fogColor;
uniform float fogStart;
uniform float fogEnd;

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

void main()
{
    vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
    vec3 color = albedo.rgb;

    if (unlit == 0)
    {
        vec3 n = normalize(fragNormal);
        if (!gl_FrontFacing) n = -n;
        vec3 v = normalize(viewPos - fragPosition);
        vec3 diffuse = vec3(0.0);
        vec3 specular = vec3(0.0);

        for (int i = 0; i < MAX_DIRECTIONAL; i++)
        {
            if (i >= dirCount) break;
            addLight(n, v, -dirDirection[i], dirColor[i], diffuse, specular);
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

        // Shadow hook: multiply diffuse and specular by a shadow factor here once shadow maps exist.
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
