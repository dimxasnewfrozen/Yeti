using Platformer;
using Yeti;
using Yeti.Audio;

/// <summary>
/// The game's sounds and music. Gameplay sounds play on the Sfx bus (which pauses with the game), menu sounds on the UI
/// bus and the two tracks on the Music bus, crossfading between menu and levels.
/// </summary>
internal sealed class GameAudio
{
    public readonly AudioPlayer Player;
    public readonly Sound Jump, Coin, Land, MenuMove, MenuSelect, LevelComplete;
    public readonly Music MenuMusic, LevelMusic;

    public GameAudio(App app)
    {
        Player = app.Resources.Get<AudioPlayer>();
        var sounds = app.Resources.Get<Sounds>();
        var musics = app.Resources.Get<Musics>();
        Jump = sounds.Load("jump.wav");
        Coin = sounds.Load("coin.wav");
        Land = sounds.Load("land.wav");
        MenuMove = sounds.Load("menu_move.wav");
        MenuSelect = sounds.Load("menu_select.wav");
        LevelComplete = sounds.Load("level_complete.wav");
        MenuMusic = musics.Load("music_menu.wav");
        LevelMusic = musics.Load("music_level.wav");

        var events = app.Resources.Get<GameEvents>();
        var score = app.Resources.Get<Score>();
        events.Jumped += () => Player.Play(Jump, 0.7f, bus: AudioBus.Sfx);
        events.Landed += () => Player.Play(Land, 0.8f, bus: AudioBus.Sfx);
        // Each coin in a row rings a little higher.
        events.CoinCollected += _ => Player.Play(Coin, 0.8f, 1f + 0.06f * (score.LevelCollected % 6), bus: AudioBus.Sfx);
        events.GoalReached += () => Player.Play(LevelComplete, 0.9f, bus: AudioBus.Sfx);

        // Footsteps: the run clip's "footstep" frame events (Program.cs), as a quiet, high-pitched landing thud.
        var clips = app.Resources.Get<Yeti.Graphics.SpriteAnimations>();
        app.AddSystem(Phase.PostUpdate, new Yeti.Systems.ActionSystem(() =>
        {
            foreach (ref readonly var e in clips.Events)
                if (e.Name == "footstep") Player.Play(Land, 0.25f, 1.7f, bus: AudioBus.Sfx);
        }));
    }

    public void Ui(Sound sound) => Player.Play(sound, 0.7f, bus: AudioBus.UI);

    /// <summary>Starts <paramref name="music"/>, crossfading from whatever plays; nothing if it already plays.</summary>
    public void MusicTo(Music music)
    {
        if (Player.CurrentMusic == music) return;
        if (Player.IsMusicPlaying) Player.CrossfadeTo(music, 1.5f);
        else Player.PlayMusic(music, loop: true, fadeIn: 1f);
    }
}
