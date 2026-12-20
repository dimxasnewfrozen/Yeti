namespace Yeti.Graphics;

/// <summary>
/// The GPU particle simulation's settings (M22 S6, D-076): <see cref="Particles.Gpu"/>. Emitters opt in with
/// <see cref="ParticleEmitter.Simulation"/>; everything here is shared by all of them. Change it at any time from the
/// main thread; a new <see cref="Capacity"/> takes effect at the next frame and drops the GPU's live particles.
/// </summary>
public sealed class GpuParticleSettings
{
    /// <summary>The default <see cref="Capacity"/>: 1,000,000 particles (about 80 MB of GPU memory).</summary>
    public const int DefaultCapacity = 1_000_000;

    /// <summary>
    /// The largest <see cref="Capacity"/>: 2,500,000. Vulkan guarantees storage buffers of 128 MiB only, and a particle
    /// takes 48 bytes.
    /// </summary>
    public const int MaxCapacity = 2_500_000;

    /// <summary>The most GPU emitters at once (the draw keys hold the emitter in 8 bits): 256.</summary>
    public const int MaxEmitterSlots = 256;

    /// <summary>
    /// The most point lights, and the most spot lights, that light one <see cref="ParticleLighting.Lit"/> GPU emitter
    /// (they are vertex-shader uniforms): 8. <see cref="Particles.MaxLightsPerEmitter"/> applies below it. Directional
    /// lights: the first 4.
    /// </summary>
    public const int MaxLightsPerEmitter = 8;

    private int _capacity = DefaultCapacity;
    private int _maxEmitters = MaxEmitterSlots;

    /// <summary>
    /// How many particles all GPU emitters hold together: the size of the GPU pool, allocated when the first GPU emitter
    /// runs. Capped by the quality tier (<see cref="RenderQuality.MaxGpuParticles"/>); with 0 after the cap, GPU emitters
    /// run on the CPU. Default <see cref="DefaultCapacity"/>. When the pool is full, new particles are dropped.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative or above <see cref="MaxCapacity"/>.</exception>
    public int Capacity
    {
        get => _capacity;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxCapacity);
            _capacity = value;
        }
    }

    /// <summary>
    /// How many emitters may simulate on the GPU at once; later ones run on the CPU. Default and maximum
    /// <see cref="MaxEmitterSlots"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside 1..<see cref="MaxEmitterSlots"/>.</exception>
    public int MaxEmitters
    {
        get => _maxEmitters;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxEmitterSlots);
            _maxEmitters = value;
        }
    }

    /// <summary>
    /// Whether alpha-blended GPU emitters draw back to front, as the CPU path's do: a bitonic sort in compute for each
    /// camera, over every GPU particle (a few milliseconds per million). Additive emitters never need it. Default true.
    /// </summary>
    public bool SortAlpha { get; set; } = true;

    /// <summary>
    /// Whether a window camera without post-processing draws through a framebuffer whose depth is a texture while an
    /// emitter uses <see cref="ParticleEmitter.Collision"/>, so the particles can collide with it (the window's own depth
    /// can't be read). As <see cref="Decals.WindowCamerasUsePostBuffer"/> does for decals. Default true.
    /// </summary>
    public bool WindowCamerasUsePostBuffer { get; set; } = true;
}

/// <summary>
/// What the GPU particle simulation did in the last frame (<see cref="Particles.GpuStats"/>). Nothing is read back from
/// the GPU (D-076: no readback in the frame), so the live count is the CPU's estimate: every particle spawned within its
/// emitter's longest lifetime, an upper bound (particles killed by collisions or a full pool still count).
/// </summary>
/// <param name="Active">Whether GPU simulation is available (compute on the device and a non-zero capacity).</param>
/// <param name="Capacity">The GPU pool's size after the quality cap.</param>
/// <param name="Emitters">Emitters simulating on the GPU.</param>
/// <param name="EstimatedAlive">The estimated live particles of every GPU emitter together.</param>
/// <param name="Spawned">Particles sent to the GPU to spawn in the last simulated frame.</param>
/// <param name="ComputePasses">Compute passes recorded in the last frame (simulation and sorting).</param>
public readonly record struct GpuParticleStats(bool Active, int Capacity, int Emitters, int EstimatedAlive, int Spawned, int ComputePasses);
