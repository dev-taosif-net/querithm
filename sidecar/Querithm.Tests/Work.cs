using Querithm.Intelligence.TSql;

namespace Querithm.Tests;

/// <summary>
/// How much work a call does, in bytes it allocates: the same to within a few kilobytes on every run, however busy the
/// machine (measured 2026-12-16), where its time moved 5x on a developer's machine and more on a shared CI runner. Parsing,
/// tokenizing and resolving all allocate, so "parsed everything again" or "a level resolved twice" shows here as a multiple.
/// A test states it as a ratio of two calls in one run, never as a number of bytes. The times of §14 are the bench's, and
/// these tests' own with QUERITHM_PERF_STRICT=1 (as in Vitest, perf.test.ts).
/// </summary>
static class Work
{
    /// <summary>Whether the wall-clock targets are asserted too: on a quiet machine only.</summary>
    public static bool Strict { get; } = Environment.GetEnvironmentVariable("QUERITHM_PERF_STRICT") == "1";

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
}
