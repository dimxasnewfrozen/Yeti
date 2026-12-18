using Yeti.Stress;

// Runs the multi-App scenario in this (fresh) process: `Yeti.Stress.Host [apps] [rounds]`. Prints one digest line per
// App and exits 0 if every App finished with the same, correct digest; 1 otherwise (the reasons on stderr).
// Load the engine's assemblies before the stress components' (see Yeti.Stress.Components), in this order.
MultiAppScenario.LoadAssemblies();
var apps = args.Length > 0 ? int.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture) : 12;
var rounds = args.Length > 1 ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 1;
var failed = false;
for (var round = 0; round < rounds; round++)
{
    var results = MultiAppScenario.RunParallel(apps);
    foreach (var r in results)
    {
        Console.WriteLine($"{round} {r.App}: {r.Digest}");
        if (r.Error != null)
        {
            Console.Error.WriteLine($"App {r.App}: {r.Error}");
            failed = true;
        }
    }
    if (results.Select(r => r.Digest).Distinct().Count() != 1)
    {
        Console.Error.WriteLine("The Apps disagree.");
        failed = true;
    }
}
return failed ? 1 : 0;
