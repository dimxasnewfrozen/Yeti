// Yeti vertex helpers, shared by the built-in lit and shadow vertex shaders. A surface shader's own .vert gets them with
//     #include "yeti_vertex.glsl"
// right after its #version line (the engine expands the include). They make the shader work with instanced draws
// (automatic batching and RenderPass.MeshInstanced) and in the shadow passes. Don't redeclare the names below.
//
// Per vertex:   vec3 position = vertexPosition; vec3 normal = vertexNormal;
//               yetiDeform(position, normal);                 // the skinning hook
//               vec4 world = yetiModelMatrix() * vec4(position, 1.0);
//               gl_Position = yetiClipPosition(position, world.xyz);
// The shadow variant of a surface shader is compiled from the same .vert with SHADOW_PASS defined.
#ifndef YETI_VERTEX_GLSL
#define YETI_VERTEX_GLSL

// Per-instance data of instanced draws, at fixed attribute locations above raylib's (0..9): the model matrix
// (System.Numerics order, uploaded as it is, which is GLSL's column-major) and an RGBA tint.
layout(location = 10) in mat4 instanceTransform; // 10..13
layout(location = 14) in vec4 instanceColor;

uniform mat4 mvp;
uniform mat4 matModel;
uniform mat4 matNormal;
uniform mat4 matView;
uniform mat4 matProjection;
uniform int instancing;   // 1 in instanced draws: the model matrix and tint come from the instance attributes

mat4 yetiModelMatrix()
{
    return instancing != 0 ? instanceTransform : matModel;
}

mat3 yetiNormalMatrix()
{
    return instancing != 0 ? transpose(inverse(mat3(instanceTransform))) : mat3(matNormal);
}

vec4 yetiInstanceColor()
{
    return instancing != 0 ? instanceColor : vec4(1.0);
}

// Skinning hook: deforms the object-space position and normal before the model transform. Empty for now; GPU
// skinning fills it in (bone attributes and matrices) for both the lit and the shadow pass.
void yetiDeform(inout vec3 position, inout vec3 normal)
{
}

// Clip-space position. Non-instanced draws keep raylib's mvp (bit-identical to raylib's own draws); instanced ones
// go through the world position.
vec4 yetiClipPosition(vec3 position, vec3 world)
{
    return instancing != 0 ? matProjection * (matView * vec4(world, 1.0)) : mvp * vec4(position, 1.0);
}

#endif
