using Yeti;
using Yeti.Physics3D;
using Yeti.Scenes;
using Yeti.Scripting;

namespace MyGame;

/// <summary>What the player carries: item name to count. A resource, so it survives level changes.</summary>
public sealed class Inventory
{
    public Dictionary<string, int> Items { get; private set; } = [];
    public int Version { get; private set; } // grows on every change, so the HUD knows when to redraw

    public int Count(string item) => Items.GetValueOrDefault(item);

    public void Add(string item, int count = 1)
    {
        Items[item] = Count(item) + count;
        Version++;
    }

    public void Replace(Dictionary<string, int> items) // used when a save is loaded
    {
        Items = new Dictionary<string, int>(items);
        Version++;
    }
}

/// <summary>On a trigger collider: the player who touches it takes the item.</summary>
public sealed class Pickup : Script, IScriptHandler<TriggerEnter3D>
{
    public string Item = "coin"; // shown in the Inspector and saved with the prefab
    public int Count = 1;

    public void OnEvent(in TriggerEnter3D e)
    {
        if (!e.SelfIsTrigger || !e.Other.Has<Player>()) return;
        GetResource<Inventory>().Add(Item, Count);
        // A placed prefab is a link root with the content under it: remove the whole instance.
        var root = Entity.Parent;
        (root.IsAlive && root.Has<SceneLink>() ? root : Entity).DeleteTree();
    }
}

/// <summary>Add it in MyGamePlugin.Build.</summary>
public sealed class ItemsPlugin : IPlugin
{
    public void Build(App app) => app.Resources.GetOrInsert(() => new Inventory());
}
