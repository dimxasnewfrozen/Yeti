#version 330

// Yeti billboard impostor, shadow pass (fragment): the blended baked coverage cuts the billboard's shadow out.
in vec2 fragUv;
flat in ivec2 fragViews;
in float fragBlend;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23b B5b: the engine's v2 program reads these from its draw record (LitInterface2.Impostor)
#else
uniform sampler2D texture0;
uniform vec4 impostorGrid;
uniform float alphaCutoff;
#endif

out vec4 finalColor;

vec2 tileUv(int view, vec2 uv)
{
    int columns = int(impostorGrid.x + 0.5);
    vec2 cell = vec2(float(view - (view / columns) * columns), float(view / columns));
    uv = clamp(uv, vec2(impostorGrid.z), vec2(1.0 - impostorGrid.z));
    return (cell + uv) / impostorGrid.xy;
}

void main()
{
    float a = mix(texture(texture0, tileUv(fragViews.x, fragUv)).a, texture(texture0, tileUv(fragViews.y, fragUv)).a, fragBlend);
    if (a < alphaCutoff) discard;
    finalColor = vec4(1.0);
}
