#version 330

// Sandbox3D's crowd "bob" surface shader (vertex): a custom .vert on an animated model. Including yeti_vertex.glsl and
// calling yetiDeform first is what lets the engine compile its GPU-skinned variant (and its skinned shadow variant, with
// SHADOW_PASS), so the robots animate and their shadows follow. On top of the animation, each robot bobs up and down.
#include "yeti_vertex.glsl"

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;

uniform float time;
uniform float bob;      // material uniform: how high the robots bob, in meters

out vec3 fragPosition;
out vec2 fragTexCoord;
out vec4 fragColor;
out vec3 fragNormal;

void main()
{
    vec3 position = vertexPosition;
    vec3 normal = vertexNormal;
    yetiDeform(position, normal); // skinning first, in model space
    mat4 model = yetiModelMatrix();
    vec4 world = model * vec4(position, 1.0);
    world.y += bob * (0.5 + 0.5 * sin(time * 5.0 + model[3].x * 1.7 + model[3].z * 1.3));
    fragPosition = world.xyz;
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor * yetiInstanceColor();
    fragNormal = normalize(yetiNormalMatrix() * normal);
    gl_Position = matProjection * (matView * world);
}
