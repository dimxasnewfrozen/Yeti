#version 330

// Yeti shadow-map depth pass (vertex): positions only, through the same model matrix, instancing and skinning hook as
// lit.vert (yeti_vertex.glsl), so casters line up with what the lit pass draws. The texture coordinate is passed on for
// the alpha-cutout depth shader (shadow_cutout.frag); shadow.frag ignores it.
#include "yeti_vertex.glsl"

in vec3 vertexPosition;
in vec2 vertexTexCoord;

out vec2 fragTexCoord;

void main()
{
    vec3 position = vertexPosition;
    vec3 normal = vec3(0.0, 1.0, 0.0);
    yetiDeform(position, normal); // skinning hook
    vec4 world = yetiModelMatrix() * vec4(position, 1.0);
    fragTexCoord = vertexTexCoord;
    gl_Position = yetiClipPosition(position, world.xyz);
}
