using Yeti.Input;
using Yeti.Testing;

// The example from docs/guides/testing.md, compiled and run so the guide stays correct.
namespace Yeti.Tests.Testing.GuideExample
{
    public struct Health : IComponent { public int Value; }
    public struct Poisoned : IComponent { public int DamagePerStep; }

    /// <summary>Poison takes health every fixed step; at zero the entity is deleted.</summary>
    public sealed class PoisonSystem : QuerySystem<Health, Poisoned>
    {
        private readonly List<Entity> _dead = [];

        protected override void OnUpdate()
        {
            foreach (var chunk in Query.Chunks)
            {
                var health = chunk.Span1;
                var poison = chunk.Span2;
                for (var i = 0; i < chunk.Length; i++)
                {
                    health[i].Value -= poison[i].DamagePerStep;
                    if (health[i].Value <= 0) _dead.Add(chunk.Entities[i]);
                }
            }
            foreach (var e in _dead) e.Delete();
            _dead.Clear();
        }
    }

    /// <summary>The game's plugin: the system, plus a "cure" action that removes poison.</summary>
    public sealed class PoisonPlugin : IPlugin
    {
        public void Build(App app)
        {
            app.AddSystem(Phase.FixedUpdate, new PoisonSystem());
            var cure = app.Resources.Get<InputActions>().Button("cure").Bind(Key.C);
            app.AddSystem(Phase.FixedUpdate, new Yeti.Systems.ActionSystem(() =>
            {
                if (!cure.WasPressedFixed) return;
                foreach (var e in WorldAssert.All<Poisoned>(app.World)) e.Remove<Poisoned>();
            }), SystemOrder.BeforePhysics);
        }
    }

    public class PoisonTests
    {
        [Fact]
        public void Poison_kills_after_enough_steps()
        {
            using var test = TestApp.Create(app => app.AddPlugin<PoisonPlugin>());
            test.World.CreateEntity(new Name("Hero"), new Health { Value = 10 }, new Poisoned { DamagePerStep = 3 });

            test.StepFixed(3);
            Assert.Equal(1, test.Find("Hero").Get<Health>().Value);

            test.StepFixed(1);
            test.AssertNone<Health>();
        }

        [Fact]
        public void The_cure_action_stops_the_poison()
        {
            using var test = TestApp.Create(app => app.AddPlugin<PoisonPlugin>());
            test.World.CreateEntity(new Name("Hero"), new Health { Value = 10 }, new Poisoned { DamagePerStep = 3 });

            test.Input.Tap("cure");   // or test.Input.Tap(Key.C)
            test.Step(5);

            Assert.Equal(10, test.Find("Hero").Get<Health>().Value);
            test.AssertNone<Poisoned>();
        }

        [Fact]
        public void A_level_from_json_spawns_and_runs()
        {
            using var test = TestApp.Create(app => app.AddPlugin<PoisonPlugin>());
            test.SpawnScene("""
                { "version": 1, "entities": [
                  { "id": 1, "components": {
                      "Yeti.Name": { "Value": "Slime" },
                      "Yeti.Tests.Testing.GuideExample.Health": { "Value": 2 },
                      "Yeti.Tests.Testing.GuideExample.Poisoned": { "DamagePerStep": 1 } } } ] }
                """);
            test.AssertCount<Health>(1);
            test.StepSeconds(1);
            test.AssertNone<Health>();
            test.Log.AssertNoErrors();
        }
    }
}
