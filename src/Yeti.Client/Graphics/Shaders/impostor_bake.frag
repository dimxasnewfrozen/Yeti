#version 330

// Yeti impostor baking (fragment): writes the surface's albedo, or its model-space normal (facing the bake camera on
// back faces), with coverage 1; the atlas is cleared to 0, so it ends up premultiplied by coverage.
in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragNormal;

#ifdef YETI_V2
#include "yeti_v2_draw.glsl" // M23b B5b: the engine's v2 program reads these from its draw record (LitInterface2.ImpostorBake)
#else
uniform sampler2D texture0;
uniform vec4 colDiffuse;
uniform float alphaCutoff;
uniform int bakeNormals;
#endif

out vec4 finalColor;

void main()
{
    vec4 albedo = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
    if (albedo.a < max(alphaCutoff, 0.01)) discard;
    if (bakeNormals != 0)
    {
        vec3 n = normalize(fragNormal);
        if (!gl_FrontFacing) n = -n;
        finalColor = vec4(n * 0.5 + 0.5, 1.0);
    }
    else finalColor = vec4(albedo.rgb, 1.0);
}
