using System.Numerics;
using Bounce;
using Yeti;
using Yeti.Graphics;
using Yeti.Input;
using Yeti.Net;
using Yeti.Transforms;

/// <summary>
/// Writes this fixed tick's <see cref="BounceInput"/>; the engine sends it to the server at the end of the step.
/// With <paramref name="bot"/> it steers in a slow circle instead (smoke runs exercise prediction under motion).
/// </summary>
internal sealed class SendInputSystem(InputAction push, InputAction brake, NetInput<BounceInput> input, bool bot = false) : GameSystem
{
    protected override void OnUpdate()
    {
        ref var cmd = ref input.Current;
        var angle = App.Time.FixedTick * 0.02f; // from the tick, not the clock: replays see the same command anyway
        cmd.Push = bot ? new Vector2(MathF.Cos(angle), MathF.Sin(angle)) : push.Vector;
        cmd.Buttons = brake.IsDown ? BounceInput.Brake : (byte)0;
    }
}

/// <summary>
/// Rings the player ball this client owns (<see cref="LocallyOwned"/>), where it is drawn: its <see cref="RenderMatrix"/>,
/// which includes render interpolation and any fading prediction correction.
/// </summary>
internal sealed class HighlightOwnBallSystem(Draw draw) : QuerySystem<RenderMatrix, Ball>
{
    protected override void OnAttach() => Query.WithTag<LocallyOwned>();

    protected override void OnUpdate()
    {
        foreach (var chunk in Query.Chunks)
            for (var i = 0; i < chunk.Length; i++)
            {
                ref readonly var m = ref chunk.Span1[i].Value;
                var pos = new Vector2(m.M41, m.M42);
                var r = chunk.Span2[i].Radius;
                draw.CircleOutline(pos, r + 9, Color.White, 3);
                draw.CircleOutline(pos, r + 5, Color.Gold, 3);
            }
    }
}

/// <summary>Connection state, round trip, traffic and player count, bottom-left. Text is rebuilt 4 times a second.</summary>
internal sealed class NetHudSystem(NetClient client, Time time, Draw draw, Window window) : QuerySystem<NetOwner>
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
                    $"out {s.BytesOutPerSecond / 1024:0.0} KB/s   players {Query.Count}   entities {s.ReplicatedEntities}" +
                    (client.AcknowledgedInputTick > 0
                        ? $"   predict +{time.FixedTick - client.AcknowledgedInputTick} ticks, {s.PredictionCorrectionsPerSecond:0.#} fixes/s"
                        : ""),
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

/// <summary>Host mode: listening port, players, remote clients and upload rate, bottom-left. Text is rebuilt 4 times a second.</summary>
internal sealed class HostHudSystem(NetServer server, Time time, Draw draw, Window window) : QuerySystem<NetOwner>
{
    private const string Help = "Hosting: WASD/arrows/stick push your ball (ringed)   Space: brake   others: --connect to this machine";
    private static readonly Color Panel = Color.Black.WithAlpha((byte)170);
    private double _nextText;
    private string _status = "";

    protected override void OnUpdate()
    {
        if (time.RealElapsed >= _nextText)
        {
            _nextText = time.RealElapsed + 0.25;
            var s = server.Stats;
            _status = server.IsRunning
                ? $"Host on port {server.Port} as {server.LocalConnection}   players {Query.Count}   remote clients {server.ConnectionCount - (server.LocalConnection.IsClient ? 1 : 0)}   " +
                  $"out {s.BytesOutPerSecond / 1024:0.0} KB/s   in {s.BytesInPerSecond / 1024:0.0} KB/s"
                : "Starting...";
        }
        var screen = draw.Screen;
        var y = window.Height - 30f;
        screen.Rect(new Vector2(0, y - 36), new Vector2(MathF.Max(draw.MeasureText(Help, 20).X, draw.MeasureText(_status, 20).X) + 20, 66), Panel);
        screen.Text(_status, new Vector2(10, y - 28), 20, Color.Lime);
        screen.Text(Help, new Vector2(10, y), 20, Color.OffWhite);
    }
}
