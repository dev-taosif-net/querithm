using Querithm.Contract.Providers;

namespace Querithm.Providers.Sqlite;

/// <summary>How SQLite compares identifiers (Phase D1 compare): "Été" and "été" are two tables.</summary>
public static class SqliteNames
{
    public static StringComparer Comparer => AsciiNames.Comparer;
}
