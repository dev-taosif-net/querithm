using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// How much work a call does, in bytes it allocates: the same to within a few kilobytes on every run, however busy the
/// machine (measured 2026-12-16), where its time moved 5x on a developer's machine and more on a shared CI runner. Parsing,
/// tokenizing and resolving all allocate, so "parsed everything again" or "a level resolved twice" shows here as a multiple.
/// A test states it as a ratio of two calls in one run, never as a number of bytes. The times of §14 are the bench's, and
/// these tests' own with QUERITHM_PERF_STRICT=1 (as in Vitest, perf.test.ts) and DOTNET_gcServer=0, the product's collector.
/// </summary>
static class Work
{
    /// <summary>Whether the wall-clock targets are asserted too: on a quiet machine only, and with the product's collector.</summary>
    public static bool Strict
    {
        get
        {
            if (Environment.GetEnvironmentVariable("QUERITHM_PERF_STRICT") != "1") return false;
            NeedsTheProductsCollector();
            return true;
        }
    }

    /// <summary>
    /// For a benchmark that times the product inside the test process: the project's own runs use the server garbage collector
    /// (Querithm.Tests.csproj), the sidecar the workstation one, and #5e read a quarter less with the first (2026-12-25).
    /// The sidecar also sets <c>System.GC.ConserveMemory</c> (Querithm.Host.csproj), which these benchmarks have never had.
    /// </summary>
    public static void NeedsTheProductsCollector() =>
        Assert.False(System.Runtime.GCSettings.IsServerGC, "Set DOTNET_gcServer=0: the sidecar runs with the workstation garbage collector.");

    /// <summary>
    /// Bytes <paramref name="work"/> allocates. On one deep-stack thread, where SQL Server's analysis runs without starting
    /// threads of its own, so the count holds all of it and nothing another test does.
    /// </summary>
    public static long Bytes(Action work) => DeepStack.Run(() =>
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        work();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    });

    /// <summary>
    /// Bytes every thread of the process allocates while <paramref name="work"/> runs, for work that hands a part to another
    /// thread (a script of two million characters or more is read on one). Only in the "timing" collection: nothing else runs.
    /// </summary>
    public static long OfProcess(Action work)
    {
        var before = GC.GetTotalAllocatedBytes(precise: true);
        work();
        return GC.GetTotalAllocatedBytes(precise: true) - before;
    }

    /// <summary>
    /// The least <see cref="Bytes"/> of three calls, for work that can be asked again. A table the whole process shares is
    /// copied by the call that fills it, whichever test that is: <c>DeferredDocs</c>' table (one entry per SQL Server
    /// completion item whose documentation is built later) costs that one call 5 MiB once a large schema has grown it to
    /// 131,072 entries, seven times what the call needs itself (CI 2026-12-22, LargeSchemaTests; measured: a copy about every
    /// 16th ask at 8,192 entries). Work that every call does is in all three.
    /// </summary>
    public static long Least(Action work) => Math.Min(Bytes(work), Math.Min(Bytes(work), Bytes(work)));
}
