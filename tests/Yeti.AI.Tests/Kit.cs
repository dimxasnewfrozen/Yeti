using System.Globalization;
using System.Numerics;

namespace Yeti.AI.Tests;

/// <summary>Records what test behaviours did, in order.</summary>
public sealed class JournalLog
{
    public readonly List<string> Lines = [];
    public void Add(string line) => Lines.Add(line);
    public override string ToString() => string.Join(", ", Lines);
}

/// <summary>
/// A test action: returns <see cref="Result"/> after <see cref="Ticks"/> ticks of Running, and logs enter/tick/exit
/// with its <see cref="Tag"/> into the shared journal (<see cref="Kit.Journal"/>).
/// </summary>
public sealed class Probe : IBehaviourAction
{
    public string Tag = "?";
    public int Ticks;
    public BtStatus Result = BtStatus.Success;
    private int _ticked;

    public void OnEnter(AIContext context)
    {
        _ticked = 0;
        Kit.Journal.Add("enter " + Tag);
    }

    public BtStatus OnTick(AIContext context)
    {
        Kit.Journal.Add("tick " + Tag);
        return ++_ticked > Ticks ? Result : BtStatus.Running;
    }

    public void OnExit(AIContext context, ExitReason reason) => Kit.Journal.Add($"exit {Tag} {reason}");
}

/// <summary>A test condition: the bool blackboard key <see cref="Key"/>.</summary>
public sealed class Flag : ICondition
{
    public BlackboardKeyRef Key;
    public bool Evaluate(AIContext context) => context.Blackboard.IsSet(Key) && context.Blackboard.GetBool(Key);
}

/// <summary>A test action with every parameter type.</summary>
public sealed class Typed : IBehaviourAction
{
    public enum Mode { Slow, Fast }

    public bool B;
    public int I = 7;
    public float F = 1.5f;
    public double D;
    public string? S;
    public Mode M;
    public Vector2 V2;
    public Vector3 V3;
    public BlackboardKeyRef K;

    public static Typed? Last;

    public BtStatus OnTick(AIContext context)
    {
        Last = this;
        return BtStatus.Success;
    }
}

/// <summary>A test utility input: the float key <see cref="Key"/> times <see cref="Scale"/>.</summary>
public sealed class Reading : IUtilityInput
{
    public BlackboardKeyRef Key;
    public float Scale = 1f;
    public float Evaluate(AIContext context) => context.Blackboard.IsSet(Key) ? context.Blackboard.GetFloat(Key) * Scale : 0f;
}

/// <summary>A test mover: arrives after <see cref="TicksToArrive"/> moves, records requests and stops.</summary>
public sealed class FakeMover : IMover
{
    public int TicksToArrive = 3;
    public bool Fail;
    public readonly List<Vector3> Destinations = [];
    public int Stops;
    private int _moves;

    public MoveStatus Move(Entity agent, in MoveRequest request)
    {
        Destinations.Add(request.Destination);
        if (Fail) return MoveStatus.Failed;
        return ++_moves >= TicksToArrive ? MoveStatus.Arrived : MoveStatus.Moving;
    }

    public void Stop(Entity agent)
    {
        Stops++;
        _moves = 0;
    }
}

internal static class Kit
{
    [ThreadStatic] private static JournalLog? _journal;

    /// <summary>The current test thread's journal (tests run in parallel).</summary>
    public static JournalLog Journal => _journal ??= new JournalLog();

    public static JournalLog NewJournal() => _journal = new JournalLog();

    public static BehaviourRegistry Registry()
    {
        var r = new BehaviourRegistry();
        r.RegisterAction<Probe>("Probe");
        r.RegisterAction<Typed>("Typed");
        r.RegisterCondition<Flag>("Flag");
        r.RegisterInput<Reading>("Reading");
        return r;
    }

    public static BtNode Probe(string id, int ticks = 0, BtStatus result = BtStatus.Success) => new(id, BtNodeKind.Action)
    {
        Name = "Probe",
        Params = [new("Tag", id), new("Ticks", ticks.ToString(CultureInfo.InvariantCulture)), new("Result", result.ToString())],
    };

    public static BehaviourTree Tree(string root, BlackboardKeyDef[]? keys, params BtNode[] nodes) => new() { Root = root, Keys = keys, Nodes = nodes };

    /// <summary>A standalone instance of <paramref name="tree"/> (fresh journal, seed 1).</summary>
    public static BehaviourTreeInstance Run(BehaviourTree tree, ulong seed = 1, Blackboard? blackboard = null)
    {
        NewJournal();
        var instance = new BehaviourTreeInstance(tree, new AIContext(default, blackboard ?? new Blackboard(), seed), Registry());
        Assert.True(instance.IsValid, string.Join("\n", instance.Errors));
        return instance;
    }
}

/// <summary>Collects formatted log messages.</summary>
public sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
{
    public readonly List<string> Messages = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Messages.Add(formatter(state, exception));
}
