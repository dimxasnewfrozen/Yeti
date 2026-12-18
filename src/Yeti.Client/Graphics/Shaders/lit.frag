#version 330

// Yeti built-in lit shader (fragment): Lambert diffuse plus a little Blinn-Phong specular, directional, point and spot
// lights, ambient, emissive, unlit, linear distance fog, cascaded directional shadows and spot/point light shadows, all
// from yeti_lighting.glsl. The engine injects the light limits (MAX_DIRECTIONAL, MAX_POINT, MAX_SPOT,
// MAX_SHADOW_SPOT, MAX_SHADOW_POINT, MAX_CASCADES) after the #version line.
#include "yeti_lighting.glsl"

in vec3 fragPosition;
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;

uniform sampler2D texture0;
uniform vec4 colDiffuse;
uniform float emissive;
uniform int unlit;

out vec4 finalColor;

void main()
{
    vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
    vec3 color = albedo.rgb;

    if (unlit == 0)
    {
        color = yetiLight(albedo.rgb, fragPosition, yetiFacingNormal(fragNormal));
        color = mix(color, albedo.rgb, clamp(emissive, 0.0, 1.0));
    }

    finalColor = vec4(yetiFog(color, fragPosition), albedo.a);
}
