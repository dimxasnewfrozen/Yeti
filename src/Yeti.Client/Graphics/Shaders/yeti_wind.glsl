// Yeti hierarchical wind (M24, D-078): trunk sway, branch bend and leaf flutter with gusts that travel across the world,
// for the v2 programs (lit.vert, shadow.vert, foliage.vert), from the draw record's yetiWind* members. WindMath.Offset is
// the same math in C#. Include it after yeti_vertex.glsl (which declares the draw record, its members as macros) in a
// YETI_V2 compile. Its parameters and locals are all yw-prefixed: a program's record members are macros (a user shader's
// "uniform float time" becomes "#define time ..."), so plain names could be rewritten.
//
//   yetiWind:         xy the direction on XZ (unit), z the strength, w the time (s)
//   yetiWindGust:     x gust strength, y 1 / gust scale (1/m), z gust speed (m/s), w seconds since last frame's wind (0: none)
//   yetiWindWave:     x trunk, y branch, z flutter angular frequency (rad/s)
//   yetiWindResponse: x trunk, y branch, z flutter (m at strength 1), w trunk height (object m; negative: vertex-colour
//                     weights, R flutter mask, G branch phase, B branch stiffness, A trunk weight); all zero: no wind
#ifndef YETI_WIND_GLSL
#define YETI_WIND_GLSL

float yetiWindHash(ivec2 ywC)
{
    uint ywH = (uint(ywC.x) * 0x8da6b343u) ^ (uint(ywC.y) * 0xd8163841u);
    ywH = (ywH ^ (ywH >> 15)) * 0x2c1b3c6du;
    ywH ^= ywH >> 12;
    return float(ywH & 0xffffu) / 65535.0;
}

float yetiWindNoise(vec2 ywP)
{
    vec2 ywF = floor(ywP);
    ivec2 ywC = ivec2(ywF);
    vec2 ywT = ywP - ywF;
    ywT = ywT * ywT * (3.0 - 2.0 * ywT);
    float ywA = mix(yetiWindHash(ywC), yetiWindHash(ywC + ivec2(1, 0)), ywT.x);
    float ywB = mix(yetiWindHash(ywC + ivec2(0, 1)), yetiWindHash(ywC + ivec2(1, 1)), ywT.x);
    return mix(ywA, ywB, ywT.y);
}

// The gust (0..1) at world xz: two octaves of noise scrolling along the wind, shaped into patches.
float yetiWindGustAt(vec2 ywXz, float ywTime)
{
    vec2 ywP = (ywXz - yetiWind.xy * (ywTime * yetiWindGust.z)) * yetiWindGust.y;
    float ywN = yetiWindNoise(ywP) * 0.65 + yetiWindNoise(ywP * 2.03 + vec2(17.3, 5.1)) * 0.35;
    return smoothstep(0.3, 0.8, ywN);
}

// The world displacement (m) of a vertex at object-space position with vertex colour color, on an object standing at
// world pivot, at time (s).
vec3 yetiWindOffset(vec3 ywPosition, vec4 ywColor, vec3 ywPivot, float ywTime)
{
    vec4 ywResponse = yetiWindResponse;
    vec4 ywWind = yetiWind;
    vec4 ywWave = yetiWindWave;
    float ywHeight = abs(ywResponse.w);
    bool ywPainted = ywResponse.w < 0.0;
    float ywH = clamp(ywPosition.y / max(ywHeight, 0.01), 0.0, 1.0);
    float ywTrunkWeight = ywPainted ? ywColor.a : ywH * ywH;
    float ywBranchWeight = ywPainted ? 1.0 - ywColor.b : ywH;
    float ywFlutterWeight = ywPainted ? ywColor.r : ywH;
    float ywBranchPhase = ywPainted ? ywColor.g : fract(dot(ywPosition, vec3(0.37, 0.71, 0.53)));
    vec2 ywDirection = ywWind.xy;
    float ywPivotPhase = ywPivot.x * 0.173 + ywPivot.z * 0.297;
    float ywAmount = ywWind.z + yetiWindGust.x * yetiWindGustAt(ywPivot.xz, ywTime);

    // The trunk leans along the wind and sways around the lean, with a little sway across it.
    float ywSway = sin(ywTime * ywWave.x + ywPivotPhase);
    float ywAcross = sin(ywTime * ywWave.x * 1.37 + ywPivotPhase * 2.1);
    vec2 ywTrunk = (ywDirection * (0.6 + 0.4 * ywSway) + vec2(-ywDirection.y, ywDirection.x) * (0.15 * ywAcross)) * (ywAmount * ywResponse.x * ywTrunkWeight);

    // A branch bends along the wind and up, each at its own phase.
    float ywPhase = ywBranchPhase * 6.2831853 + ywPivotPhase;
    float ywBend = 0.5 + 0.5 * sin(ywTime * ywWave.y + ywPhase);
    vec3 ywBranch = vec3(ywDirection.x, 0.3, ywDirection.y) * (ywBend * ywAmount * ywResponse.y * ywBranchWeight);

    // A leaf flutters up and down, fast.
    float ywFlutter = sin(ywTime * ywWave.z + ywPhase * 3.0 + dot(ywPosition, vec3(1.7, 2.3, 1.9)));
    vec3 ywLeaf = vec3(ywDirection.x * 0.4, 1.0, ywDirection.y * 0.4) * (ywFlutter * ywAmount * ywResponse.z * ywFlutterWeight);

    vec3 ywOffset = vec3(ywTrunk.x, 0.0, ywTrunk.y) + ywBranch + ywLeaf;
    float ywLean = max(ywPosition.y, 0.05);
    ywOffset.y -= min(dot(ywTrunk, ywTrunk) / (2.0 * ywLean), ywLean * 0.9);
    return ywOffset;
}

// Whether the draw moves in the wind (a response and some wind).
bool yetiWindOn()
{
    return yetiWindResponse != vec4(0.0) && (yetiWind.z > 0.0 || yetiWindGust.x > 0.0);
}

#endif
