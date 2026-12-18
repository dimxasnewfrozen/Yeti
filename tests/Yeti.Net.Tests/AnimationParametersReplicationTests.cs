using Yeti.Animation;

namespace Yeti.Net.Tests;

/// <summary>
/// M17 (D-057): <see cref="AnimationParameters"/> is plain fixed data, so the field codec replicates it as is, and a
/// trigger set on the server reaches clients as a growing count.
/// </summary>
public class AnimationParametersReplicationTests
{
    [Fact]
    public void Parameters_set_on_the_server_reach_the_client()
    {
        using var net = new SimNet(seed: 4);
        static void Build(App app) => app.Resources.Get<NetEndpoint>().Replicate<AnimationParameters>();
        var server = net.Server(Build);
        var client = net.ConnectedClient(server, Build);
        var e = server.World.CreateEntity();
        e.SetAnimationFloat("speed", 3.5f);
        e.SetAnimationBool("grounded", true);
        e.AddTag<Replicated>();
        net.WaitFor(() => Proto.TryGet<AnimationParameters>(client, e, out var p) && p.GetFloat("speed") == 3.5f && p.GetBool("grounded"), "spawn");

        e.SetAnimationTrigger("jump");
        e.SetAnimationTrigger("jump");
        e.SetAnimationFloat("speed", 0.25f);
        net.WaitFor(() => Proto.TryGet<AnimationParameters>(client, e, out var p) && p.GetFloat("speed") == 0.25f
                          && p.Slot(p.Find("jump")) is { Type: AnimationParameterType.Trigger, Int: 2 }, "update");
    }
}
