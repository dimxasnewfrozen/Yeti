#version 330

// Sandbox3D's custom surface shader (loaded with Shaders.LoadSurface): banded "toon" lighting plus a pulsing rim.
// The engine compiles it with the built-in lit vertex shader and injects MAX_DIRECTIONAL / MAX_POINT / MAX_SPOT, and
// fills the camera, light and fog uniforms below (see Lighting's docs). rimColor and bands come from the material's
// MaterialUniforms.

in vec3 fragPosition;
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;

uniform sampler2D texture0;
uniform vec4 colDiffuse;

uniform vec3 viewPos;
uniform vec3 ambient;
uniform float time;
uniform int flipFacing;

uniform int dirCount;
uniform vec3 dirDirection[MAX_DIRECTIONAL];
uniform vec3 dirColor[MAX_DIRECTIONAL];

uniform int pointCount;
uniform vec3 pointPosition[MAX_POINT];
uniform vec3 pointColor[MAX_POINT];
uniform float pointRange[MAX_POINT];

uniform int spotCount;
uniform vec3 spotPosition[MAX_SPOT];
uniform vec3 spotDirection[MAX_SPOT];
uniform vec3 spotColor[MAX_SPOT];
uniform float spotRange[MAX_SPOT];
uniform vec2 spotCone[MAX_SPOT];

uniform int fogEnabled;
uniform vec3 fogColor;
uniform float fogStart;
uniform float fogEnd;

uniform vec4 rimColor;  // material uniform: rgb color, a strength
uniform float bands;    // material uniform: light steps

out vec4 finalColor;

float band(float x)
{
    float steps = max(bands, 1.0);
    return ceil(clamp(x, 0.0, 1.0) * steps) / steps;
}

void main()
{
    vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
    vec3 n = normalize(fragNormal);
    if (gl_FrontFacing == (flipFacing != 0)) n = -n;
    vec3 v = normalize(viewPos - fragPosition);

    vec3 light = ambient;
    for (int i = 0; i < MAX_DIRECTIONAL; i++)
    {
        if (i >= dirCount) break;
        light += dirColor[i] * band(dot(n, -dirDirection[i]));
    }
    for (int i = 0; i < MAX_POINT; i++)
    {
        if (i >= pointCount) break;
        vec3 d = pointPosition[i] - fragPosition;
        float x = clamp(length(d) / max(pointRange[i], 0.0001), 0.0, 1.0);
        light += pointColor[i] * band(dot(n, normalize(d)) * (1.0 - x * x));
    }
    for (int i = 0; i < MAX_SPOT; i++)
    {
        if (i >= spotCount) break;
        vec3 d = spotPosition[i] - fragPosition;
        vec3 l = normalize(d);
        float x = clamp(length(d) / max(spotRange[i], 0.0001), 0.0, 1.0);
        float cone = smoothstep(spotCone[i].y, spotCone[i].x, dot(-l, spotDirection[i]));
        light += spotColor[i] * band(dot(n, l) * (1.0 - x * x) * cone);
    }

    float rim = pow(1.0 - max(dot(n, v), 0.0), 3.0) * (0.7 + 0.3 * sin(time * 3.0));
    vec3 color = albedo.rgb * light + rimColor.rgb * rimColor.a * rim;

    if (fogEnabled != 0)
    {
        float dist = length(viewPos - fragPosition);
        color = mix(fogColor, color, clamp((fogEnd - dist) / max(fogEnd - fogStart, 0.0001), 0.0, 1.0));
    }
    finalColor = vec4(color, albedo.a);
}
