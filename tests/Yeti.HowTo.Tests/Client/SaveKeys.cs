using Yeti;
using Yeti.Input;

namespace MyGame;

/// <summary>F5 saves, F9 loads. Add it in Program.cs.</summary>
public sealed class SaveKeysPlugin : IPlugin
{
    public void Build(App app)
    {
        var actions = app.Resources.Get<InputActions>();
        var save = actions.Button("save").Bind(Key.F5);
        var load = actions.Button("load").Bind(Key.F9);
        var saves = app.Resources.Get<GameSaves>();
        app.AddSystem(Phase.Update, new Yeti.Systems.ActionSystem(() =>
        {
            if (save.WasPressed) saves.Save();
            if (load.WasPressed) saves.Load();
        }));
    }
}
