using System.Data.Common;
using Querithm.Contract.Providers;

namespace Querithm.Core.Sessions;

/// <summary>
/// Closes a connection whose read goes on although its token was cancelled a grace ago: where closing aborts the command (SQL Server,
/// whose driver waits for the server to acknowledge a cancel for good), the read then fails instead of holding its caller.
/// It ends only an asynchronous read: under a synchronous one SqlClient's Close waits for the same answer.
/// <para>
/// The close and the end of the read claim one state, so it closes only while the read is on: once <see cref="DisposeAsync"/>
/// returned, nobody else touches the connection, and its owner may use, return or dispose it. A close that had begun by then
/// is waited for, at most <see cref="CloseLimit"/>.
/// </para>
/// </summary>
internal sealed class StuckReadClose : IAsyncDisposable
{
    const int Reading = 0, Ended = 1, Closing = 2;

    readonly DbConnection _connection;
    readonly CancellationTokenSource _ended = new();
    readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationTokenRegistration _registration;
    int _state = Reading;

    /// <summary>How long the end of the read waits for a close that has begun. Settable for tests.</summary>
    internal TimeSpan CloseLimit { get; init; } = TimeSpan.FromSeconds(10);

    StuckReadClose(DbConnection connection, TimeSpan grace, CancellationToken token)
    {
        _connection = connection;
        // Registered last: the token may be cancelled already, and the callback runs at once then.
        _registration = token.Register(() => _ = Task.Delay(grace, _ended.Token).ContinueWith(t => { if (!t.IsCanceled) Close(); }, TaskScheduler.Default));
    }

    /// <summary>Null where closing does not abort a command, or nothing can cancel the read.</summary>
    public static StuckReadClose? Arm(IDbProvider provider, DbConnection connection, TimeSpan grace, CancellationToken token, TimeSpan? closeLimit = null) =>
        provider.CloseAbortsCommand && token.CanBeCanceled
            ? new StuckReadClose(connection, grace, token) { CloseLimit = closeLimit ?? TimeSpan.FromSeconds(10) }
            : null;

    void Close()
    {
        if (Interlocked.CompareExchange(ref _state, Closing, Reading) != Reading) return;
        try { _connection.Close(); }
        catch { /* the read fails either way */ }
        finally { _closed.TrySetResult(); }
    }

    /// <summary>The read is over.</summary>
    public async ValueTask DisposeAsync()
    {
        await _registration.DisposeAsync().ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref _state, Ended, Reading) == Closing)
            try { await _closed.Task.WaitAsync(CloseLimit).ConfigureAwait(false); }
            catch (TimeoutException) { /* the close goes on by itself; the connection's own disposal is bounded too */ }
        await _ended.CancelAsync().ConfigureAwait(false);
        _ended.Dispose();
    }
}
