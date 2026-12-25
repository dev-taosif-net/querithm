namespace Querithm.Core.Sessions;

/// <summary>
/// Keeps threads of the .NET pool free for the service while engines of this process work (§7 "A thread for Cancel").
/// The drivers of SQLite and DuckDB run every statement to its end on the thread that calls them, one of the pool's, and
/// a Cancel, like every other request, needs a thread too. The pool starts threads at once only up to its minimum, one per
/// CPU, and adds one after seconds while the CPUs are busy: with as many long queries as CPUs nothing was answered.
/// <para>
/// So the minimum grows by one for every open connection of such an engine: a connection runs one statement at a time and so
/// holds one thread, whoever uses it (a query, a metadata read, an import, a compare), and the pool's own minimum stays there
/// for everything else. (A second thread only where a close waits for a statement that no Cancel stopped, <see cref="Pool.CloseLimit"/>.)
/// A thread is made only when work waits for one, so an idle connection costs none.
/// </para>
/// </summary>
static class PoolThreads
{
    static readonly Lock Gate = new();
    static readonly int Own = Least().Workers;
    static int _held;

    /// <summary>One more, from before the connection is opened (which runs on the caller's thread too) until the result is disposed.</summary>
    public static IDisposable Hold()
    {
        Change(1);
        return new Held();
    }

    static void Change(int by)
    {
        lock (Gate)
        {
            _held += by;
            ThreadPool.SetMinThreads(Own + _held, Least().Io);
        }
    }

    static (int Workers, int Io) Least()
    {
        ThreadPool.GetMinThreads(out var workers, out var io);
        return (workers, io);
    }

    sealed class Held : IDisposable
    {
        int _gone;
        public void Dispose() { if (Interlocked.Exchange(ref _gone, 1) == 0) Change(-1); }
    }
}
