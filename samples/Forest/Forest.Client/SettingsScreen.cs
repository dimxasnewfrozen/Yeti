using Yeti;
using Yeti.Input;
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
        var world = app.World;
        // The binding rows' names: string-table keys (action.* in assets/strings), so they follow the language.
        var actions = app.Resources.Get<InputActions>();
        foreach (var action in actions.All)
            if (action.Name.StartsWith("forest.", StringComparison.Ordinal)) action.DisplayName = "action." + action.Name["forest.".Length..];
        // The app overload adds the Graphics API choice, since Program registers the sdl3 backend too.
        var root = SettingsMenuLayout.Create(app, ["Master", "Music", "Sfx"]);
        root.Get<UiPanel>().Color = new Color(16, 18, 26, 245);
        // The Back button joins Apply, Revert and Defaults; the game closes the screen itself.
        var apply = Find(root, "apply");
        var back = world.CreateEntity(UiRect.Sized(new System.Numerics.Vector2(150, 36)), new UiButton(), new UiText("", 20) { Key = "settings.back" },
            new UiLayoutElement { PreferredSize = new System.Numerics.Vector2(150, 36) });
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
