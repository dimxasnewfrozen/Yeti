using Yeti;

namespace MyGame;

/// <summary>The reader's plugin after every how-to (the 3D template's, with a line per page).</summary>
public sealed class MyGamePlugin : IPlugin
{
    public void Build(App app)
    {
        app.AddPlugin<PlayerPlugin>();
        app.AddPlugin<EnemyPlugin>();
        app.AddPlugin<HealthPlugin>();
        app.AddPlugin<ItemsPlugin>();
        app.AddPlugin<SavesPlugin>();
        app.AddPlugin<CharacterAnimationPlugin>();
        app.AddPlugin<DayClockPlugin>();
    }
}

/// <summary>The template's names.</summary>
public static class GameInfo
{
    public const string StartupScene = "main.scene.json";
}
