#version 330
#include "yeti_platform.glsl" // yetiDepth: the scene depth as standard depth (M23 A6b: reverse-Z on the native backend)
#include "yeti_brdf.glsl"

// Yeti temporal anti-aliasing, the resolve (M22 S4, D-076; SDL3). Each pixel of the camera's viewport blends this
// frame's (jittered) colour with the history, the anti-aliased image of the frames before, reprojected to where this
// pixel's surface was last frame:
//   1. the motion: the nearest depth of the 3x3 neighbourhood (dilation, so edges move with the object in front), its
//      world position through this frame's inverse view-projection as drawn, projected with last frame's unjittered
//      one, plus the motion vector the surface wrote (its own motion beyond the camera's) and this frame's jitter;
//   2. the neighbourhood of this frame's colour in YCoCg: mean and standard deviation of the 3x3, and the history clipped
//      towards the mean into the box mean +- gamma * sigma (variance clipping, Salvi 2016), which rejects stale history
//      without the blocky look of a min/max clamp;
//   3. the blend: the current frame's weight is 1 - feedback, the feedback moving from feedbackMax (history and frame
//      agree) to feedbackMin (they differ, or the surface moves fast), each side weighted by 1 / (1 + luma) (Karis 2014)
//      so a lone bright sample doesn't flicker. History from outside the viewport (disocclusion at the edges) or a
//      reset history takes the frame as it is.
// The history is read with a Catmull-Rom filter (M24: five bilinear taps, Jimenez 2016), not one bilinear tap, which
// would soften the image a little more every frame the camera moves; its overshoot is removed by the clipping.
// M24 A6b: the frame's ambient occlusion darkens the scene here, as it is read, not after the resolve: it comes from the
// jittered depth, often at half size, so on the resolved image it would put this frame's stair-steps back on every edge.
// All in linear light: the scene is decoded first when decode is on (PBR cameras), as the rest of the post stack does.
//
// M24 temporal upscaling (TAAU, D-078; upscale > 0): the scene was drawn smaller than the output, and this pass runs per
// output pixel into the output-size history. fragTexCoord is then the output pixel's centre in the render buffer's uv.
//   1. This frame's colour there: a Catmull-Rom filter of the render pixels at the pixel's unjittered place (each render
//      pixel's sample sits at its centre minus the jitter), its overshoot clamped to the 3x3 render neighbourhood's range.
//   2. Its confidence: exp(-2.29 d^2) (Karis' fit of a Blackman-Harris window) of the distance d, in output pixels, from
//      the pixel's centre to the nearest render sample. The frame's share of the blend is scaled by its square, so the
//      frames whose samples land on this pixel build its detail and the others mostly keep the history.
//   3. The history (Catmull-Rom at the output size) is clipped to the min/max box of the 3x3 render samples, grown by
//      gamma * sigma * (upscale - 1): the render samples are sparser than the output pixels, and a box as tight as plain
//      TAA's (centred on a mean over 4.5 output pixels at 0.67) would pull the history back to a blur.
// Motion and depth come from the render-size buffers, as above.
in vec2 fragTexCoord;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23 A6d: the engine's v2 program reads these from its draw record (BatchInterface2)
#else
uniform sampler2D texture0;     // this frame's scene colour
uniform sampler2D historyTex;   // last frame's resolved history (linear)
uniform sampler2D velocityTex;  // the motion vectors (rg, viewport uv)
uniform sampler2D depthTex;     // the scene depth
uniform sampler2D aoTex;        // M24 A6b: the frame's ambient occlusion (visibility in red, any size), while aoEnabled
uniform mat4 reprojection;      // this frame's clip (as drawn, jittered) to last frame's (as drawn, unjittered)
uniform vec4 viewRect;          // the viewport in the buffers: uv min, size
uniform vec2 texel;             // 1 / buffer size
uniform vec2 jitter;            // this frame's jitter in viewport uv (as drawn)
uniform vec2 feedback;          // x: min, y: max
uniform float gamma;            // the clip box's half size in standard deviations
uniform float motionReject;     // the motion (pixels per frame) at which the feedback reaches its minimum
uniform int decode;
uniform int historyValid;       // 0: the history was reset (first frame, cut, resize)
uniform int aoEnabled;          // M24 A6b: 1 while the camera has ambient occlusion
uniform vec4 outRect;           // M24: the viewport in the history (output size): uv min, size
uniform vec2 outTexel;          // M24: 1 / history size
uniform float upscale;          // M24: output / render size while upscaling; 0: plain TAA (render size = output size)
#endif

out vec4 finalColor;

vec3 toYCoCg(vec3 c)
{
    return vec3(dot(c, vec3(0.25, 0.5, 0.25)), dot(c, vec3(0.5, 0.0, -0.5)), dot(c, vec3(-0.25, 0.5, -0.25)));
}

vec3 fromYCoCg(vec3 c)
{
    return vec3(c.x + c.y - c.z, c.x + c.z, c.x - c.y - c.z);
}

// This frame's colour, occluded (before the decode, as post_final.frag applies the occlusion without TAA).
vec3 current(vec2 uv)
{
    vec3 c = max(textureLod(texture0, uv, 0.0).rgb, vec3(0.0));
    if (aoEnabled != 0) c *= textureLod(aoTex, uv, 0.0).r;
    return decode != 0 ? yetiToLinear(c) : c;
}

float luma(vec3 c)
{
    return dot(c, vec3(0.2126, 0.7152, 0.0722));
}

// The history at uv through a Catmull-Rom filter: the 4x4 texels around it, weighted by the spline, as five bilinear taps
// (the corners' weights are dropped, which costs no visible sharpness). Taps stay inside the viewport [lo, hi];
// cell is the history's texel (the render buffer's without upscaling, the output's with it).
vec3 historyCatmullRom(vec2 uv, vec2 lo, vec2 hi, vec2 cell)
{
    vec2 size = 1.0 / cell;
    vec2 position = uv * size;
    vec2 centre = floor(position - 0.5) + 0.5;
    vec2 f = position - centre;
    vec2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    vec2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    vec2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    vec2 w3 = f * f * (-0.5 + 0.5 * f);
    vec2 w12 = w1 + w2;
    vec2 t0 = clamp((centre - 1.0) * cell, lo, hi);
    vec2 t3 = clamp((centre + 2.0) * cell, lo, hi);
    vec2 t12 = clamp((centre + w2 / w12) * cell, lo, hi);
    vec3 c = textureLod(historyTex, vec2(t12.x, t0.y), 0.0).rgb * (w12.x * w0.y)
           + textureLod(historyTex, vec2(t0.x, t12.y), 0.0).rgb * (w0.x * w12.y)
           + textureLod(historyTex, t12, 0.0).rgb * (w12.x * w12.y)
           + textureLod(historyTex, vec2(t3.x, t12.y), 0.0).rgb * (w3.x * w12.y)
           + textureLod(historyTex, vec2(t12.x, t3.y), 0.0).rgb * (w12.x * w3.y);
    float weight = w12.x * w0.y + w0.x * w12.y + w12.x * w12.y + w3.x * w12.y + w12.x * w3.y;
    return max(c / weight, vec3(0.0));
}

// Clips the history (YCoCg) towards the box's centre along the line between them.
vec3 clipToBox(vec3 history, vec3 lo, vec3 hi)
{
    vec3 centre = 0.5 * (hi + lo);
    vec3 extent = 0.5 * (hi - lo) + 1e-5;
    vec3 offset = history - centre;
    vec3 units = abs(offset / extent);
    float m = max(units.x, max(units.y, units.z));
    return m > 1.0 ? centre + offset / m : history;
}

// M24: this frame's colour at uv (render-buffer uv, unjittered) through a Catmull-Rom filter of the render pixels: the
// same five bilinear taps as the history's, decoded to linear after the filter.
vec3 sceneCatmullRom(vec2 uv, vec2 lo, vec2 hi)
{
    vec2 position = uv / texel;
    vec2 centre = floor(position - 0.5) + 0.5;
    vec2 f = position - centre;
    vec2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    vec2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    vec2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    vec2 w3 = f * f * (-0.5 + 0.5 * f);
    vec2 w12 = w1 + w2;
    vec2 t0 = clamp((centre - 1.0) * texel, lo, hi);
    vec2 t3 = clamp((centre + 2.0) * texel, lo, hi);
    vec2 t12 = clamp((centre + w2 / w12) * texel, lo, hi);
    vec3 c = current(vec2(t12.x, t0.y)) * (w12.x * w0.y)
           + current(vec2(t0.x, t12.y)) * (w0.x * w12.y)
           + current(t12) * (w12.x * w12.y)
           + current(vec2(t3.x, t12.y)) * (w3.x * w12.y)
           + current(vec2(t12.x, t3.y)) * (w12.x * w3.y);
    float weight = w12.x * w0.y + w0.x * w12.y + w12.x * w12.y + w3.x * w12.y + w12.x * w3.y;
    return c / weight;
}

// M24: the upscaling resolve for the output pixel whose centre is uv in the render buffer.
vec3 resolveUpscaled(vec2 uv)
{
    vec2 lo = viewRect.xy + 0.5 * texel, hi = viewRect.xy + viewRect.zw - 0.5 * texel;
    vec2 jitterPixels = jitter * viewRect.zw / texel; // the jitter in render pixels: pixel i's sample sits at i + 0.5 - jitterPixels
    vec2 position = uv / texel;                       // the output pixel's centre in render pixels
    vec2 base = floor(position + jitterPixels);       // the render pixel whose sample is nearest

    vec3 m1 = vec3(0.0), m2 = vec3(0.0), low = vec3(1e30), high = vec3(0.0), boxLo = vec3(1e30), boxHi = vec3(-1e30);
    float confidence = 0.0;
    float nearest = 2.0;
    vec2 nearestUv = uv;
    for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            vec2 pixel = base + vec2(x, y);
            vec2 at = clamp((pixel + 0.5) * texel, lo, hi);
            vec3 c = current(at);
            vec2 d = (pixel + 0.5 - jitterPixels - position) * upscale; // in output pixels
            confidence = max(confidence, exp(-2.29 * dot(d, d)));
            low = min(low, c);
            high = max(high, c);
            vec3 ycocg = toYCoCg(c);
            boxLo = min(boxLo, ycocg);
            boxHi = max(boxHi, ycocg);
            m1 += ycocg;
            m2 += ycocg * ycocg;
            float depth = yetiDepth(textureLod(depthTex, at, 0.0).r);
            if (depth < nearest)
            {
                nearest = depth;
                nearestUv = at;
            }
        }
    // This frame at the output pixel's centre: Catmull-Rom of the render pixels at its unjittered place, its overshoot
    // clamped to the neighbourhood's range.
    vec3 centre = clamp(sceneCatmullRom(uv + jitterPixels * texel, lo, hi), low, high);
    vec3 mean = m1 / 9.0;
    vec3 sigma = sqrt(max(m2 / 9.0 - mean * mean, vec3(0.0)));

    // Where the nearest surface was last frame (as in main), as a pixel of the output-size history.
    vec2 ndc = (nearestUv - viewRect.xy) / viewRect.zw * 2.0 - 1.0;
    vec4 previous = reprojection * vec4(ndc, nearest * 2.0 - 1.0, 1.0);
    vec2 cameraUv = previous.w > 1e-6 ? previous.xy / previous.w * 0.5 + 0.5 : (nearestUv - viewRect.xy) / viewRect.zw;
    vec2 own = textureLod(velocityTex, nearestUv, 0.0).rg;
    vec2 last = cameraUv + own + jitter + (uv - nearestUv) / viewRect.zw;
    vec2 here = outRect.xy + (uv - viewRect.xy) / viewRect.zw * outRect.zw;
    vec2 historyUv = outRect.xy + last * outRect.zw;
    vec2 motionPixels = (here - historyUv) / outTexel;

    bool outside = any(lessThan(last, vec2(0.0))) || any(greaterThan(last, vec2(1.0)));
    if (historyValid == 0 || outside) return centre;
    vec2 outLo = outRect.xy + 0.5 * outTexel, outHi = outRect.xy + outRect.zw - 0.5 * outTexel;
    vec3 history = historyCatmullRom(clamp(historyUv, outLo, outHi), outLo, outHi, outTexel);
    // The box grows with the upscale ratio: the render samples are sparser than the output pixels, so detail the history
    // gathered from earlier jitter positions lies outside a box as tight as plain TAA's.
    vec3 grow = gamma * (upscale - 1.0) * sigma;
    vec3 clipped = fromYCoCg(clipToBox(toYCoCg(history), boxLo - grow, boxHi + grow));

    // The feedback as in main, then this frame's share scaled by its confidence.
    float lc = luma(centre), lh = luma(clipped);
    float agreement = 1.0 - abs(lc - lh) / max(lc, max(lh, 0.2));
    float moving = clamp(length(motionPixels) / max(motionReject, 1e-3), 0.0, 1.0);
    float keep = mix(feedback.x, feedback.y, agreement * agreement) * (1.0 - 0.5 * moving);
    keep = 1.0 - (1.0 - clamp(keep, 0.0, feedback.y)) * confidence * confidence;
    float wc = (1.0 - keep) / (1.0 + lc);
    float wh = keep / (1.0 + lh);
    return (centre * wc + clipped * wh) / max(wc + wh, 1e-6);
}

void main()
{
    vec2 uv = fragTexCoord;
    if (upscale > 0.0)
    {
        finalColor = vec4(resolveUpscaled(uv), 1.0);
        return;
    }
    vec2 lo = viewRect.xy + 0.5 * texel, hi = viewRect.xy + viewRect.zw - 0.5 * texel;

    // The neighbourhood: colour moments, and the nearest depth for the motion.
    vec3 m1 = vec3(0.0), m2 = vec3(0.0);
    vec3 centre = current(uv);
    float nearest = 2.0;
    vec2 nearestUv = uv;
    for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            vec2 at = clamp(uv + vec2(x, y) * texel, lo, hi);
            vec3 c = toYCoCg(x == 0 && y == 0 ? centre : current(at));
            m1 += c;
            m2 += c * c;
            float d = yetiDepth(textureLod(depthTex, at, 0.0).r);
            if (d < nearest)
            {
                nearest = d;
                nearestUv = at;
            }
        }
    vec3 mean = m1 / 9.0;
    vec3 sigma = sqrt(max(m2 / 9.0 - mean * mean, vec3(0.0)));

    // Where the nearest surface was last frame: the camera's reprojection of its depth, then its own motion.
    vec2 ndc = (nearestUv - viewRect.xy) / viewRect.zw * 2.0 - 1.0;
    vec4 previous = reprojection * vec4(ndc, nearest * 2.0 - 1.0, 1.0);
    vec2 cameraUv = previous.w > 1e-6 ? previous.xy / previous.w * 0.5 + 0.5 : (nearestUv - viewRect.xy) / viewRect.zw;
    vec2 own = textureLod(velocityTex, nearestUv, 0.0).rg;
    // The history pixel for this pixel: this pixel's offset from the nearest one carried along.
    vec2 last = cameraUv + own + jitter + (uv - nearestUv) / viewRect.zw;
    vec2 historyUv = viewRect.xy + last * viewRect.zw;
    vec2 motionPixels = (uv - historyUv) / texel;

    bool outside = any(lessThan(last, vec2(0.0))) || any(greaterThan(last, vec2(1.0)));
    if (historyValid == 0 || outside)
    {
        finalColor = vec4(centre, 1.0);
        return;
    }
    vec3 history = historyCatmullRom(clamp(historyUv, lo, hi), lo, hi, texel);
    vec3 clipped = fromYCoCg(clipToBox(toYCoCg(history), mean - gamma * sigma, mean + gamma * sigma));

    // The feedback: less history where it had to be clipped far or the surface moves fast.
    float lc = luma(centre), lh = luma(clipped);
    float agreement = 1.0 - abs(lc - lh) / max(lc, max(lh, 0.2));
    float moving = clamp(length(motionPixels) / max(motionReject, 1e-3), 0.0, 1.0);
    float keep = mix(feedback.x, feedback.y, agreement * agreement) * (1.0 - 0.5 * moving);
    keep = clamp(keep, 0.0, feedback.y);
    float wc = (1.0 - keep) / (1.0 + lc);
    float wh = keep / (1.0 + lh);
    finalColor = vec4((centre * wc + clipped * wh) / max(wc + wh, 1e-6), 1.0);
}
