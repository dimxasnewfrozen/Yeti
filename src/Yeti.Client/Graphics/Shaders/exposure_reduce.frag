#version 330

// Yeti auto-exposure, fragment meter reduction (M22 S3): each output texel averages a 4x4 block of the level above
// (red: weighted EV, green: weight), 64 -> 16 -> 4 -> 1.
in vec2 fragTexCoord;

uniform sampler2D texture0;   // the level above, four times the size

out vec4 finalColor;

void main()
{
    ivec2 size = textureSize(texture0, 0);
    ivec2 base = ivec2(floor(fragTexCoord * vec2(size) / 4.0)) * 4;
    vec2 sum = vec2(0.0);
    for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
            sum += texelFetch(texture0, clamp(base + ivec2(x, y), ivec2(0), size - 1), 0).rg;
    finalColor = vec4(sum / 16.0, 0.0, 1.0);
}
