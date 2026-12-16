using BenchmarkDotNet.Running;

// Usage: dotnet run -c Release --project benchmarks/Yeti.Benchmarks -- --filter * [--job short]
BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
