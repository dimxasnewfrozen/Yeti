using Yeti;
using Yeti.Atmosphere;
using Yeti.Graphics;

namespace MyGame;

/// <summary>Lamps that come on when it gets dark. Add it in Program.cs.</summary>
public sealed class NightLightPlugin : IPlugin
{
    public void Build(App app)
    {
        // With no sun at night, the engine's default light would come on. Turn it off.
        app.Resources.Get<Lighting>().UseDefaultLight = false;
        app.AddSystem(Phase.Update, new NightLightSystem());
    }
}

/// <summary>Dims every point light by day and brings it back at night.</summary>
public sealed class NightLightSystem : QuerySystem<PointLight>
{
    public const float LampIntensity = 3f;

    private Query<TimeOfDay> _clocks = null!;

    protected override void OnAttach() => _clocks = World.Query<TimeOfDay>();

    protected override void OnUpdate()
    {
        if (_clocks.Count == 0) return;
        var hours = 12f;
        foreach (var chunk in _clocks.Chunks)
            foreach (ref readonly var clock in chunk.Span1) hours = clock.Hours;
        // 0 by day, 1 at night, changing over the hours around 6:30 and 18:30.
        var dark = Math.Clamp(MathF.Abs(hours - 12.5f) - 5.5f, 0f, 1f);
        foreach (var chunk in Query.Chunks)
            foreach (ref var lamp in chunk.Span1) lamp.Intensity = LampIntensity * dark;
    }
}
