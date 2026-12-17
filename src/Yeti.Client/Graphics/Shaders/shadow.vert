#version 330

// Yeti shadow-map depth pass (vertex): positions only.
in vec3 vertexPosition;

uniform mat4 mvp;

void main()
{
    gl_Position = mvp * vec4(vertexPosition, 1.0);
}
