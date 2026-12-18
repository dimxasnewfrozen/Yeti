#version 330

// Sandbox3D's crowd "bob" surface shader (fragment): the engine's lighting, shadows and fog from yeti_lighting.glsl,
// with the albedo shifted towards teal, so the robots drawn with it stand out. bob.vert moves them.
#include "yeti_lighting.glsl"

in vec3 fragPosition;
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;

uniform sampler2D texture0;
uniform vec4 colDiffuse;

out vec4 finalColor;

void main()
{
    vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
    vec3 teal = vec3(albedo.g * 0.4, albedo.r * 0.9, albedo.r);
    vec3 color = yetiLight(teal, fragPosition, yetiFacingNormal(fragNormal));
    finalColor = vec4(yetiFog(color, fragPosition), albedo.a);
}
