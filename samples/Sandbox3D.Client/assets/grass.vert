#version 330

// Sandbox3D's field blocks (a surface shader's own vertex shader): the tops sway in the wind. Including
// yeti_vertex.glsl makes it work with instanced draws; the engine compiles it a second time with SHADOW_PASS defined for
// the shadow maps, so the shadows sway too. `sway` comes from the material's MaterialUniforms.
#include "yeti_vertex.glsl"

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;

uniform float time;
uniform float sway;     // material uniform: how far the tops move, in meters

out vec3 fragPosition;
out vec2 fragTexCoord;
out vec4 fragColor;
out vec3 fragNormal;

void main()
{
    vec3 position = vertexPosition;
    vec3 normal = vertexNormal;
    yetiDeform(position, normal);
    mat4 model = yetiModelMatrix();
    vec4 world = model * vec4(position, 1.0);
    // The unit cube spans y -0.5..0.5: the bottom stays put, the top moves most.
    float bend = clamp(position.y + 0.5, 0.0, 1.0);
    vec3 root = model[3].xyz;
    world.xz += vec2(sin(time * 1.7 + root.x * 0.35 + root.z * 0.2), 0.5 * cos(time * 1.3 + root.z * 0.3)) * (sway * bend);
#ifndef SHADOW_PASS
    fragPosition = world.xyz;
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor * yetiInstanceColor() * mix(0.55, 1.0, bend);
    fragNormal = normalize(yetiNormalMatrix() * normal);
#endif
    gl_Position = matProjection * (matView * world);
}
