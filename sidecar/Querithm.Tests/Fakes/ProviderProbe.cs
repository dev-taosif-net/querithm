using System.Reflection;
using Querithm.Contract.Providers;

namespace Querithm.Tests.Fakes;

/// <summary>
/// A real provider behind a proxy that tells a test of each call before it is made: the test acts at an exact point of a
/// run (another connection's DDL between the statement and what is asked after it) instead of racing it.
/// </summary>
public class ProviderProbe : DispatchProxy
{
    IDbProvider _inner = null!;
    Action<string, object?[]> _before = null!;

    public static IDbProvider Over(IDbProvider inner, Action<string, object?[]> before)
    {
        var proxy = Create<IDbProvider, ProviderProbe>();
        var self = (ProviderProbe)(object)proxy;
        (self._inner, self._before) = (inner, before);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        _before(method!.Name, args ?? []);
        return method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
    }
}
