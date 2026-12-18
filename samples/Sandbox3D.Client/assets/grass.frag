#version 330

// Sandbox3D's field blocks (fragment): the engine's own lighting, shadows and fog from yeti_lighting.glsl, applied to
// the vertex color the swaying grass.vert passes on.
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
    vec3 color = yetiLight(albedo.rgb, fragPosition, yetiFacingNormal(fragNormal));
    finalColor = vec4(yetiFog(color, fragPosition), albedo.a);
}
