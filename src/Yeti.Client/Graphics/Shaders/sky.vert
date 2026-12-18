#version 330

// Yeti sky (vertex): a full-viewport quad given in clip space, drawn at the far plane. The fragment shader turns each
// pixel back into a world direction with the inverse view-projection.
in vec3 vertexPosition;

out vec2 fragNdc;

void main()
{
    fragNdc = vertexPosition.xy;
    gl_Position = vec4(vertexPosition.xy, 0.99999, 1.0);
}
