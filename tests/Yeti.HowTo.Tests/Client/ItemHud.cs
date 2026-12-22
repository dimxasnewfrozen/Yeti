using System.Numerics;
using Yeti;
using Yeti.Scenes;
using Yeti.UI;

namespace MyGame;

/// <summary>The coin counter in the top-right corner. Add it in Program.cs.</summary>
public sealed class ItemHudPlugin : IPlugin
{
    public void Build(App app) => app.AddSystem(Phase.Update, new ItemHudSystem(app.Resources.Get<Inventory>()));
}

public sealed class ItemHudSystem(Inventory inventory) : GameSystem
{
    private Entity _label;
    private int _shown = -1;

    protected override void OnAttach()
    {
        var canvas = World.CreateEntity(new UiCanvas());
        canvas.AddTag<Persistent>(); // survives level changes
        var panel = World.CreateEntity(UiRect.TopRight(new Vector2(-16, 16), new Vector2(180, 44)), new UiPanel(new Color(0, 0, 0, 140)));
        _label = World.CreateEntity(UiRect.Stretch(), new UiText("", 26) { Color = Color.Gold });
        panel.AddChild(_label);
        canvas.AddChild(panel);
    }

    protected override void OnUpdate()
    {
        if (inventory.Version == _shown) return; // build the text only when it changed
        _shown = inventory.Version;
        _label.Get<UiText>().Text = $"Coins: {inventory.Count("coin")}";
    }
}
