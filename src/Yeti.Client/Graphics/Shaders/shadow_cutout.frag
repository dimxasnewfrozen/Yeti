#version 330

// Yeti shadow-map depth pass for alpha-cutout surfaces (fragment): skips the pixels the lit pass discards, so leaves
// and fences cast their holes. Depth is written by the rasterizer.
in vec2 fragTexCoord;

uniform sampler2D texture0;
uniform vec4 colDiffuse;
uniform float alphaCutoff;

out vec4 finalColor;

void main()
{
    if (texture(texture0, fragTexCoord).a * colDiffuse.a < alphaCutoff) discard;
    finalColor = vec4(1.0);
}
