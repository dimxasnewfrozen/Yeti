using System.Numerics;
using Yeti;
using Yeti.Net;

namespace NetGame;

/// <summary>What the client sends each tick, besides the template's PlayerInput.</summary>
public struct DashInput
{
    public bool Pressed;
}

/// <summary>A ball that is dashing. Replicated, so every player sees it.</summary>
public struct Dash : IComponent
{
    public float Left; // seconds; 0 when not dashing
}

/// <summary>The part of the network contract this file adds. Both sides call it, after GameNet.Configure.</summary>
public static class DashNet
{
    public static void Configure(NetEndpoint net)
    {
        net.Replicate<Dash>();
        net.RegisterInput<DashInput>();
    }
}

/// <summary>Server: a dash triples a ball's speed for a moment. The client only asks; the server decides.</summary>
public sealed class DashSystem(NetEndpoint net) : QuerySystem<Velocity2D, Dash>
{
    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref var dash = ref chunk.Span2[i];
                dash.Left = MathF.Max(0f, dash.Left - Delta);
                if (dash.Left > 0f || !net.TryGetCommand<DashInput>(chunk.Entities[i], out var input) || !input.Pressed) continue;
                ref var velocity = ref chunk.Span1[i].Value;
                if (velocity == Vector2.Zero) continue;
                velocity *= 3f;
                dash.Left = 0.5f;
            }
    }
}
