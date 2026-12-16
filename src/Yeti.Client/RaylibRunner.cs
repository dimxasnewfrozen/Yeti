using Raylib_cs;

namespace Yeti.Client;

/// <summary>
/// Runs one simulation update and one render per displayed frame. The window exists before
/// <see cref="App.Startup"/>, so startup callbacks can load textures, fonts and shaders.
/// </summary>
public sealed class RaylibRunner(WindowConfig config) : IAppRunner
{
    /// <inheritdoc />
    public void Run(App app)
    {
        var flags = (ConfigFlags)0;
        if (config.Resizable) flags |= ConfigFlags.ResizableWindow;
        if (config.VSync) flags |= ConfigFlags.VSyncHint;
        if (config.Msaa) flags |= ConfigFlags.Msaa4xHint;
        Raylib.SetConfigFlags(flags);
        Raylib.SetTraceLogLevel(TraceLogLevel.Warning);

        Raylib.InitWindow(config.Width, config.Height, config.Title ?? app.Config.Name);
        if (!config.ExitOnEscape) Raylib.SetExitKey(KeyboardKey.Null);
        if (config.TargetFps > 0) Raylib.SetTargetFPS(config.TargetFps);
        Raylib.InitAudioDevice();

        try
        {
            app.Startup();
            while (app.IsRunning && !Raylib.WindowShouldClose())
            {
                app.Update(Raylib.GetFrameTime());

                Raylib.BeginDrawing();
                Raylib.ClearBackground(config.ClearColor);
                app.Render();
                Raylib.EndDrawing();
            }
        }
        finally
        {
            app.Shutdown();
            Raylib.CloseAudioDevice();
            Raylib.CloseWindow();
        }
    }
}
