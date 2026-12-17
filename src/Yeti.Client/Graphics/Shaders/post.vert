#version 330

// Yeti full-screen pass (vertex), the same interface as raylib's default shader, so post effects only need a fragment
// shader: in vec2 fragTexCoord, in vec4 fragColor, uniform sampler2D texture0, out vec4 finalColor.
in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec4 vertexColor;

uniform mat4 mvp;

out vec2 fragTexCoord;
out vec4 fragColor;

void main()
{
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor;
    gl_Position = mvp * vec4(vertexPosition, 1.0);
}
