#version 330

// Yeti shadow-map depth pass (vertex): positions only, through the same model matrix, instancing and skinning hook as
// lit.vert (yeti_vertex.glsl), so casters line up with what the lit pass draws. The texture coordinate is passed on for
// the alpha-cutout depth shader (shadow_cutout.frag); shadow.frag ignores it.
#include "yeti_vertex.glsl"
#ifdef YETI_V2
#include "yeti_wind.glsl" // M24 A3: the same wind as lit.vert, so shadows stay attached
#endif

in vec3 vertexPosition;
in vec2 vertexTexCoord;
#ifdef YETI_V2
in vec4 vertexColor;      // M24 A3: the wind's vertex-colour weights
#endif

out vec2 fragTexCoord;

void main()
{
    vec3 position = vertexPosition;
    vec3 normal = vec3(0.0, 1.0, 0.0);
    yetiDeform(position, normal); // skinning hook
    mat4 model = yetiModelMatrix();
    vec4 world = model * vec4(position, 1.0);
    fragTexCoord = vertexTexCoord;
#ifdef YETI_V2
    if (yetiWindOn())
    {
        world.xyz += yetiWindOffset(position, vertexColor, model[3].xyz, yetiWind.w);
        gl_Position = matProjection * (matView * world);
        gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5; // yetiClipPosition's v2 depth fix-up
        return;
    }
#endif
    gl_Position = yetiClipPosition(position, world.xyz);
}
