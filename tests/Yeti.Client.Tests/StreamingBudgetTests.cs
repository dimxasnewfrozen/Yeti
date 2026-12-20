using Microsoft.Extensions.Logging;
using Yeti.Backend;
using Yeti.Graphics;
using Yeti.Testing;

namespace Yeti.Client.Tests;

/// <summary>M21: <see cref="TextureStreaming"/>'s budget follows the quality tier unless the game sets one.</summary>
public sealed class StreamingBudgetTests
{
    private static App NewApp(bool tiers)
    {
        var app = new App(new AppConfig { Name = "BudgetTest", SaveStorage = new MemorySaveStorage(), ConfigureLogging = b => b.ClearProviders() });
        if (tiers) app.AddPlugin(new GraphicsSettingsPlugin());
        app.AddPlugin(new ClientPlugin(new WindowConfig { Backend = new NullBackend() }));
        return app;
    }

    [Fact]
    public void The_budget_follows_the_tier_and_a_game_value_wins()
    {
        var app = NewApp(tiers: true);
        var streaming = app.Resources.Get<TextureStreaming>();
        var tiers = app.Resources.Get<QualityTiers>();
        tiers.Set(null);
        Assert.Equal(1L << 30, streaming.EffectiveBudgetBytes); // High, the default tier
        tiers.Set("Low");
        Assert.Equal(256L << 20, streaming.EffectiveBudgetBytes);
        tiers.Set("Medium");
        Assert.Equal(512L << 20, streaming.EffectiveBudgetBytes);
        tiers.Set("Ultra");
        Assert.Equal(2L << 30, streaming.EffectiveBudgetBytes);
        streaming.BudgetBytes = 300L << 20;
        Assert.Equal(300L << 20, streaming.EffectiveBudgetBytes);
    }

    [Fact]
    public void Without_tiers_the_budget_is_the_default()
    {
        var streaming = NewApp(tiers: false).Resources.Get<TextureStreaming>();
        Assert.Null(streaming.BudgetBytes);
        Assert.Equal(TextureStreaming.DefaultBudgetBytes, streaming.EffectiveBudgetBytes);
    }
}
