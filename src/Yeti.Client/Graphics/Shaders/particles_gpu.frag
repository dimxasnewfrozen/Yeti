#version 450
// GPU particles: the particle's texture (or built-in look) times its colour, as the CPU path's batch draws it.
in vec2 fragTexCoord;
in vec4 fragColor;
out vec4 finalColor;
uniform sampler2D texture0;

void main()
{
    finalColor = texture(texture0, fragTexCoord) * fragColor;
}
