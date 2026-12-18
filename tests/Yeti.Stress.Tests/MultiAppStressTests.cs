using System.Diagnostics;
using Xunit;
using Yeti.Stress;

namespace Yeti.Stress.Tests;

/// <summary>
/// Several Apps at once in one process (tests do it, and so does a game hosting a server): the engine's process-wide
/// state (type and scene registries, converter and codec caches, physics and navigation backends) must give every App
/// the same, correct results. A fresh process is the real detector for registration races, since a test process has
/// registered most types long before; the in-process run covers the caches that stay shared afterwards.
/// </summary>
public class MultiAppStressTests
{
    private const int Apps = 12;

    [Fact]
    public void Parallel_apps_in_this_process_all_get_the_same_correct_results()
    {
        var results = MultiAppScenario.RunParallel(Apps);
        Assert.All(results, r => Assert.True(r.Error == null, $"App {r.App}: {r.Error}"));
        Assert.Single(results.Select(r => r.Digest).Distinct());
        Assert.Equal(MultiAppScenario.RunOne(0), results[0].Digest); // and the same as an App on its own
    }

    [Fact]
    public async Task Parallel_apps_in_a_fresh_process_register_everything_without_racing()
    {
        // Three fresh processes, so the first-use registrations race three times.
        for (var run = 0; run < 3; run++)
        {
            var host = Path.Combine(AppContext.BaseDirectory, "Yeti.Stress.Host.dll");
            var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(host);
            psi.ArgumentList.Add(Apps.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var process = Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }
            var output = await stdout;
            var errors = await stderr;
            Assert.True(process.ExitCode == 0, $"run {run}: exit {process.ExitCode}\n{errors}\n{output}");
            // One "round app: digest" line per App (the runtime may print other lines first).
            var digests = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(l => l.StartsWith("0 ", StringComparison.Ordinal)).Select(l => l[(l.IndexOf(':') + 1)..].Trim()).ToArray();
            Assert.Equal(Apps, digests.Length);
            Assert.Single(digests.Distinct());
            Assert.Equal(MultiAppScenario.RunOne(0), digests[0]); // the same results as in this process
        }
    }
}
