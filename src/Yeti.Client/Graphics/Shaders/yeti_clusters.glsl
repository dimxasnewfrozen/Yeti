// yeti_clusters.glsl: clustered forward lighting (M22 S5, D-076), included by yeti_lighting.glsl. The engine expands it
// only on devices with storage buffers (SDL3: GpuCaps.StorageBuffers); elsewhere (GL 3.3) it is empty and
// YETI_CLUSTERS stays undefined, so the lit shaders keep the uniform light arrays. The layouts match ClusteredLights.cs
// (the storage slots and the light record): change both together.
//
// The view is cut into a grid of clusters (yetiClusterView.grid: tiles across, tiles up, depth slices); the slices are
// logarithmic in the view depth. A compute pass per camera lists, in each cluster, the point and spot lights whose
// range reaches it. A surface finds its cluster from its world position and loops over that list.
#ifndef YETI_CLUSTERS_GLSL
#define YETI_CLUSTERS_GLSL
#ifndef YETI_V2
#extension GL_ARB_shader_storage_buffer_object : require
#extension GL_ARB_shading_language_420pack : require
#extension GL_ARB_shader_image_load_store : require
#endif
#define YETI_CLUSTERS 1

// One point or spot light, 64 bytes (std430).
struct YetiLight
{
    vec4 posRange;   // xyz world position, w range (m)
    vec4 colorType;  // rgb colour * intensity (display values, as pointColor), w: 0 point, 1 spot
    vec4 dirInner;   // xyz the direction a spot light shines (normalized), w cos(inner half-angle)
    vec4 extra;      // x cos(outer half-angle), y 1 when it casts shadows (M23b B2: ray-traced shadows), zw unused
};

// The view the clusters were built for, written by the build pass at the start of the cells buffer (192 bytes), so the
// lit shaders spend no uniforms on it (SDL3 binds 4 KB of them per stage).
struct YetiClusterView
{
    mat4 viewProj;          // the camera's view-projection the clusters were built with (world to clip)
    ivec4 grid;             // tiles across, tiles up, depth slices, lights per cluster
    vec4 depth;             // x: the first slice's near depth (m), y: slices / ln(far / near), z: heat-map scale (0 off)
    ivec4 shadowLights[6];  // the light index of shadowed spot light i (element i, 0..15) and point light j (16 + j); -1 none
};

#ifdef YETI_V2
// M23 A6c: the engine's v2 programs reach the same buffers through the heap; the draw's record names them.
layout(set = 0, binding = 3, std430) readonly buffer YetiLightsHeap { YetiLight lights[]; } yetiLightsHeap[];
layout(set = 0, binding = 3, std430) readonly buffer YetiClusterCellsHeap { YetiClusterView view; uvec2 cells[]; } yetiClusterCellsHeap[];
layout(set = 0, binding = 3, std430) readonly buffer YetiClusterIndicesHeap { uint indices[]; } yetiClusterIndicesHeap[];
#define yetiLights (yetiLightsHeap[yetiDraw.yetiBuffers[0]].lights)
#define yetiClusterView (yetiClusterCellsHeap[yetiDraw.yetiBuffers[1]].view)
#define yetiClusterCells (yetiClusterCellsHeap[yetiDraw.yetiBuffers[1]].cells)
#define yetiClusterIndices (yetiClusterIndicesHeap[yetiDraw.yetiBuffers[2]].indices)
#else
layout(std430, binding = 13) readonly buffer YetiLights { YetiLight yetiLights[]; };
layout(std430, binding = 14) readonly buffer YetiClusterCells { YetiClusterView yetiClusterView; uvec2 yetiClusterCells[]; }; // per cluster: first index, light count
layout(std430, binding = 15) readonly buffer YetiClusterIndices { uint yetiClusterIndices[]; };

uniform int yetiClustered;  // 1 while the view lights from its clusters (0: the uniform light arrays)
#endif

// The cluster that holds a world position: its first light index and its light count (at most the lights per cluster).
uvec2 yetiClusterAt(vec3 position, vec3 eye, vec3 forward)
{
    vec4 clip = yetiClusterView.viewProj * vec4(position, 1.0);
    vec2 ndc = clip.xy / max(clip.w, 1e-6);
    ivec4 g = yetiClusterView.grid;
    vec4 d = yetiClusterView.depth;
    int x = clamp(int(floor((ndc.x * 0.5 + 0.5) * float(g.x))), 0, g.x - 1);
    int y = clamp(int(floor((ndc.y * 0.5 + 0.5) * float(g.y))), 0, g.y - 1);
    float depth = dot(position - eye, forward);
    int z = depth <= d.x ? 0 : clamp(int(floor(log(depth / d.x) * d.y)), 0, g.z - 1);
    uvec2 cell = yetiClusterCells[(z * g.y + y) * g.x + x];
    return uvec2(cell.x, min(cell.y, uint(max(g.w, 0))));
}

// Whether shadow slot `slot` (spot lights 0..15, point lights 16..23) belongs to light `index`.
bool yetiClusterShadow(int slot, int index)
{
    return yetiClusterView.shadowLights[slot >> 2][slot & 3] == index;
}

// The debug heat map: blue (no light) through green and yellow to red at 1 / yetiClusterView.depth.z lights, white beyond.
vec3 yetiClusterHeat(uint count)
{
    float t = float(count) * yetiClusterView.depth.z;
    if (count == 0u) return vec3(0.02, 0.02, 0.12);
    if (t > 1.0) return vec3(1.0);
    vec3 cold = vec3(0.0, 0.25, 1.0), mid = vec3(0.0, 1.0, 0.2), warm = vec3(1.0, 0.9, 0.0), hot = vec3(1.0, 0.0, 0.0);
    return t < 0.33 ? mix(cold, mid, t / 0.33) : t < 0.66 ? mix(mid, warm, (t - 0.33) / 0.33) : mix(warm, hot, (t - 0.66) / 0.34);
}
#endif
