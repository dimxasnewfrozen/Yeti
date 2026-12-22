#version 330
#include "yeti_platform.glsl" // yetiDepth: the scene depth as standard depth (M23 A6b: reverse-Z on the native backend)

// Yeti screen-space occlusion's temporal accumulation (D-076 addendum, the GTAO flicker fix; cameras with motion vectors:
// TAA or SSR on). GTAO and SSAO turn their samples with a fixed per-pixel noise and run on this frame's depth only, so
// on thin moving geometry (grass blades in the wind, a slow pan) the blurred occlusion changes from frame to frame. Each
// texel of the occlusion blends this frame's value with the camera's history, reprojected to where its surface was last
// frame (the camera's reprojection of its depth, plus the motion vector the surface wrote), as the ray-traced occlusion
// does (rt_ao.comp). The history is read as a bilateral bilinear fetch: of the 2x2 texels around that point, only those
// whose stored view depth agrees with the surface's depth in last frame's view count. Where none does, the texel is on
// an edge that TAA's sub-pixel jitter moves across from frame to frame (thin blades) or was just uncovered: it takes
// the plain bilinear history clamped to this frame's 3x3 occlusion neighbourhood (as TAA clips colour), so an edge
// settles on the average of both sides instead of flipping between them, and stale occlusion can't outlive what is on
// screen now. Outside the viewport and after a reset (first frame, cut, resize) the frame starts again. The history
// averages at most `frames` frames. Writes the visibility to red (what the composite reads), the view depth to green,
// the frames averaged to blue and 1 to alpha where there is a surface (0 on the sky, which no history takes).
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;     // this frame's occlusion (visibility in red), blurred
uniform sampler2D historyTex;   // last frame's output of this pass
uniform sampler2D velocityTex;  // the motion vectors (rg, viewport uv)
uniform sampler2D depthTex;     // the scene depth
uniform mat4 reprojection;      // this frame's clip (as drawn) to last frame's clip (as drawn, unjittered)
uniform mat4 toPreviousView;    // this frame's clip (as drawn) to last frame's view space
uniform mat4 invProjection;     // this frame's clip (as drawn) to view space
uniform vec4 viewRect;          // the viewport in the buffers: uv min, size
uniform vec2 depthTexel;        // 1 / depth size
uniform float frames;           // the most frames the history averages (>= 2)
uniform int historyValid;       // 0: the history was reset (first frame, cut, resize, a frame without it)
#endif

out vec4 finalColor;

void main()
{
    vec2 uv = fragTexCoord;
    float visibility = textureLod(texture0, uv, 0.0).r;
    // The depth texel the occlusion was computed from (gtao.frag and ssao.frag pick it the same way at half size).
    ivec2 t = clamp(ivec2(floor(uv / depthTexel + 0.25)), ivec2(0), textureSize(depthTex, 0) - 1);
    float d = yetiDepth(texelFetch(depthTex, t, 0).r);
    if (d >= 1.0)
    {
        finalColor = vec4(visibility, 0.0, 0.0, 0.0); // the sky: nothing to keep
        return;
    }
    vec2 at = (vec2(t) + 0.5) * depthTexel;
    vec4 clip = vec4((at - viewRect.xy) / viewRect.zw * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
    vec4 view = invProjection * clip;
    float z = -view.z / view.w;

    float n = 0.0;
    float history = visibility;
    if (historyValid != 0)
    {
        vec4 previous = reprojection * clip;
        if (previous.w > 1e-6)
        {
            vec2 last = previous.xy / previous.w * 0.5 + 0.5 + textureLod(velocityTex, at, 0.0).rg;
            if (all(greaterThanEqual(last, vec2(0.0))) && all(lessThanEqual(last, vec2(1.0))))
            {
                vec4 was = toPreviousView * clip;
                float expected = -was.z / was.w;
                float tolerance = 0.03 * expected + 0.05;
                vec2 size = vec2(textureSize(historyTex, 0));
                ivec2 lo = ivec2(viewRect.xy * size), hi = max(ivec2((viewRect.xy + viewRect.zw) * size) - 1, lo);
                vec2 p = (viewRect.xy + last * viewRect.zw) * size - 0.5;
                ivec2 base = ivec2(floor(p));
                vec2 f = p - vec2(base);
                float sum = 0.0, ao = 0.0, count = 0.0;
                vec4 plain = vec4(0.0); // the plain bilinear history, for edges and disocclusions
                for (int i = 0; i < 4; i++)
                {
                    ivec2 o = ivec2(i & 1, i >> 1);
                    vec4 h = texelFetch(historyTex, clamp(base + o, lo, hi), 0);
                    float w = (o.x == 1 ? f.x : 1.0 - f.x) * (o.y == 1 ? f.y : 1.0 - f.y);
                    plain += w * h;
                    if (h.a > 0.5 && abs(h.g - expected) < tolerance)
                    {
                        sum += w;
                        ao += w * h.r;
                        count += w * h.b;
                    }
                }
                if (sum > 1e-3)
                {
                    history = ao / sum;
                    n = count / sum;
                }
                else if (plain.a > 0.5) // mostly surface, not sky
                {
                    // An edge or a disocclusion: the history as it lies, inside this frame's 3x3 neighbourhood.
                    ivec2 c = ivec2(uv * vec2(textureSize(texture0, 0)));
                    ivec2 top = textureSize(texture0, 0) - 1;
                    float lo3 = 1.0, hi3 = 0.0;
                    for (int y = -1; y <= 1; y++)
                        for (int x = -1; x <= 1; x++)
                        {
                            float v = texelFetch(texture0, clamp(c + ivec2(x, y), ivec2(0), top), 0).r;
                            lo3 = min(lo3, v);
                            hi3 = max(hi3, v);
                        }
                    history = clamp(plain.r, lo3, hi3);
                    n = plain.b;
                }
            }
        }
    }
    float n1 = min(n + 1.0, max(frames, 1.0));
    finalColor = vec4(mix(history, visibility, 1.0 / n1), z, n1, 1.0);
}
