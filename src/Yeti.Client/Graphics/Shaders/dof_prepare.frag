#version 330
#include "yeti_platform.glsl" // yetiDepth: the scene depth as standard depth (M23 A6b: reverse-Z on the native backend)
#include "yeti_brdf.glsl"

// Yeti depth of field, pass 1 (M22 S3): the scene at half resolution (the bilinear tap averages each 2x2 block),
// decoded to linear light when the post stack works in it, with the signed blur radius in half-resolution pixels in
// alpha (negative in front of the focus). The radius is the nearest of the block's four depths, so foreground edges
// keep their blur.
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;   // the scene colour
uniform sampler2D depthTex;   // the scene depth
uniform mat4 invProjection;
uniform vec4 viewRect;        // the camera's viewport in the buffer: uv min, uv size
uniform vec2 depthTexel;      // 1 / full size
uniform vec4 dofLens;         // x: focus distance (< 0 auto focus), y: focus range, z: aperture · projection y · height / 4, w: max radius (full px)
uniform int decode;
#endif

out vec4 finalColor;

float viewDistanceAt(ivec2 t)
{
    t = clamp(t, ivec2(0), textureSize(depthTex, 0) - 1);
    float d = yetiDepth(texelFetch(depthTex, t, 0).r);
    vec2 ndc = ((vec2(t) + 0.5) * depthTexel - viewRect.xy) / viewRect.zw * 2.0 - 1.0;
    vec4 p = invProjection * vec4(ndc, d * 2.0 - 1.0, 1.0);
#ifdef YETI_V2
    // w is 1 / distance, 0 on the sky with the infinite far plane (M23b B5c part 3): clamped, the sky is 10,000 km away.
    return -p.z / max(p.w, 1e-7);
#else
    return -p.z / p.w;
#endif
}

void main()
{
    vec3 color = texture(texture0, fragTexCoord).rgb;
    if (decode != 0) color = yetiToLinear(color);
    float focus = dofLens.x;
    if (focus < 0.0) focus = viewDistanceAt(ivec2(floor((viewRect.xy + viewRect.zw * 0.5) / depthTexel)));
    focus = max(focus, 1e-3);
    ivec2 base = ivec2(floor(fragTexCoord / depthTexel - 0.5));
    float z = min(min(viewDistanceAt(base), viewDistanceAt(base + ivec2(1, 0))),
                  min(viewDistanceAt(base + ivec2(0, 1)), viewDistanceAt(base + ivec2(1, 1))));
    float d = z - focus;
    d = sign(d) * max(abs(d) - dofLens.y, 0.0);
    float zb = max(focus + d, 1e-3);
    float coc = clamp((1.0 / focus - 1.0 / zb) * dofLens.z, -dofLens.w, dofLens.w);
    finalColor = vec4(color, coc * 0.5);
}
