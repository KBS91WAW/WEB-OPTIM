// =============================================================================
// WarehouseX – Entry Point
// Runs both unoptimized and optimized benchmarks back-to-back for comparison.
//
// Prerequisites:
//   dotnet restore   (installs Microsoft.Data.Sqlite)
//   dotnet run
// =============================================================================

using WarehouseX;

Console.WriteLine("WarehouseX Order Processing – Performance Comparison");
Console.WriteLine("=====================================================\n");

// Seed the database once (shared .db file used by both classes)
AppUnoptimized.BootstrapDb();

// Run both benchmarks
AppUnoptimized.RunBenchmark();

// Force a full GC collection between the two runs so the optimized benchmark
// starts with a clean heap — reduces GC noise in the timing comparisons.
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();

AppOptimized.RunBenchmark();

// Force GC between runs to reduce noise
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();

AppStable.RunBenchmark();

Console.WriteLine("Done. Compare timings above to see the impact of each optimization.");
