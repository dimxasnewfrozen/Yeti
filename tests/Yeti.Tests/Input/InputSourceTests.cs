using System.Numerics;
using Yeti.Input;
using Yeti.Testing;

namespace Yeti.Tests.Input;

/// <summary>Custom input sources and touch state (D-038).</summary>
public class InputSourceTests
{
    private sealed class Stick : IInputSource
    {
        public Vector2 Value;
        public int Reads;
        public Vector2 Read(InputDevices devices)
        {
            Reads++;
            return Value;
        }
    }

    /// <summary>A virtual button: down while any touch is in the left half of a 100-pixel-wide screen.</summary>
    private sealed class LeftHalfTouch : IInputSource
    {
        public Vector2 Read(InputDevices devices)
        {
            foreach (var t in devices.Touches)
                if (t.IsDown && t.Position.X < 50) return Vector2.UnitX;
            return Vector2.Zero;
        }
    }

    [Fact]
    public void Sources_drive_every_kind_of_action_with_the_usual_rules()
    {
        using var test = TestApp.Create();
        var actions = test.Get<InputActions>();
        var source = new Stick();
        var button = actions.Button("b").Bind(source);
        var axis = actions.Axis("a").Bind(source);
        var vector = actions.Vector2("v").Bind(source).BindKeys(Key.A, Key.D, Key.W, Key.S);

        source.Value = new Vector2(0.4f, 0);
        test.Step();
        Assert.False(button.IsDown); // not above 0.5
        Assert.Equal(0.4f, axis.Value); // no deadzone for sources

        source.Value = new Vector2(3, 0);
        test.Step();
        Assert.True(button.WasPressed);
        Assert.Equal(1f, axis.Value); // clamped
        Assert.Equal(Vector2.UnitX, vector.Vector); // length clamped to 1

        source.Value = new Vector2(0.5f, 0);
        test.Input.Press(Key.W);
        test.Step();
        Assert.Equal(1f, vector.Vector.Length(), 5); // summed with the keys, then clamped

        source.Value = new Vector2(float.NaN, 0);
        test.Input.Release(Key.W);
        test.Step();
        Assert.Equal(0f, axis.Value);
        Assert.Equal(Vector2.Zero, vector.Vector); // non-finite input is ignored
        Assert.True(source.Reads >= 4);
    }

    [Fact]
    public void Delegates_bind_to_the_matching_kinds_only()
    {
        using var test = TestApp.Create();
        var actions = test.Get<InputActions>();
        var level = 0f;
        var direction = Vector2.Zero;
        Func<float> readLevel = () => level;
        Func<Vector2> readDirection = () => direction;
        var throttle = actions.Axis("throttle").Bind(readLevel);
        var fire = actions.Button("fire").Bind(readLevel);
        var move = actions.Vector2("move").Bind(readDirection);
        Assert.Throws<InvalidOperationException>(() => actions.Vector2("bad").Bind(readLevel));
        Assert.Throws<InvalidOperationException>(() => actions.Axis("bad2").Bind(readDirection));

        level = -0.7f;
        direction = new Vector2(0, -0.25f);
        test.Step();
        Assert.Equal(-0.7f, throttle.Value);
        Assert.True(throttle.IsDown); // |value| at least 0.5
        Assert.False(fire.IsDown);
        Assert.Equal(direction, move.Vector);
        Assert.False(move.IsDown);
    }

    [Fact]
    public void Reading_sources_allocates_nothing()
    {
        using var test = TestApp.Create();
        var source = new Stick { Value = Vector2.UnitX };
        test.Get<InputActions>().Vector2("v").Bind(source);
        test.Step(10);
        var before = GC.GetAllocatedBytesForCurrentThread();
        test.Step(100);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void A_touch_source_reads_the_devices()
    {
        using var test = TestApp.Create();
        var jump = test.Get<InputActions>().Button("jump").Bind(new LeftHalfTouch());
        test.Input.Touch(1, new Vector2(80, 10));
        test.Step();
        Assert.False(jump.IsDown);
        test.Input.Touch(2, new Vector2(20, 10));
        test.Step();
        Assert.True(jump.WasPressed);
        test.Input.Lift(2);
        test.Step();
        Assert.True(jump.WasReleased); // an ended touch is listed this frame but isn't down
    }

    [Fact]
    public void Touches_go_through_began_stationary_moved_ended_and_are_dropped()
    {
        var devices = new InputDevices();
        devices.SetTouch(1, new Vector2(1, 1));
        devices.SetTouch(1, new Vector2(3, 1)); // moved in its first frame: still Began, delta accumulated
        Assert.True(devices.TryGetTouch(1, out var t));
        Assert.Equal((TouchPhase.Began, new Vector2(2, 0)), (t.Phase, t.Delta));

        devices.BeginFrame();
        devices.TryGetTouch(1, out t);
        Assert.Equal((TouchPhase.Stationary, Vector2.Zero), (t.Phase, t.Delta));
        devices.SetTouch(1, new Vector2(3, 1)); // same place: no change
        devices.TryGetTouch(1, out t);
        Assert.Equal(TouchPhase.Stationary, t.Phase);

        devices.SetTouch(1, new Vector2(3, 5));
        devices.SetTouch(1, new Vector2(3, 6));
        devices.TryGetTouch(1, out t);
        Assert.Equal((TouchPhase.Moved, new Vector2(0, 5)), (t.Phase, t.Delta));

        devices.EndTouch(1);
        devices.SetTouch(1, new Vector2(9, 9)); // an id that ended this frame is ignored until the next
        devices.TryGetTouch(1, out t);
        Assert.Equal((TouchPhase.Ended, new Vector2(3, 6)), (t.Phase, t.Position));
        Assert.False(t.IsDown);

        devices.BeginFrame();
        Assert.False(devices.TryGetTouch(1, out _));
        devices.SetTouch(1, new Vector2(9, 9)); // reported again: a new touch
        devices.TryGetTouch(1, out t);
        Assert.Equal(TouchPhase.Began, t.Phase);
        devices.EndTouch(42); // unknown: ignored
    }

    [Fact]
    public void Many_touches_keep_their_order_and_cancel_together()
    {
        var devices = new InputDevices();
        for (var id = 0; id < 20; id++) devices.SetTouch(id, new Vector2(id, 0));
        Assert.Equal(20, devices.Touches.Length);
        for (var i = 0; i < 20; i++) Assert.Equal(i, devices.Touches[i].Id);

        devices.EndTouch(5, canceled: true);
        devices.TryGetTouch(5, out var t);
        Assert.Equal(TouchPhase.Canceled, t.Phase);

        devices.CancelAllTouches();
        foreach (var touch in devices.Touches) Assert.False(touch.IsDown);
        devices.BeginFrame();
        Assert.Equal(0, devices.Touches.Length);
    }
}
