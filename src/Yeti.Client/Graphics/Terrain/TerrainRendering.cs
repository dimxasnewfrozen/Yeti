namespace Yeti.Graphics;

/// <summary>
/// How clients draw <c>Yeti.Terrains.Terrain</c>s: level of detail and the surface shader. A resource added by
/// <see cref="Client.ClientPlugin"/>; change it at any time.
/// </summary>
/// <remarks>
/// Terrains draw with their own surface shader (built-in <c>terrain.vert</c>/<c>terrain.frag</c>), which includes
/// <c>yeti_vertex.glsl</c> and <c>yeti_lighting.glsl</c>, so they get every light, the directional cascades, spot and
/// point shadows and fog. Each chunk is culled against the camera and every shadow tile on its own.
/// </remarks>
public sealed class TerrainRendering
{
    /// <summary>Draw terrains at all. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// How far, in chunk sizes, chunks keep full detail; each doubling of the distance beyond drops one level. Values
    /// below 1 count as 1, which keeps neighbouring chunks within one level of each other (no cracks). Default 1.5.
    /// </summary>
    public float LodDistance { get; set; } = 1.5f;

    /// <summary>
    /// The coarsest level: level <c>l</c> draws every <c>2^l</c>-th vertex. Also capped by the chunk size (a 32-cell chunk
    /// has levels 0..5). 0 turns LOD off. Default 4.
    /// </summary>
    public int MaxLod { get; set; } = 4;

    /// <summary>
    /// A surface shader replacing the built-in terrain shader (<see cref="Shaders.LoadSurface"/>, with its own
    /// <c>.vert</c>). Start from a copy of the built-in <c>terrain.vert</c>/<c>terrain.frag</c> (in
    /// <c>src/Yeti.Client/Graphics/Shaders</c>): the engine sets the same uniforms. Default: none (the built-in one).
    /// </summary>
    public Shader Shader { get; set; }

    /// <summary>The color of a terrain with no layers. Default light gray.</summary>
    public Color BaseColor { get; set; } = new(170, 170, 160);
}
