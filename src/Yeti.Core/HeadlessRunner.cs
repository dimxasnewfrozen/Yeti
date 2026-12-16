using System.Diagnostics;

namespace Yeti;

/// <summary>
/// Runs the app without a window at <see cref="AppConfig.HeadlessTickHz"/>. Used for
/// dedicated servers and tools. Ctrl+C requests a clean exit.
/// </summary>
public sealed class HeadlessRunner : IAppRunner
{
    /// <inheritdoc />
    public void Run(App app)
    {
        var tickSeconds = 1.0 / app.Config.HeadlessTickHz;

        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            app.RequestExit();
        };
        Console.CancelKeyPress += onCancel;

        try
        {
            app.Startup();
            var clock = Stopwatch.StartNew();
            var last = 0.0;
            var deadline = 0.0;

            while (app.IsRunning)
            {
                var now = clock.Elapsed.TotalSeconds;
                app.Update(now - last);
                last = now;

                // Pace by absolute deadlines so coarse OS sleeps (~15 ms on Windows) average out
                // instead of accumulating drift. Resync if we fall far behind.
                deadline += tickSeconds;
                if (clock.Elapsed.TotalSeconds - deadline > tickSeconds * 5)
                    deadline = clock.Elapsed.TotalSeconds;

                double remaining;
                while (app.IsRunning && (remaining = deadline - clock.Elapsed.TotalSeconds) > 0)
                {
                    if (remaining > 0.002) Thread.Sleep(1);
                    else Thread.SpinWait(64);
                }
            }
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            app.Shutdown();
        }
    }
}
