#version 330

// Yeti shadow-map depth pass (vertex): positions only, through the same model matrix, instancing and skinning hook as
// lit.vert (yeti_vertex.glsl), so casters line up with what the lit pass draws.
#include "yeti_vertex.glsl"

in vec3 vertexPosition;

void main()
{
    vec3 position = vertexPosition;
    vec3 normal = vec3(0.0, 1.0, 0.0);
    yetiDeform(position, normal); // skinning hook
    vec4 world = yetiModelMatrix() * vec4(position, 1.0);
    gl_Position = yetiClipPosition(position, world.xyz);
}
