using System.Diagnostics;

namespace Querithm.Tests;

/// <summary>Starts the sidecar's program for a test.</summary>
public static class SidecarProgram
{
    /// <summary>
    /// Starts it on a thread that lives as long as the program does. The sidecar asks Linux to end it with its parent
    /// (PR_SET_PDEATHSIG, docs/ARCHITECTURE.md §4 step 4), and to Linux the parent is the thread that started it: a pool thread
    /// that ended a moment later took the sidecar along. The shell starts it on its main thread for the same reason.
    /// </summary>
    public static Process Start(ProcessStartInfo info)
    {
        var started = new TaskCompletionSource<Process>();
        new Thread(() =>
        {
            int id;
            try
            {
                var p = Process.Start(info)!;
                id = p.Id;
                started.SetResult(p);
            }
            catch (Exception ex) { started.TrySetException(ex); return; }
            try
            {
                using var own = Process.GetProcessById(id); // the test disposes of the other one when it likes
                own.WaitForExit();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { } // it has ended
        }) { IsBackground = true, Name = "test-sidecar" }.Start();
        return started.Task.GetAwaiter().GetResult();
    }
}
