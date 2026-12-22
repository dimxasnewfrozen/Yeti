using Yeti;
using Yeti.Graphics;
using Yeti.UI;

namespace MyGame;

/// <summary>Floating damage numbers, and a flash on whoever was hit. Add it in Program.cs.</summary>
public sealed class HitReactionPlugin : IPlugin
{
    public void Build(App app) =>
        app.AddSystem(Phase.Update, new HitReactionSystem(app.Resources.Get<Queue<Damaged>>(), app.Resources.Get<FloatingText>()));
}

public sealed class HitReactionSystem(Queue<Damaged> effects, FloatingText floating) : QuerySystem<Health>
{
    private readonly FloatingTextStyle _normal = new() { Color = new Color(255, 230, 120), Size = 28 };
    private readonly FloatingTextStyle _final = new() { Color = new Color(255, 90, 60), Size = 42, PopScale = 1.8f };

    protected override void OnUpdate()
    {
        while (effects.TryDequeue(out var hit)) floating.Spawn(hit.Point, (int)hit.Amount, hit.Killed ? _final : _normal);

        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var hurt = chunk.Span1[i].HurtFor > 0f;
                foreach (var child in chunk.Entities[i].Children)
                    if (child.Has<MeshRenderer>()) child.Get<MeshRenderer>().Material.EmissiveColor = hurt ? Color.White : Color.Black;
            }
    }
}
