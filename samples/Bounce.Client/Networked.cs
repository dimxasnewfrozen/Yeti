using Bounce;
using System.Numerics;
using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Net;
using Yeti.Transforms;

/// <summary>Writes this fixed tick's <see cref="BounceInput"/>; the engine sends it to the server at the end of the step.</summary>
sealed class SendInputSystem(InputAction push, InputAction brake, NetInput<BounceInput> input) : GameSystem
{
    protected override void OnUpdate()
    {
        ref var cmd = ref input.Current;
        cmd.Push = push.Vector;
        cmd.Buttons = brake.IsDown ? BounceInput.Brake : (byte)0;
    }
}

/// <summary>Rings the player ball this client owns (<see cref="LocallyOwned"/>).</summary>
sealed class HighlightOwnBallSystem(Draw draw) : QuerySystem<Transform2D, Ball>
{
    protected override void OnAttach() => Query.WithTag<LocallyOwned>();

    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                var pos = chunk.Span1[i].Position; // interpolated by the client in PreUpdate
                var r = chunk.Span2[i].Radius;
                draw.CircleOutline(pos, r + 9, Color.White, 3);
                draw.CircleOutline(pos, r + 5, Color.Gold, 3);
            }
    }
}

/// <summary>Connection state, round trip, traffic and player count, bottom-left. Text is rebuilt 4 times a second.</summary>
sealed class NetHudSystem(NetClient client, Time time, Draw draw, Window window) : QuerySystem<NetOwner>
{
    private const string Help = "WASD/arrows/stick: push your ball (ringed)   Space: brake   (pause/speed: offline only)";
    private static readonly Color Panel = Color.Black.WithAlpha((byte)170);
    private double _nextText;
    private string _status = "";

    protected override void OnUpdate()
    {
        if (time.RealElapsed >= _nextText)
        {
            _nextText = time.RealElapsed + 0.25;
            var s = client.Stats;
            _status = client.State switch
            {
                NetClientState.Connected =>
                    $"Connected as {client.ConnectionId}   RTT {client.Rtt * 1000:0} ms   in {s.BytesInPerSecond / 1024:0.0} KB/s   " +
                    $"out {s.BytesOutPerSecond / 1024:0.0} KB/s   players {Query.Count}   entities {s.ReplicatedEntities}",
                NetClientState.Connecting => "Connecting...",
                _ => $"Disconnected: {client.DisconnectReason ?? "not connected"}",
            };
        }
        var screen = draw.Screen;
        var y = window.Height - 30f;
        screen.Rect(new Vector2(0, y - 36), new Vector2(MathF.Max(draw.MeasureText(Help, 20).X, draw.MeasureText(_status, 20).X) + 20, 66), Panel);
        screen.Text(_status, new Vector2(10, y - 28), 20, client.State == NetClientState.Connected ? Color.Lime : Color.Gold);
        screen.Text(Help, new Vector2(10, y), 20, Color.OffWhite);
    }
}
