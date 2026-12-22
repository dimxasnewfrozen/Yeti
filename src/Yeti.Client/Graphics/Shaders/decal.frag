#version 330

// Yeti projected decal (fragment): reconstructs the world position under each pixel from a copy of the scene depth,
// projects it into the decal's box, and lights the decal's image there with the scene's lights (yeti_lighting.glsl).
// The surface normal comes from the depth's slope, bent by an optional normal map.
#include "yeti_lighting.glsl"

#ifndef YETI_V2 // M23b B5b: the engine's v2 program reads these from its draw record (LitInterface2.Decal)
uniform sampler2D texture0;   // the image (unit 0)
uniform sampler2D normalMap;  // unit 1
uniform sampler2D depthCopy;  // unit 2: the scene depth, copied to its lower-left corner
uniform vec2 depthTexel;      // 1 / the copy's size
uniform vec4 colDiffuse;      // tint, alpha = opacity
uniform int hasNormalMap;
uniform mat4 decalInverse;    // world -> the box's local space (a unit cube)
uniform vec3 decalX;          // the box's axes in world space, normalized: X (image u), Y (projection, up), Z (image v)
uniform vec3 decalY;
uniform vec2 angleFade;       // cosines where the angle fade starts and ends
uniform mat4 invViewProj;     // inverse of the camera's view-projection, as drawn
uniform vec4 viewportPx;      // the camera's GL viewport in framebuffer pixels: x, y, width, height
#endif

#ifdef YETI_V2
// M23b B5b: the v2 program declares what the v1 toolchain injects: zero G-buffer-lite outputs, which the decal's blending
// leaves as they are (zero alpha), in camera passes with motion-vector and surface targets.
layout(location = 0) out vec4 finalColor;
#ifdef YETI_GBUFFER
layout(location = 1) out vec4 yetiGBufferVelocity;
layout(location = 2) out vec4 yetiGBufferSurface;
#endif
#else
out vec4 finalColor;
#endif

void main()
{
    float depth = yetiDepth(texture(depthCopy, yetiFragCoord().xy * depthTexel).r);
    vec2 ndc = (yetiFragCoord().xy - viewportPx.xy) / viewportPx.zw * 2.0 - 1.0;
    vec4 w = invViewProj * vec4(ndc, depth * 2.0 - 1.0, 1.0);
    vec3 world = w.xyz / w.w;
    // The surface normal from the depth's slope (before any discard, so the derivatives are defined), facing the camera.
    vec3 n = normalize(cross(dFdx(world), dFdy(world)));
    if (dot(n, viewPos - world) < 0.0) n = -n;

    if (depth >= 1.0) discard; // the sky
    vec3 local = (decalInverse * vec4(world, 1.0)).xyz;
    if (any(greaterThan(abs(local), vec3(0.5)))) discard;

    float fade = smoothstep(angleFade.y, angleFade.x, dot(n, decalY));
    vec2 uv = local.xz + 0.5;
    vec4 albedo = texture(texture0, uv) * colDiffuse;
    albedo.a *= fade;
    if (albedo.a <= 0.002) discard;

    if (hasNormalMap != 0)
    {
        vec2 txy = texture(normalMap, uv).xy * 2.0 - 1.0; // Z rebuilt: BC5 and RG8 maps don't store it
        vec3 t = vec3(txy, sqrt(max(0.0, 1.0 - dot(txy, txy))));
        vec3 tangent = normalize(decalX - n * dot(decalX, n));
        vec3 bitangent = cross(n, tangent);
        n = normalize(tangent * t.x + bitangent * t.y + n * t.z);
    }
    vec3 color = yetiLight(albedo.rgb, world, n);
    finalColor = vec4(yetiFog(color, world), albedo.a);
#ifdef YETI_V2
#ifdef YETI_GBUFFER
    yetiGBufferVelocity = vec4(0.0);
    yetiGBufferSurface = vec4(0.0);
#endif
#endif
}
