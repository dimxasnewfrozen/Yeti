#version 330

// Yeti built-in lit shader (vertex). Attribute and matrix names are raylib's defaults, so DrawMesh binds them; the
// instancing attributes, model/normal matrices and the skinning hook come from yeti_vertex.glsl.
#include "yeti_vertex.glsl"

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;

out vec3 fragPosition;
out vec2 fragTexCoord;
out vec4 fragColor;
out vec3 fragNormal;

void main()
{
    vec3 position = vertexPosition;
    vec3 normal = vertexNormal;
    yetiDeform(position, normal); // skinning hook
    vec4 world = yetiModelMatrix() * vec4(position, 1.0);
    fragPosition = world.xyz;
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor * yetiInstanceColor();
    fragNormal = normalize(yetiNormalMatrix() * normal);
    gl_Position = yetiClipPosition(position, world.xyz);
}
