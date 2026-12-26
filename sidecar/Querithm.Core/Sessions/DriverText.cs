using System.Runtime.CompilerServices;
using Querithm.Contract.Providers;

namespace Querithm.Core.Sessions;

/// <summary>
/// What a run shows for a driver's exception (<see cref="IDbProvider.TranslateException"/>), for the places that report an
/// error without one: a metadata refresh, and the error of an RPC, whose writer knows the exception but not its engine.
/// </summary>
public static class DriverText
{
    static readonly ConditionalWeakTable<Exception, string> Kept = new();

    public static string Of(IDbProvider provider, Exception ex)
    {
        if (ex is QuerithmException) return ex.Message;
        try
        {
            var text = string.Join("\n", provider.TranslateException(ex).Select(m => m.Message).Where(m => m.Length > 0).Distinct());
            return text.Length > 0 ? text : ex.Message;
        }
        catch (Exception) { return ex.Message; } // a translation that fails never hides the error it was asked about
    }

    /// <summary>Remembers the text with the exception, which goes on unchanged: who catches it still sees the driver's own type and message.</summary>
    public static void Keep(IDbProvider provider, Exception ex)
    {
        if (ex is QuerithmException or OperationCanceledException) return;
        Kept.AddOrUpdate(ex, Of(provider, ex));
    }

    /// <summary>The kept text, else the exception's own message.</summary>
    public static string Of(Exception ex) => Kept.TryGetValue(ex, out var text) ? text : ex.Message;
}
