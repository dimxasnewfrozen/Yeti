#version 330

// Yeti projected decal (vertex): the decal's box, drawn with its inner faces so it also works with the camera inside.
in vec3 vertexPosition;

uniform mat4 mvp;

void main()
{
    gl_Position = mvp * vec4(vertexPosition, 1.0);
}
