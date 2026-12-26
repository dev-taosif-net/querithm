using System.Data.Common;
using System.Globalization;
using System.Security.Authentication;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Cassandra;

/// <summary>Every error this client raises itself. None carries a statement, a value, a password or a paging state (§13 rule 9).</summary>
internal abstract class CassandraException(string message, Exception? inner = null) : DbException(message, inner);

/// <summary>
/// The server sent bytes that are no v4 reply this client can read, or more of them than it accepts. The position in the
/// stream is then unknown, so the connection is dropped.
/// </summary>
internal sealed class CassandraProtocolException(string detail, Exception? inner = null)
    : CassandraException($"The server sent a reply Querithm cannot read ({detail}).", inner)
{
    /// <summary>Set when a frame started with another byte than a v4 reply's: a TLS server or an older protocol.</summary>
    public byte? FirstByte { get; init; }
    /// <summary>It was the reply to a statement, so the server ran that statement.</summary>
    public bool MayHaveRun { get; set; }
    /// <summary>It was the reply to a batch, of which a part may stand.</summary>
    public bool Batch { get; set; }
    public override string Message => Batch ? $"{base.Message} {CassandraErrors.PartOfBatch}" : base.Message;
}

/// <summary>A value that cannot be shown or sent as asked. The connection is fine.</summary>
internal sealed class CassandraValueException(string message, Exception? inner = null) : CassandraException(message, inner);

/// <summary>The connection could not be opened: unreachable, no TLS, the wrong protocol, too old.</summary>
internal sealed class CassandraConnectException(string message, Exception? inner = null) : CassandraException(message, inner);

/// <summary>The server refused the user name and password, or asked for a sign-in this client does not have.</summary>
internal sealed class CassandraSignInException(string message, Exception? inner = null) : CassandraException(message, inner);

/// <summary>The connection broke. <see cref="MayHaveRun"/>: a statement had left, so the server may have run it.</summary>
internal sealed class CassandraConnectionLostException(string message, bool mayHaveRun, Exception? inner = null) : CassandraException(message, inner)
{
    public bool MayHaveRun { get; } = mayHaveRun;
    /// <summary>
    /// The connection had gone before this request, which therefore never left, and no loss is left to tell: the user has read of it, or
    /// Querithm closed the connection itself (a Cancel, the command's timeout, a reply it cannot read, an error in the protocol itself).
    /// </summary>
    public bool LossWasTold { get; init; }

    /// <summary>It went with its SSH tunnel, which Core tells: the node has nothing to do with it.</summary>
    public bool TunnelClosed { get; init; }
}

/// <summary>
/// The user's Cancel ended the wait. When a statement was on its way (<see cref="MayHaveRun"/>), the connection has also sent
/// a message with what the server may still do (<see cref="CassandraErrors.Stopped"/> and the texts after it).
/// </summary>
internal class CassandraStoppedException(string message, bool mayHaveRun, Exception? inner, CancellationToken ct) : OperationCanceledException(message, inner, ct)
{
    public bool MayHaveRun { get; } = mayHaveRun;
}

/// <summary>The command's own timer ended the wait: the same ending as Cancel.</summary>
internal sealed class CassandraTimeoutException(int seconds, bool mayHaveRun, Exception? inner)
    : CassandraStoppedException($"The statement ran longer than the query timeout ({seconds} s) and was stopped.", mayHaveRun, inner, new CancellationToken(true));

/// <summary>The server's TLS certificate failed the profile's check (<see cref="TlsCertReason"/> says why).</summary>
internal sealed class CassandraTlsException(TlsCertReason reason, Exception inner)
    : AuthenticationException($"The server's TLS certificate was refused ({reason}).", inner)
{
    public TlsCertReason Reason { get; } = reason;
}

/// <summary>The error codes of the v4 protocol (§9 of native_protocol_v4.spec).</summary>
internal static class CqlError
{
    public const int Server = 0x0000, Protocol = 0x000A, BadCredentials = 0x0100, Unavailable = 0x1000, Overloaded = 0x1001, Bootstrapping = 0x1002,
        Truncate = 0x1003, WriteTimeout = 0x1100, ReadTimeout = 0x1200, ReadFailure = 0x1300, FunctionFailure = 0x1400, WriteFailure = 0x1500,
        CdcWriteFailure = 0x1600, CasWriteUnknown = 0x1700, Syntax = 0x2000, Unauthorized = 0x2100, Invalid = 0x2200, Config = 0x2300,
        AlreadyExists = 0x2400, Unprepared = 0x2500;
}

/// <summary>An ERROR reply: the server's own answer, with what its code adds.</summary>
internal sealed class CassandraServerException(int code, string message) : CassandraException(message)
{
    public int Code { get; } = code;
    public CqlConsistency? Consistency { get; private set; }
    /// <summary>Replicas the consistency level needs (0x1000, 0x1100, 0x1200, 0x1300, 0x1500).</summary>
    public int? Required { get; private set; }
    /// <summary>Replicas alive (0x1000) or that answered (the others).</summary>
    public int? Answered { get; private set; }
    public int? Failures { get; private set; }
    /// <summary>SIMPLE, BATCH, UNLOGGED_BATCH, COUNTER, BATCH_LOG, CAS, VIEW, CDC (0x1100, 0x1500).</summary>
    public string? WriteType { get; private set; }
    /// <summary>It answers a statement that writes, or that nobody has looked at.</summary>
    public bool MayWrite { get; set; }
    /// <summary>It answers a statement that calls an aggregate.</summary>
    public bool Aggregates { get; set; }
    /// <summary>0x1400: <c>keyspace.name(types)</c>.</summary>
    public string? Function { get; private set; }
    /// <summary>The trace of the failed request, when one was asked for.</summary>
    public Guid? TraceId { get; init; }

    /// <summary>Reads an ERROR body after its flags' parts. What follows the message is optional: an unlisted product may leave it out.</summary>
    public static CassandraServerException Read(ref CqlReader r, Guid? traceId = null)
    {
        var error = new CassandraServerException(r.Int(), CassandraErrors.Shorten(r.String())) { TraceId = traceId };
        try { error.ReadDetails(ref r); }
        catch (CassandraProtocolException) { /* the code and the message are enough */ }
        return error;
    }

    void ReadDetails(ref CqlReader r)
    {
        switch (Code)
        {
            case CqlError.Unavailable:
                Consistency = (CqlConsistency)r.Short();
                Required = r.Int();
                Answered = r.Int();
                break;
            case CqlError.WriteTimeout or CqlError.ReadTimeout or CqlError.ReadFailure or CqlError.WriteFailure:
                Consistency = (CqlConsistency)r.Short();
                Answered = r.Int();
                Required = r.Int();
                if (Code is CqlError.ReadFailure or CqlError.WriteFailure) Failures = r.Int();
                if (Code is CqlError.WriteTimeout or CqlError.WriteFailure) WriteType = CassandraErrors.Shorten(r.String(), 40);
                break;
            case CqlError.FunctionFailure:
                Function = CassandraErrors.Shorten($"{r.String()}.{r.String()}({string.Join(", ", r.StringList())})", 300);
                break;
        }
    }
}

/// <summary>What an error means to the user and to a run (docs/plans/cassandra.md §9).</summary>
internal static class CassandraErrors
{
    /// <summary>§5.3: what a Cancel or a command timeout in the middle of a request tells the run. Exact texts (tests, docs).</summary>
    public const string Stopped = "Stopped waiting. Cassandra has no cancel command, so the server may still finish this request.";
    /// <summary>What a write that was cut may still do: more than Core's general sentence says, because it can land after the message.</summary>
    public const string WriteMayStillLand =
        "The write may still be applied, also after this message, and it can then replace a change you make now. Wait a moment and check before running it again.";
    public const string StoppedWrite = Stopped + " " + WriteMayStillLand;
    /// <summary>The same when nobody has said whether the statement writes (<see cref="CassandraCommand.Writes"/> is null).</summary>
    public const string StoppedMayWrite =
        Stopped + " If it writes, the write may still be applied, also after this message, and it can then replace a change you make now. Wait a moment and check before running it again.";

    /// <summary>§8: the texts of a connection that could not be made.</summary>
    public const string NoTls =
        "This server did not answer with TLS. Cassandra ships with client encryption off. Turn it on in cassandra.yaml, or choose Disable: your password and data then travel unencrypted.";
    public const string MayNeedTls = "The server closed the connection without an answer. It may accept only TLS: choose Verify full.";
    public const string NeedsTls = "This server accepts only TLS: choose Verify full.";
    public const string NoClientCertificate = "Signing in with a client certificate is not available for Cassandra yet.";
    public const string UnknownSignIn = "This server asks for a sign-in method Querithm does not support. Only user name and password work.";
    public const string NoUserName = "Sign-in failed: the server asks for a user name and password, and this connection has no user name.";
    public const string OtherProtocol = "This server does not speak version 4 of the Cassandra protocol. Querithm connects to Cassandra 4.0 and later.";

    /// <summary>§9: the server's schema change is done, but its nodes do not agree on the schema yet.</summary>
    public const string NotAgreed = "Done, but not every node has it yet. A statement that uses the change may fail until they do.";
    public const string AgreementUnknown = "Done, but Querithm could not check whether every node has it yet.";

    /// <summary>
    /// Added when the server refused a write. Without a batch log it takes the partitions one by one and looks at the replicas of
    /// each only when its turn comes, so the ones before the refusal are on their way (StorageProxy.mutate of Cassandra 5.0).
    /// </summary>
    public const string PartlyWritten = "If the statement writes several partitions, some of them may be written.";

    /// <summary>Added to every error after which part of a batch may stand; Core says the rest ("may or may not").</summary>
    public const string PartOfBatch = "Some of the batch may be applied.";

    /// <summary>Added to a lost connection's error, in the words of the connection dialog: no other node of the cluster is tried (D7).</summary>
    public const string OnlyThisNode = "Querithm uses only this node. If it is down, choose another address in the connection's settings.";

    /// <summary>Added when an aggregate ran into the server's read timeout.</summary>
    public const string AggregateTooLong = "The server has one time limit for all the rows an aggregate reads: let it read fewer, for example one partition.";

    public const string NotApplied = "Not applied: the condition was not met.";
    public const string NotAppliedShowsRow = NotApplied + " The result shows the current values.";
    /// <summary>A Cancel that came after a lightweight transaction's answer.</summary>
    public const string AppliedAnyway = "The statement had already run when it was cancelled: its condition was met and the write is applied.";
    /// <summary>The same without a Cancel, when its row could not be shown: the run's own error then asks to run it again.</summary>
    public const string AppliedNotShown = "The statement ran, although its answer could not be shown: its condition was met and the write is applied.";

    /// <summary>A text from the server, cut to a length that can be shown.</summary>
    public static string Shorten(string text, int max = CassandraLimits.MaxMessageChars) => text.Length <= max ? text : text[..max] + "…";

    /// <summary>The error itself or one it wraps.</summary>
    public static T? Find<T>(Exception? ex) where T : Exception
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is T found) return found;
        return null;
    }

    /// <summary>
    /// The server answered, and its answer leaves open whether the write stands (<c>IDbProvider.OutcomeUnknown</c>): it gave up
    /// waiting for its replicas (0x1100, a condition's too), a replica failed (0x1500), a condition's end is unknown (0x1700),
    /// or a TRUNCATE ended part-way, when some replicas may be empty already (0x1003). No answer at all: <see cref="Unanswered"/>.
    /// </summary>
    public static bool OutcomeUnknown(Exception ex) =>
        Find<CassandraServerException>(ex) is { Code: CqlError.WriteTimeout or CqlError.WriteFailure or CqlError.CasWriteUnknown or CqlError.Truncate };

    /// <summary>
    /// The statement had left and no readable answer came: the connection broke, the reply made no sense, or a Cancel or the
    /// timeout ended the wait. It may have run, and a write may still land. A run sees this by the closed connection; an
    /// import has to ask.
    /// </summary>
    public static bool Unanswered(Exception ex) =>
        Find<CassandraServerException>(ex) == null
        && (Find<CassandraConnectionLostException>(ex) is { MayHaveRun: true }
            || Find<CassandraProtocolException>(ex) is { MayHaveRun: true }
            || Find<CassandraStoppedException>(ex) is { MayHaveRun: true });

    /// <summary>
    /// The error leaves nothing for Core to add (<c>IDbProvider.OutcomeKnown</c>): any other answer of the server, a statement that
    /// never left, or a Cancel or timeout, after which the connection itself said what a write may still do
    /// (<see cref="StoppedWrite"/>). Core's "may or may not have been applied" after that text would say less, a second time.
    /// </summary>
    public static bool OutcomeKnown(Exception ex) =>
        Find<CassandraStoppedException>(ex) != null
        || (!OutcomeUnknown(ex) && !Unanswered(ex) && (Find<CassandraException>(ex) != null || Find<CassandraTlsException>(ex) != null));

    /// <summary>A stop Querithm asked for: a Cancel, or the command's timer.</summary>
    public static bool IsCancel(Exception ex) => ex is OperationCanceledException;

    /// <summary>A TLS certificate the profile's rule refused, for the editor's dialog; null for every other error.</summary>
    public static TlsCertError? CertificateError(Exception ex, Profile profile, Engine engine)
    {
        if (Find<CassandraTlsException>(ex) is not { } tls) return null;
        var endpoint = TlsCertificateClassifier.FormatEndpoint(profile.Host, profile.Port, CassandraConnections.DefaultPort);
        return new TlsCertError
        {
            Engine = engine, Host = endpoint, Reason = tls.Reason, CanTrustCert = false, StrictMode = false, CanSwitchToRequire = true, SupportsCaPath = true,
            Message = $"Connected to Cassandra at {endpoint}, but its TLS certificate could not be verified ({TlsCertificateClassifier.ReasonPhrase(tls.Reason)}). {CertificateAdvice}",
            Detail = TlsCertificateClassifier.CleanDetail(TlsCertificateClassifier.DeepestInnerMessage(ex)),
        };
    }

    const string CertificateAdvice = "Provide the server's CA certificate file under Encryption, or switch Encryption to Require to encrypt without checking the certificate.";

    /// <summary>The message a run or a connection test shows (<c>IDbProvider.TranslateException</c>).</summary>
    public static IReadOnlyList<ProviderMessage> Translate(Exception ex)
    {
        if (Find<CassandraTlsException>(ex) is { } tls)
            return [new(Severity.Error, $"Connected to Cassandra, but its TLS certificate could not be verified ({TlsCertificateClassifier.ReasonPhrase(tls.Reason)}). {CertificateAdvice}")];
        // The outermost of this client's errors speaks: where it wraps the server's, its text was written for the user.
        var own = Find<CassandraException>(ex);
        if (own is CassandraServerException server) return [Translate(server)];
        // Last, after what the loss means for the rows or the batch.
        var more = own is CassandraConnectionLostException { LossWasTold: false, TunnelClosed: false } ? " " + OnlyThisNode : "";
        return [new(Severity.Error, (own ?? ex).Message + more)];
    }

    static ProviderMessage Translate(CassandraServerException e)
    {
        var level = e.Consistency is { } c ? CqlConsistencies.NameOf(c) : null;
        var text = e.Code switch
        {
            CqlError.Unavailable when e.Required != null =>
                $"The server refused the statement: consistency {level} needs {Replicas(e.Required)}, and {e.Answered} {(e.Answered == 1 ? "is" : "are")} alive. Querithm did not try again.",
            CqlError.WriteTimeout or CqlError.WriteFailure => Write(e, level),
            CqlError.ReadTimeout when e.Required != null =>
                $"The read timed out on the server: {e.Answered} of {Replicas(e.Required)} answered (consistency {level}). No data was changed.",
            CqlError.ReadFailure when e.Required != null =>
                $"The read failed on the server: {e.Answered} of {Replicas(e.Required)} answered and {e.Failures} failed (consistency {level}). No data was changed. ({e.Message})",
            CqlError.FunctionFailure when e.Function != null => $"The function {e.Function} failed: {e.Message}",
            _ => e.Message,
        };
        if (e is { MayWrite: true, Code: CqlError.Unavailable or CqlError.Overloaded or CqlError.Server }) text = text.TrimEnd() + " " + PartlyWritten;
        if (e is { Aggregates: true, Code: CqlError.ReadTimeout }) text = text.TrimEnd() + " " + AggregateTooLong;
        var (line, column) = e.Code == CqlError.Syntax ? Position(e.Message) : default;
        return new(Severity.Error, text, Line: line, Number: NumberOf(e.Code), Column: column);
    }

    /// <summary>Core adds "may or may not have been applied" for every one of these (<see cref="OutcomeUnknown"/>); a batch can also be half done.</summary>
    static string Write(CassandraServerException e, string? level)
    {
        var what = e.Code == CqlError.WriteTimeout ? "The write timed out on the server" : "The write failed on the server";
        var counts = e.Required == null ? $" ({e.Message})."
            : $": {e.Answered} of {Replicas(e.Required)} confirmed it{(e.Failures is { } f ? $" and {f} failed" : "")} (consistency {level}).";
        return what + counts + (e.WriteType is "BATCH" or "UNLOGGED_BATCH" or "BATCH_LOG" ? " " + PartOfBatch : "");
    }

    static string Replicas(int? n) => n == 1 ? "1 replica" : $"{n} replicas";

    /// <summary>The code as cqlsh and the server's documentation print it: 0x2200 is 2200.</summary>
    public static int NumberOf(int code) =>
        int.TryParse(code.ToString("X", CultureInfo.InvariantCulture), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : code;

    /// <summary>"line 3:14 no viable alternative …": the line, and the column counted from 1.</summary>
    static (int? Line, int? Column) Position(string message)
    {
        if (!message.StartsWith("line ", StringComparison.Ordinal)) return default;
        var colon = message.IndexOf(':');
        var end = message.IndexOf(' ', 5);
        return colon > 5 && end > colon
            && int.TryParse(message.AsSpan(5, colon - 5), NumberStyles.None, CultureInfo.InvariantCulture, out var line)
            && int.TryParse(message.AsSpan(colon + 1, end - colon - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var column)
            ? (line, column == int.MaxValue ? null : column + 1) : default;
    }
}
