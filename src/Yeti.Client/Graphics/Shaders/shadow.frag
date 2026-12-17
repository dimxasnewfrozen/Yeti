#version 330

// Yeti shadow-map depth pass (fragment): depth is written by the rasterizer; no color attachment.
out vec4 finalColor;

void main()
{
    finalColor = vec4(1.0);
}
