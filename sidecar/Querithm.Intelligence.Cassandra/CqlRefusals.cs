using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// What is refused before anything of the text is sent, and the words the user reads (plan §2 and §6). A refusal is an
/// error, not a question: no confirmation lifts it. Each first word here starts no CQL statement, so nothing valid is lost.
/// </summary>
public static class CqlRefusals
{
    public const string UnclosedBatch = "This BEGIN BATCH has no APPLY BATCH, so nothing was sent.";

    /// <summary>Plan §2: also what the provider's transaction button and its refusal say.</summary>
    public const string Transactions =
        "Cassandra has no transactions that can be rolled back: each statement takes effect when it runs. Use BEGIN BATCH … APPLY BATCH to send writes together.";

    public const string Cassandra6Transactions =
        "Cassandra 6 transactions (BEGIN TRANSACTION) are not supported in Querithm yet. Use BEGIN BATCH, or IF conditions on a single statement.";

    public const string Copy = "COPY is a cqlsh command, not CQL. Run it in cqlsh, or export the results from the grid.";
    public const string Source = "SOURCE is a cqlsh command. Open the file in a tab instead.";
    public const string Capture = "CAPTURE is a cqlsh command. Export the results from the grid instead.";
    public const string Login = "LOGIN is a cqlsh command. Use another connection profile to sign in as a different role.";

    // The four with a Querithm setting name it. S7 adds the setting for the serial level, and the Tracing switch.
    public const string Consistency = "CONSISTENCY is a cqlsh command. Choose the consistency level in the connection's settings instead.";
    public const string SerialConsistency =
        "SERIAL CONSISTENCY is a cqlsh command. Querithm has no setting for it yet: IF conditions run with the server's default, SERIAL.";
    public const string Tracing = "TRACING is a cqlsh command. Turn on Tracing in Messages instead.";
    public const string Paging = "PAGING is a cqlsh command. Querithm reads a result page by page by itself; the row limit in the toolbar sets how many rows it reads.";

    /// <summary>The cqlsh commands with nothing to point to (cqlshmain.py of 4.0 to 5.0, and ELAPSED of 6).</summary>
    static readonly HashSet<string> OtherCommands = new(
        ["EXPAND", "SHOW", "HELP", "EXIT", "QUIT", "CLEAR", "CLS", "DEBUG", "HISTORY", "UNICODE", "ELAPSED"], StringComparer.OrdinalIgnoreCase);

    static string Other(string command) => $"{command} is a cqlsh command, not CQL, so nothing was sent.";

    /// <summary>Why the request may not be sent, or null. DESCRIBE is not here: the server answers it.</summary>
    internal static string? For(CqlPart part)
    {
        if (part is { Batch: true, Closed: false }) return UnclosedBatch;
        // A character the server refuses may stand in front (a byte order mark in the middle of a joined file).
        var at = 0;
        while (at < part.Code.Count && part.Code[at].Kind != PgTokenKind.Word) at++;
        if (at == part.Code.Count) return null;
        var first = part.Code[at].Text.ToUpperInvariant();
        bool Then(string word) => at + 1 < part.Code.Count && part.Code[at + 1].Is(word);
        return first switch
        {
            "BEGIN" when Then("TRANSACTION") => Cassandra6Transactions,
            "BEGIN" when !part.Batch => Transactions,
            "COMMIT" when Then("TRANSACTION") => Cassandra6Transactions,
            "COMMIT" or "ROLLBACK" or "SAVEPOINT" => Transactions,
            "START" when Then("TRANSACTION") => Transactions,
            "COPY" => Copy,
            "SOURCE" => Source,
            "CAPTURE" => Capture,
            "LOGIN" => Login,
            "CONSISTENCY" => Consistency,
            "SERIAL" => SerialConsistency,
            "TRACING" => Tracing,
            "PAGING" => Paging,
            _ => OtherCommands.Contains(first) ? Other(first) : null,
        };
    }
}
