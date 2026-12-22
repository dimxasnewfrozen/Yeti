#version 330

// Yeti billboard impostor (vertex), for the lit pass and (with SHADOW_PASS) the shadow passes. Each instance is one
// quad (raylib's 2x2 plane: corners at x, z = +-1) turned about world up to face the camera (in a shadow pass, the
// light camera), sized to the baked model's bounding sphere times the instance scale. The atlas holds N views taken
// around the model's up axis; the two nearest to the direction the camera sees the instance from are blended.
#include "yeti_vertex.glsl"

in vec3 vertexPosition;

#ifndef YETI_V2 // M23b B5b: the engine's v2 programs read these from their draw record (LitInterface2.Impostor)
uniform vec3 impostorCenter;   // the baked model's bounds center, model space
uniform float impostorRadius;  // its bounds radius
uniform int impostorViews;     // N views around +Y, view i seen from angle 2*pi*i/N (sin, 0, cos)
uniform int lodFade;
#endif

out vec2 fragUv;               // 0..1 across the quad
flat out ivec2 fragViews;      // the two views blended
out float fragBlend;           // weight of the second
out vec3 fragPosition;
out mat3 fragBasis;            // the instance's rotation (normalized), model to world, for the baked normals
out float fragFade;
out vec3 fragTint;           // the instance colour (rgb)

void main()
{
    mat4 model = yetiModelMatrix();
    vec3 center = (model * vec4(impostorCenter, 1.0)).xyz;
    float scale = length(model[0].xyz);
    mat3 basis = mat3(model[0].xyz / max(scale, 1e-6), model[1].xyz / max(length(model[1].xyz), 1e-6), model[2].xyz / max(length(model[2].xyz), 1e-6));

    // The camera position from the view matrix (rotation transposed times the negated translation).
    vec3 eye = -transpose(mat3(matView)) * matView[3].xyz;
    vec3 toEye = eye - center;
    vec3 horizontal = vec3(toEye.x, 0.0, toEye.z);
    vec3 right = length(horizontal) > 1e-4 ? normalize(cross(vec3(0.0, 1.0, 0.0), horizontal)) : vec3(matView[0][0], matView[1][0], matView[2][0]);
    vec3 up = vec3(0.0, 1.0, 0.0);

    // Which views: the direction to the eye in model space, as an angle around +Y.
    vec3 local = transpose(basis) * toEye;
    float angle = atan(local.x, local.z);
    if (angle < 0.0) angle += 6.28318530718;
    float f = angle / 6.28318530718 * float(impostorViews);
    int a = int(floor(f));
    fragBlend = f - float(a);
    a = a % impostorViews;
    fragViews = ivec2(a, (a + 1) % impostorViews);

    vec2 corner = vec2(vertexPosition.x, -vertexPosition.z);
    float size = impostorRadius * scale;
    vec3 world = center + (right * corner.x + up * corner.y) * size;
    fragUv = corner * 0.5 + 0.5;
    fragPosition = world;
    fragBasis = basis;
    fragTint = instancing != 0 ? instanceColor.rgb : vec3(1.0);
    fragFade = lodFade != 0 && instancing != 0 ? instanceColor.a : -1.0;
    gl_Position = matProjection * (matView * vec4(world, 1.0));
#ifdef YETI_V2
    // M23b B5b: v1's 0..1 depth fix-up (yetiClipPosition's), so the twin stores exactly what the v1 program stores.
    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;
#endif
}
