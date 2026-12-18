using System.Collections;
using System.Numerics;
using System.Reflection;
using Yeti.Scripting;
using Yeti.Transforms;

namespace Yeti.Physics3D.Tests;

/// <summary>Shared helpers for the new Physics3D tests: a headless app stepped one fixed step at a time.</summary>
internal static class Kit3D
{
    public const double Dt = 1.0 / 60;

    /// <summary>Copies every step's events; added after the plugin, so it sees that step's events.</summary>
    public sealed class Recorder(CollisionEvents3D events) : GameSystem
    {
        public readonly List<ContactEvent3D> Begin = [], End = [];
        public readonly List<TriggerEvent3D> Enter = [], Exit = [];
        public readonly List<JointBrokenEvent3D> Broken = [];

        protected override void OnUpdate()
        {
            foreach (var e in events.Begin) Begin.Add(e);
            foreach (var e in events.End) End.Add(e);
            foreach (var e in events.TriggerEnter) Enter.Add(e);
            foreach (var e in events.TriggerExit) Exit.Add(e);
            foreach (var e in events.JointBroken) Broken.Add(e);
        }

        public void Clear()
        {
            Begin.Clear();
            End.Clear();
            Enter.Clear();
            Exit.Clear();
            Broken.Clear();
        }

        public bool Touched(Entity a, Entity b) =>
            Begin.Exists(e => (e.A == a && e.B == b) || (e.A == b && e.B == a));
    }

    public static App NewApp(out Recorder recorder, Physics3DConfig? config = null)
    {
        var app = new App(new AppConfig { FixedHz = 60 });
        app.AddPlugin(new Physics3DPlugin(config));
        recorder = new Recorder(app.Resources.Get<CollisionEvents3D>());
        app.AddSystem(Phase.FixedUpdate, recorder);
        app.Startup();
        return app;
    }

    public static App NewApp(Physics3DConfig? config = null) => NewApp(out _, config);

    public static PhysicsWorld3D Physics(this App app) => app.Resources.Get<PhysicsWorld3D>();

    public static ScriptRunner Scripts(this App app) => app.Resources.Get<ScriptRunner>();

    public static void Step(this App app, int steps = 1)
    {
        var target = app.Time.FixedTick + steps;
        while (app.Time.FixedTick < target) app.Update(Dt);
    }

    public static Entity Body(this App app, Vector3 position, RigidBody3D body, Collider3D collider) =>
        app.World.CreateEntity(new Transform3D(position), body, collider);

    /// <summary>A 40 x 1 x 40 static box whose top is at y = 0.</summary>
    public static Entity Ground(this App app) =>
        app.Body(new Vector3(0, -0.5f, 0), RigidBody3D.Static, Collider3D.Box(new Vector3(40, 1, 40)));

    public static Entity Cube(this App app, Vector3 position) =>
        app.Body(position, RigidBody3D.Dynamic, Collider3D.Box(Vector3.One));

    public static Vector3 Pos(this Entity e) => e.Get<Transform3D>().Position;

    public static Quaternion Rot(this Entity e) => e.Get<Transform3D>().Rotation;

    /// <summary>The signed rotation angle about +Y of a rotation that is (close to) a pure yaw.</summary>
    public static float Yaw(Quaternion q) => MathF.IEEERemainder(2f * MathF.Atan2(q.Y, q.W), MathF.Tau);

    public static void Near(Vector3 expected, Vector3 actual, float tolerance) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual} (tolerance {tolerance})");

    /// <summary>
    /// The joint no-collide refcounts (pair key -> count) inside the Bepu bridge. Private state, read by reflection: the
    /// one thing that must return to empty when the joints that registered pairs go away.
    /// </summary>
    public static IDictionary NoCollide(this App app)
    {
        var state = typeof(PhysicsWorld3D).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(app.Physics())!;
        return (IDictionary)state.GetType().GetField("NoCollide")!.GetValue(state)!;
    }
}
