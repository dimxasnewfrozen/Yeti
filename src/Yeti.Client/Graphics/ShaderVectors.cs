namespace Yeti.Graphics;

/// <summary>A GLSL <c>ivec4</c> in a parameter block that is copied to the GPU as bytes.</summary>
internal readonly record struct Int4(int X, int Y, int Z, int W);

/// <summary>A GLSL <c>uvec4</c> in a parameter block that is copied to the GPU as bytes.</summary>
internal readonly record struct UInt4(uint X, uint Y, uint Z, uint W);
