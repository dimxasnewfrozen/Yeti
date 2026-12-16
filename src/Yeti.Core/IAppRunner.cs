namespace Yeti;

/// <summary>
/// Drives the main loop. A runner must call <see cref="App.Startup"/> once before the first
/// <see cref="App.Update"/>, and <see cref="App.Shutdown"/> once after the loop ends.
/// </summary>
public interface IAppRunner
{
    /// <summary>Runs the app until it exits.</summary>
    void Run(App app);
}
