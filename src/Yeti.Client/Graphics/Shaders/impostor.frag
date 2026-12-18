#version 330

// Yeti billboard impostor (fragment): blends two baked views (premultiplied colour and normal atlases), alpha-tests,
// then lights and fogs like lit.frag, with the baked model-space normal turned by the instance's rotation.
#include "yeti_lighting.glsl"

in vec2 fragUv;
flat in ivec2 fragViews;
in float fragBlend;
in vec3 fragPosition;
in mat3 fragBasis;
in float fragFade;
in vec3 fragTint;

uniform sampler2D texture0;    // albedo atlas: rgb premultiplied by coverage, a = coverage
uniform sampler2D texture1;    // normal atlas: model-space normal * 0.5 + 0.5, premultiplied the same way
uniform vec4 colDiffuse;
uniform vec4 impostorGrid;     // columns, rows, inset (fraction of a tile kept clear of its edge), unused
uniform float alphaCutoff;

out vec4 finalColor;

float yetiBayer(vec2 p)
{
    const float m[16] = float[16](0.0, 8.0, 2.0, 10.0, 12.0, 4.0, 14.0, 6.0, 3.0, 11.0, 1.0, 9.0, 15.0, 7.0, 13.0, 5.0);
    ivec2 i = ivec2(mod(p, 4.0));
    return (m[i.x + i.y * 4] + 0.5) / 16.0;
}

bool yetiFadeDiscard(float code)
{
    float a = floor(code * 255.0 + 0.5);
    bool mirror = a >= 128.0;
    float keep = (mirror ? a - 128.0 : a) / 127.0;
    float t = yetiBayer(gl_FragCoord.xy);
    return (mirror ? 1.0 - t : t) > keep;
}

vec2 tileUv(int view, vec2 uv)
{
    int columns = int(impostorGrid.x + 0.5);
    vec2 cell = vec2(float(view - (view / columns) * columns), float(view / columns));
    uv = clamp(uv, vec2(impostorGrid.z), vec2(1.0 - impostorGrid.z));
    return (cell + uv) / impostorGrid.xy;
}

void main()
{
    if (fragFade >= 0.0 && yetiFadeDiscard(fragFade)) discard;
    vec2 ua = tileUv(fragViews.x, fragUv);
    vec2 ub = tileUv(fragViews.y, fragUv);
    vec4 albedo = mix(texture(texture0, ua), texture(texture0, ub), fragBlend);
    if (albedo.a < alphaCutoff) discard;
    vec4 encoded = mix(texture(texture1, ua), texture(texture1, ub), fragBlend);
    vec3 base = albedo.rgb / max(albedo.a, 1e-3) * colDiffuse.rgb * fragTint;
    vec3 n = normalize(fragBasis * (encoded.rgb / max(encoded.a, 1e-3) * 2.0 - 1.0));
    vec3 color = yetiLight(base, fragPosition, n);
    finalColor = vec4(yetiFog(color, fragPosition), 1.0);
}
