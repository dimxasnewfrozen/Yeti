using Yeti;
using Yeti.Client;

namespace MyGame;

/// <summary>The lines the guides add to the template's Program.cs.</summary>
internal static class ProgramLines
{
    public static App Build() => new App(new AppConfig { Name = "MyGame" })
        .AddPlugin(new ClientPlugin(new WindowConfig { Width = 1280, Height = 720 }))
        .AddPlugin<MyGamePlugin>()
        .AddPlugin<PlayerCameraPlugin>()
        .AddPlugin<HitReactionPlugin>()
        .AddPlugin<ItemHudPlugin>()
        .AddPlugin<MenuPlugin>()
        .AddPlugin<SaveKeysPlugin>()
        .AddPlugin<ForestPlugin>()
        .AddPlugin<NightLightPlugin>()
        .AddPlugin<CostProbePlugin>();
}
