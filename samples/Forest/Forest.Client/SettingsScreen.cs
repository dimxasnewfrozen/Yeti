using Yeti;
using Yeti.Localization;
using Yeti.UI;
using Yeti.UI.Settings;

/// <summary>
/// The settings screen behind the pause menu's Settings button (M21): Yeti's plain settings layout, restyled in the
/// menu's colours and given a Back button, bound by <see cref="SettingsMenus"/>. The binder only fills the named
/// elements, so the look stays the game's: a game can just as well lay out its own entities with the same names.
/// </summary>
internal static class SettingsScreen
{
    public static (Entity Root, Entity Back, SettingsMenuBinder Binder) Build(App app, Entity canvas)
    {
        app.Resources.TryGet<Localizer>(out var loc);
        var world = app.World;
        var root = SettingsMenuLayout.Create(world, ["Master", "Music", "Sfx"], loc);
        root.Get<UiPanel>().Color = new Color(16, 18, 26, 245);
        // The Back button joins Apply, Revert and Defaults; the game closes the screen itself.
        var apply = Find(root, "apply");
        var back = world.CreateEntity(UiRect.Sized(new System.Numerics.Vector2(140, 32)), new UiButton(), new UiText("", 20) { Key = "settings.back" },
            new UiLayoutElement { PreferredSize = new System.Numerics.Vector2(140, 32) });
        apply.Parent.AddChild(back);
        canvas.AddChild(root);
        root.AddTag<UiHidden>();
        return (root, back, app.Resources.Get<SettingsMenus>().Bind(root));
    }

    private static Entity Find(Entity root, string name)
    {
        foreach (var child in root.Children)
        {
            if (child.TryGet<Name>(out var n) && n.Value == name) return child;
            if (Find(child, name) is { IsAlive: true } found) return found;
        }
        return default;
    }
}
