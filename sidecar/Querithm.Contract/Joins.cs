namespace Querithm.Contract;

/// <summary>
/// A join the user declared ("these columns hold the values of those"), for schemas whose foreign keys say nothing: it
/// counts as one in completion. User data in store.db (object names, never logged), per connection and database; names as
/// the catalog stores them.
/// </summary>
public sealed record UserJoin
{
    /// <summary>ULID; empty on a new one (the sidecar assigns it).</summary>
    public required string Id { get; init; }
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
    /// <summary>The table whose columns point at the other's.</summary>
    public required string Schema { get; init; }
    public required string Table { get; init; }
    public required string[] Columns { get; init; }
    public required string RefSchema { get; init; }
    public required string RefTable { get; init; }
    /// <summary>The columns pointed at, in the order of <see cref="Columns"/>.</summary>
    public required string[] RefColumns { get; init; }
}

public sealed record UserJoinListParams
{
    public required string ProfileId { get; init; }
    public required string Database { get; init; }
}

public sealed record UserJoinSaveParams
{
    public required UserJoin Join { get; init; }
}

public sealed record UserJoinRef
{
    public required string Id { get; init; }
}

/// <summary>Limits checked by the sidecar on every save (§13: untrusted input is validated at the RPC boundary).</summary>
public static class UserJoinLimits
{
    public const int Name = 512;
    public const int Columns = 16;
    public const int PerDatabase = 2_000;
}
