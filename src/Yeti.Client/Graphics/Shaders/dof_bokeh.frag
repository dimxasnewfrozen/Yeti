#version 330

// Yeti depth of field, pass 2 (M22 S3): a round bokeh gathered at half resolution along a golden-angle spiral out to
// the largest blur radius (Gustafsson's scatter-as-gather): a sample counts where its own blur reaches this pixel, and a
// sample behind this pixel may spread over it by at most twice this pixel's blur, so sharp foreground stays sharp.
// Writes the blurred colour, and in alpha the blur size the composite blends by: this pixel's, or a nearer sample's
// that spread over it (the out-of-focus foreground's soft edge over a sharp background).
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;   // dof_prepare's output: colour, signed radius (half-resolution pixels)
uniform vec2 texel;           // 1 / half size
uniform float maxRadius;      // half-resolution pixels
uniform float spacing;        // how fast the spiral grows: the ring step in pixels at radius 1
#endif

out vec4 finalColor;

const float GOLDEN_ANGLE = 2.39996323;

void main()
{
    vec4 centre = texture(texture0, fragTexCoord);
    float centreSize = abs(centre.a);
    vec3 color = centre.rgb;
    float total = 1.0;
    float nearSize = 0.0;
    float radius = spacing;
    float angle = 0.0;
    for (int i = 0; i < 256; i++)
    {
        if (radius >= maxRadius) break;
        vec4 s = texture(texture0, fragTexCoord + vec2(cos(angle), sin(angle)) * texel * radius);
        float size = abs(s.a);
        if (s.a > centre.a) size = clamp(size, 0.0, centreSize * 2.0); // behind this pixel: only so far over it
        float m = smoothstep(radius - 0.5, radius + 0.5, size);
        color += mix(color / total, s.rgb, m);
        total += 1.0;
        if (s.a < 0.0 && s.a < centre.a) nearSize = max(nearSize, size * m);
        angle += GOLDEN_ANGLE;
        radius += spacing / radius;
    }
    finalColor = vec4(color / total, max(centreSize, nearSize));
}
