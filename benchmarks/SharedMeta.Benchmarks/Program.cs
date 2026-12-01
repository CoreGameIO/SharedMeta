using BenchmarkDotNet.Running;
using SharedMeta.Benchmarks;

// dotnet run -c Release --project benchmarks/SharedMeta.Benchmarks -- --sizes
//     packet bytes per mode + correctness check (fast)
// dotnet run -c Release --project benchmarks/SharedMeta.Benchmarks -- --filter "*" [--job short]
//     time and allocations per mode (BenchmarkDotNet; narrow with --filter / --anyCategories,
//     e.g. --filter "*Patch*")
if (args.Contains("--sizes"))
    return SizesReport.Run();

BenchmarkSwitcher.FromAssembly(typeof(ModeBenchmarks).Assembly).Run(args);
return 0;
