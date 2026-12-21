#version 330

// Yeti built-in terrain shader (vertex). Every chunk draws the same grid of (column, 0, row) vertices; the height comes
// from the terrain's float height texture (one texel per sample), so edits only re-upload texels. Compiled a second
// time with SHADOW_PASS defined (and the depth-only fragment shader) for the shadow maps. To customize terrains, copy
// this file and terrain.frag and set TerrainRendering.Shader; the engine sets the same uniforms.
#include "yeti_vertex.glsl"

in vec3 vertexPosition;          // (column, 0, row) of the vertex inside its chunk, in samples

#ifndef YETI_V2 // M23 A6d: the engine's v2 program reads these from the draw's record and push constants (yeti_v2_draw.glsl)
uniform sampler2D terrainHeight; // R32F, heights in meters
uniform vec2 terrainChunk;       // the chunk's first sample (x, z)
uniform vec3 terrainOrigin;      // the world position of sample (0, 0)
uniform vec2 terrainCell;        // meters between samples (x, z)
#endif

#ifndef SHADOW_PASS
out vec3 fragPosition;
out vec2 fragSample;             // the sample coordinate (x, z), for the fragment shader's texture lookups
#endif

void main()
{
    ivec2 s = ivec2(terrainChunk + vertexPosition.xz + 0.5);
    float h = texelFetch(terrainHeight, s, 0).r;
    vec3 world = terrainOrigin + vec3(float(s.x) * terrainCell.x, h, float(s.y) * terrainCell.y);
#ifndef SHADOW_PASS
    fragPosition = world;
    fragSample = vec2(s);
#endif
    gl_Position = matProjection * (matView * vec4(world, 1.0));
#ifdef YETI_V2
    // M23 A6d: v1's 0..1 depth fix-up (as yetiClipPosition): the pass stores it reversed, exactly as for the v1 program.
    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;
#endif
}
