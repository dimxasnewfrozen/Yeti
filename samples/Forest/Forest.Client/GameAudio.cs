using Forest;
using Microsoft.Extensions.Logging;
using Yeti;
using Yeti.Audio;
using Yeti.Graphics;
using Yeti.Physics3D;
using Yeti.Surfaces;
using Yeti.Transforms;

/// <summary>
/// The game's sounds. The ambience zones are data in the level and prefabs (the forest's wind and birds, the hut's
/// quiet room and reverb, the campfire's crackle); this adds footsteps by surface material (grass, dirt, rock and snow
/// from the terrain's layers, wood from the hut floor's <see cref="ColliderSurface"/>), punches and hits.
/// </summary>
internal static class GameAudio
{
    public static void Add(App app, ClientState state)
    {
        app.AddSystem(Phase.Update, new FootstepSoundSystem(app.Resources.Get<ForestGame>(), app.Resources.Get<PhysicsWorld3D>(), app.Resources.Get<CombatFeed>()),
            SystemOrder.Late + 30);
    }
}

/// <summary>
/// The player's <c>footstep</c> animation events, each a sound chosen by what's under the foot
/// (<see cref="PhysicsWorld3D.SurfaceAt"/>: the terrain's most-weighted layer, or a collider's surface); and a thud for
/// every landed hit. Which sound, how loud: game code.
/// </summary>
internal sealed class FootstepSoundSystem(ForestGame game, PhysicsWorld3D physics, CombatFeed feed) : GameSystem
{
    private SurfaceMap<Sound[]>? _steps;
    private Sound _hit, _swing;
    private uint _rng = 1;
    private long _seen;

    /// <summary>Footsteps played so far, by material (the smoke flow logs them).</summary>
    public readonly Dictionary<ushort, int> Played = [];

    protected override void OnAttach() => Resources.Insert(this);

    protected override void OnUpdate()
    {
        var audio = Resources.Get<AudioPlayer>();
        if (_steps == null)
        {
            var sounds = Resources.Get<Sounds>();
            try
            {
                Sound Load(string name) => sounds.Load("sounds/" + name);
                _steps = new SurfaceMap<Sound[]>(fallback: [Load("step-dirt.wav")])
                {
                    [ForestSurfaces.Grass] = [Load("step-grass.wav")],
                    [ForestSurfaces.Dirt] = [Load("step-dirt.wav")],
                    [ForestSurfaces.Rock] = [Load("step-rock.wav")],
                    [ForestSurfaces.Snow] = [Load("step-snow.wav")],
                    [ForestSurfaces.Wood] = [Load("step-wood.wav")],
                };
                (_hit, _swing) = (Load("hit.wav"), Load("swing.wav"));
            }
            catch (Exception e) when (e is FileNotFoundException or InvalidDataException)
            {
                App.Log.LogWarning("Forest: no sounds ({Message})", e.Message);
                _steps = new SurfaceMap<Sound[]>([]);
            }
        }
        foreach (ref readonly var e in Resources.Get<Animators>().Events)
        {
            if (e.Entity != game.Player || !e.Entity.IsAlive) continue;
            if (e.Name == "hitbox_on:fist")
            {
                audio.Play(_swing, volume: 0.4f, pitch: 1f + Jitter() * 0.1f);
                continue;
            }
            if (e.Name != "footstep") continue;
            var foot = e.Entity.WorldPosition() + new System.Numerics.Vector3(0, 0.2f, 0);
            var surface = physics.SurfaceAt(foot, probe: 0.6f, mask: ~ForestPlugin.CharacterCategory);
            Played[surface.Id] = Played.GetValueOrDefault(surface.Id) + 1;
            var set = _steps[surface];
            if (set.Length > 0) audio.Play(set[0], volume: 0.45f, pitch: 1f + Jitter() * 0.08f);
        }
        for (; _seen < feed.Count; _seen++)
            if (feed.TryGet(_seen, out var hit)) audio.Play(_hit, volume: hit.Critical ? 0.9f : 0.6f, pitch: hit.Critical ? 0.8f : 1f + Jitter() * 0.1f);
    }

    private float Jitter()
    {
        _rng = _rng * 1664525u + 1013904223u;
        return (_rng >> 8) / (float)(1 << 24) * 2f - 1f;
    }
}
