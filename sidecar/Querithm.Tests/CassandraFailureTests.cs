using System.Data;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Querithm.Contract;
using Querithm.Providers.Cassandra;
using Querithm.Tests.Fakes;
using static Querithm.Tests.CassandraConnectionTests;
using static Querithm.Tests.Fakes.FakeCassandraServer;

namespace Querithm.Tests;

/// <summary>
/// Phase D8: when things fail (docs/plans/cassandra.md §9), one case or more per row of its table. Each write must reach the
/// server exactly once (D7), and only the server's own answer or a stop between two pages leaves the connection usable.
/// </summary>
public sealed class CassandraFailureTests
{
    const string Write = "INSERT INTO t (k) VALUES (1)";

    /// <summary>What a lost connection's error ends with (§9), written out for every suite that reads one.</summary>
    internal const string OneNode = " Querithm uses only this node. If it is down, choose another address in the connection's settings.";

    static FakeCassandraServer Answering(string start, Func<Request, Peer, Task> answer) => new()
    {
        Respond = async (q, peer) =>
        {
            if (!q.Text.StartsWith(start, StringComparison.Ordinal)) return false;
            await answer(q, peer);
            return true;
        },
    };

    static async Task StillUsable(CassandraConnection c)
    {
        Assert.Equal(ConnectionState.Open, c.State);
        await c.ValidateAsync(Bound());
    }

    static async Task Dropped(CassandraConnection c)
    {
        Assert.Equal(ConnectionState.Closed, c.State);
        var ex = await Assert.ThrowsAsync<CassandraConnectionLostException>(() => c.ValidateAsync(Bound()));
        Assert.Equal(("The connection to the server is closed.", false), (ex.Message, ex.MayHaveRun));
    }

    static string Text(Exception ex) => Assert.Single(CassandraErrors.Translate(ex)).Message;

    // ---------------------------------------------------------------- at open

    [Fact]
    public async Task A_node_that_is_down_is_named()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await using var c = new CassandraConnection(new CassandraSettings { Endpoint = new CassandraEndpoint { Host = "127.0.0.1", Port = port, Tls = false } });
        var ex = await Assert.ThrowsAsync<CassandraConnectException>(() => c.OpenAsync(Bound()));
        Assert.Equal($"127.0.0.1:{port} could not be reached (ConnectionRefused). Check the host and the port, and that the server is running.", ex.Message);
        Assert.Equal((false, true), (CassandraErrors.OutcomeUnknown(ex), CassandraErrors.OutcomeKnown(ex)));
        Assert.Equal(ConnectionState.Closed, c.State);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("long")]
    public async Task A_host_that_is_no_name_is_said_plainly(string host)
    {
        if (host == "long") host = new string('h', 300);
        await using var c = new CassandraConnection(new CassandraSettings { Endpoint = new CassandraEndpoint { Host = host, Tls = false } });
        var ex = await Assert.ThrowsAsync<CassandraConnectException>(() => c.OpenAsync(Bound()));
        Assert.Contains("could not be reached (", ex.Message);
    }

    [Fact]
    public async Task A_server_that_never_answers_ends_the_open_at_its_limit_and_at_a_cancel()
    {
        await using var server = new FakeCassandraServer { Respond = async (_, peer) => { await peer.StallAsync(); return true; } };
        await using var c = new CassandraConnection(Settings(server, connectS: 0.3));
        var ex = await Assert.ThrowsAsync<CassandraConnectException>(() => c.OpenAsync(Bound()));
        Assert.Equal($"127.0.0.1:{server.Port} did not answer within the connect timeout (0.3 s).", ex.Message);
        await using var other = new CassandraConnection(Settings(server, connectS: 60));
        using var cancel = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other.OpenAsync(cancel.Token));
        Assert.Equal(ConnectionState.Closed, other.State);
    }

    [Theory]
    [InlineData(0x0100, "Sign-in failed: check the user name and password. (Provided username tester and/or password are incorrect)")]
    [InlineData(0x0000, "java.lang.IllegalStateException")]
    public async Task A_refused_sign_in_ends_the_open(int code, string message)
    {
        await using var server = new FakeCassandraServer { Authenticator = PasswordAuthenticator };
        if (code != 0x0100) server.Respond = async (q, peer) => { if (q.Opcode != AuthResponse) return false; await peer.ErrorAsync(code, message); return true; };
        await using var c = new CassandraConnection(Settings(server, "tester", "wrong-one"));
        var ex = await Assert.ThrowsAnyAsync<CassandraException>(() => c.OpenAsync(Bound()));
        Assert.Equal(message, Text(ex));
        Assert.DoesNotContain("wrong-one", ex.ToString());
        Assert.Equal(ConnectionState.Closed, c.State);
        Assert.Single(server.Requests, q => q.Opcode == AuthResponse);
    }

    // ---------------------------------------------------------------- the server's own answers: kept, never retried

    public static TheoryData<int, string, bool> ServerAnswers => new()
    {
        { CqlError.Unavailable, "The server refused the statement: consistency QUORUM needs 2 replicas, and 1 is alive. Querithm did not try again. " + CassandraErrors.PartlyWritten, false },
        { CqlError.WriteTimeout, "The write timed out on the server: 1 of 2 replicas confirmed it (consistency QUORUM).", true },
        { CqlError.WriteFailure, "The write failed on the server: 1 of 2 replicas confirmed it and 1 failed (consistency QUORUM).", true },
        { CqlError.ReadTimeout, "The read timed out on the server: 1 of 2 replicas answered (consistency QUORUM). No data was changed.", false },
        { CqlError.ReadFailure, "The read failed on the server: 1 of 2 replicas answered and 1 failed (consistency QUORUM). No data was changed. (said the server)", false },
        { CqlError.Overloaded, "said the server " + CassandraErrors.PartlyWritten, false },
        { CqlError.Server, "said the server " + CassandraErrors.PartlyWritten, false },
        { CqlError.Invalid, "said the server", false },
        { CqlError.Unauthorized, "said the server", false },
        { CqlError.CasWriteUnknown, "said the server", true },
        { CqlError.Truncate, "said the server", true },
        { CqlError.FunctionFailure, "The function ks.f(int, text) failed: said the server", false },
    };

    /// <summary>What the answer to a write says on top is not said to a read, and an aggregate's timeout says what to do.</summary>
    [Fact]
    public async Task A_read_and_an_aggregate_get_the_texts_that_fit_them()
    {
        var code = CqlError.Overloaded;
        await using var server = Answering("SELECT n", (_, peer) => peer.ErrorAsync(code, "said the server")); // the sizes for an aggregate's page: no answer of use
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        async Task<string> Told(Action<CassandraCommand> with)
        {
            var cmd = Command(c, "SELECT n FROM t");
            with(cmd);
            return Text(await Assert.ThrowsAsync<CassandraServerException>(() => ReadAsync(cmd)));
        }
        Assert.Equal("said the server", await Told(cmd => cmd.Writes = false));
        Assert.Equal("said the server " + CassandraErrors.PartlyWritten, await Told(cmd => cmd.Writes = null));
        code = CqlError.ReadTimeout;
        Assert.Equal("said the server", await Told(_ => { }));
        Assert.Equal("said the server " + CassandraErrors.AggregateTooLong, await Told(cmd => cmd.AggregateOf = ("ks", "t")));
    }

    [Theory, MemberData(nameof(ServerAnswers))]
    public async Task A_servers_error_is_shown_and_the_statement_is_not_sent_again(int code, string message, bool unknown)
    {
        await using var server = Answering("INSERT", (_, peer) => peer.ErrorAsync(code, "said the server", b =>
        {
            switch (code)
            {
                case CqlError.Unavailable: b.Short(4).Int(2).Int(1); break;
                case CqlError.WriteTimeout: b.Short(4).Int(1).Int(2).String("SIMPLE"); break;
                case CqlError.WriteFailure: b.Short(4).Int(1).Int(2).Int(1).String("SIMPLE"); break;
                case CqlError.ReadTimeout: b.Short(4).Int(1).Int(2).Raw(0); break;
                case CqlError.ReadFailure: b.Short(4).Int(1).Int(2).Int(1).Raw(0); break;
                case CqlError.FunctionFailure: b.String("ks").String("f").Strings(["int", "text"]); break;
            }
        }));
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var ex = await Assert.ThrowsAsync<CassandraServerException>(() => ReadAsync(Command(c, Write)));
        Assert.Equal((message, unknown, !unknown, false), (Text(ex), CassandraErrors.OutcomeUnknown(ex), CassandraErrors.OutcomeKnown(ex), CassandraErrors.Unanswered(ex)));
        Assert.Empty(messages);
        Assert.Equal([Write], server.Statements);
        await StillUsable(c);
    }

    [Theory]
    [InlineData("BATCH")]
    [InlineData("UNLOGGED_BATCH")]
    [InlineData("BATCH_LOG")]
    public async Task A_batch_that_timed_out_may_be_half_done(string kind)
    {
        await using var server = Answering("BEGIN BATCH", (_, peer) => peer.ErrorAsync(CqlError.WriteTimeout, "x", b => b.Short(1).Int(0).Int(1).String(kind)));
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var ex = await Assert.ThrowsAsync<CassandraServerException>(() => ReadAsync(Command(c, "BEGIN BATCH …")));
        Assert.Equal("The write timed out on the server: 0 of 1 replica confirmed it (consistency ONE). Some of the batch may be applied.", Text(ex));
        Assert.Single(server.Statements);
    }

    [Theory]
    [InlineData("line 3:14 no viable alternative at input 'x'", 3, 15)]
    [InlineData("line 0:-1 mismatched input '<EOF>'", null, null)]
    [InlineData("something else", null, null)]
    public async Task A_syntax_error_has_its_place(string message, int? line, int? column)
    {
        await using var server = Answering("SELEC ", (_, peer) => peer.ErrorAsync(CqlError.Syntax, message));
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var told = Assert.Single(CassandraErrors.Translate(await Assert.ThrowsAsync<CassandraServerException>(() => ReadAsync(Command(c, "SELEC 1")))));
        Assert.Equal((message, line, column, 2000), (told.Message, told.Line, told.Column, told.Number));
    }

    // ---------------------------------------------------------------- the connection breaks

    [Fact]
    public async Task A_connection_lost_after_a_write_was_sent_leaves_its_outcome_open()
    {
        await using var server = Answering("INSERT", (_, peer) => { peer.Drop(); return Task.CompletedTask; });
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var ex = await Assert.ThrowsAsync<CassandraConnectionLostException>(() => ReadAsync(Command(c, Write)));
        Assert.Equal(("The connection to the server was lost before it answered." + OneNode, true, true, false), (Text(ex), ex.MayHaveRun, CassandraErrors.Unanswered(ex), CassandraErrors.OutcomeKnown(ex)));
        Assert.False(CassandraErrors.OutcomeUnknown(ex)); // the server said nothing: Core sees the lost connection
        Assert.Empty(messages);
        await Dropped(c);
        // Nothing left the second time, so its outcome is known.
        var again = await Assert.ThrowsAsync<CassandraConnectionLostException>(() => ReadAsync(Command(c, Write)));
        Assert.Equal((false, true), (CassandraErrors.Unanswered(again), CassandraErrors.OutcomeKnown(again)));
        Assert.Equal("The connection to the server is closed.", Text(again)); // the loss itself was told, with what to do
        Assert.Equal([Write], server.Statements);
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task A_node_lost_between_pages_keeps_the_rows_that_came()
    {
        var pages = 0;
        await using var server = new FakeCassandraServer();
        server.Respond = async (q, peer) => { if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal) || pages++ < 2) return await Numbers(5_000)(q, peer); peer.Drop(); return true; };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        await using var r = await Command(c, "SELECT n FROM t").ExecuteReaderAsync(Bound());
        var rows = 0;
        var ex = await Assert.ThrowsAsync<CassandraConnectionLostException>(async () => { while (await r.ReadAsync(Bound())) { Assert.Equal(rows, r.GetInt32(0)); rows++; } });
        Assert.Equal(110, rows);
        Assert.Equal("The connection to the server was lost while the rows were being read. The rows shown are the ones that came before; the rest was not read." + OneNode, Text(ex));
        Assert.Equal((false, true), (CassandraErrors.Unanswered(ex), CassandraErrors.OutcomeKnown(ex)));
        Assert.Same(ex, await Assert.ThrowsAsync<CassandraConnectionLostException>(() => r.ReadAsync(Bound()))); // never "no more rows"
        await Dropped(c);
        Assert.Equal(3, server.Statements.Length);
    }

    /// <summary>What the server's next bytes would be read as is unknown after any of these, so the connection goes.</summary>
    [Theory]
    [InlineData("840000010800000004000000ff", "unknown result kind 255")]
    [InlineData("840000014200000000", "reply kind 0x42, a result was expected")]
    [InlineData("8400000108ffffffff", "frame length -1")]
    [InlineData("840000010810000001", "frame length 268435457")]
    [InlineData("150303000202464646", "first byte 0x15")]
    [InlineData("8400000108000000020000", "a length of 4 with 2 bytes left")]
    public async Task A_reply_that_cannot_be_read_drops_the_connection(string hex, string why)
    {
        await using var server = Answering("INSERT", (q, peer) =>
        {
            var bytes = Convert.FromHexString(hex);
            if (bytes[0] == 0x84) (bytes[2], bytes[3]) = ((byte)(q.Stream >> 8), (byte)q.Stream);
            return peer.RawAsync(bytes);
        });
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var ex = await Assert.ThrowsAsync<CassandraProtocolException>(() => ReadAsync(Command(c, Write)));
        Assert.StartsWith("The server sent a reply Querithm cannot read (" + why, Text(ex));
        Assert.Equal((true, false), (CassandraErrors.Unanswered(ex), CassandraErrors.OutcomeKnown(ex))); // it answered, so it ran the write
        await Dropped(c);
        Assert.Equal([Write], server.Statements);
    }

    [Fact]
    public async Task A_reply_to_another_request_drops_the_connection_and_an_event_is_skipped()
    {
        var events = true;
        await using var server = Answering("INSERT", async (q, peer) =>
        {
            if (events) { await peer.RawAsync(Peer.Frame(0x0C, -1, [0, 0])); await peer.VoidAsync(); }
            else await peer.RawAsync(Peer.Frame(Result, (short)(q.Stream - 1), [0, 0, 0, 1]));
        });
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        Assert.Empty(await ReadAsync(Command(c, Write)));
        await StillUsable(c);
        events = false;
        var ex = await Assert.ThrowsAsync<CassandraProtocolException>(() => ReadAsync(Command(c, Write)));
        Assert.Contains("a reply to request", ex.Message);
        Assert.True(CassandraErrors.Unanswered(ex));
        await Dropped(c);
        Assert.Equal(2, server.Statements.Length);
    }

    [Fact]
    public async Task A_page_whose_cells_lie_drops_the_connection()
    {
        await using var server = new FakeCassandraServer();
        var bad = 0;
        server.Respond = async (q, peer) =>
        {
            if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal)) return false;
            var body = RowsBody([("n", "0009")], [[I32(1)], [I32(2)]]).ToArray();
            if (bad++ == 0) body[^5] = 200; // the last cell says it is longer than the page
            else body = [.. body, 1, 2, 3];
            await peer.RawAsync(Peer.Frame(Result, q.Stream, body));
            return true;
        };
        foreach (var why in new[] { "a length of 200 with 4 bytes left", "3 bytes left after the last row" })
        {
            var (c, _) = await OpenAsync(server);
            await using var _c = c;
            var ex = await Assert.ThrowsAsync<CassandraProtocolException>(() => ReadAsync(Command(c, "SELECT n FROM t")));
            Assert.Contains(why, ex.Message);
            Assert.False(CassandraErrors.Unanswered(ex)); // rows came: only an [applied] result can hide a write
            await Dropped(c);
        }
    }

    [Theory]
    [InlineData("0000000101000000")]   // the second cell is cut
    [InlineData("000000090100000001")] // the first cell is longer than the row
    public async Task A_conditional_write_whose_answer_is_cut_leaves_its_outcome_open(string cells)
    {
        await using var server = Answering("INSERT", (q, peer) =>
        {
            var body = RowsBody([("[applied]", "0004"), ("k", "0009")], []).ToArray();
            body[^1] = 1; // one row
            return peer.RawAsync(Peer.Frame(Result, q.Stream, [.. body, .. Convert.FromHexString(cells)]));
        });
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        Assert.True(CassandraErrors.Unanswered(await Assert.ThrowsAsync<CassandraProtocolException>(() => ReadAsync(Command(c, Write + " IF NOT EXISTS")))));
        await Dropped(c);
        Assert.Single(server.Statements);
    }

    // ---------------------------------------------------------------- stopping

    static async Task<Exception> Ends(Task task)
    {
        var watch = Stopwatch.StartNew();
        var ex = await Record.ExceptionAsync(() => task.WaitAsync(Limit));
        Assert.True(watch.Elapsed < Limit, "it ended by the test's own limit");
        return ex!;
    }

    [Theory]
    [InlineData(true, CassandraErrors.StoppedWrite)]
    [InlineData(false, CassandraErrors.Stopped)]
    [InlineData(null, CassandraErrors.StoppedMayWrite)]
    public async Task A_cancel_in_the_middle_of_a_statement_closes_the_socket_and_says_what_may_follow(bool? writes, string told)
    {
        var arrived = new TaskCompletionSource();
        var hungUp = new TaskCompletionSource();
        await using var server = Answering("INSERT", async (_, peer) => { arrived.SetResult(); try { await peer.StallAsync(); } catch (IOException) { } hungUp.SetResult(); });
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, Write);
        cmd.Writes = writes;
        var run = ReadAsync(cmd);
        await arrived.Task.WaitAsync(Limit);
        cmd.Cancel();
        cmd.Cancel(); // Core's escalation asks again
        var ex = Assert.IsType<CassandraStoppedException>(await Ends(run));
        // "Known" to Core: this client has said what may follow, so Core's shorter "may or may not" would come second and say less.
        Assert.Equal((true, true, false, true), (CassandraErrors.IsCancel(ex), CassandraErrors.Unanswered(ex), CassandraErrors.OutcomeUnknown(ex), CassandraErrors.OutcomeKnown(ex)));
        Assert.Equal([told], messages);
        await hungUp.Task.WaitAsync(Limit);
        await Dropped(c);
        Assert.Equal([Write], server.Statements);
    }

    /// <summary>
    /// Every text of <see cref="CassandraErrors"/>, written out (§5.3, §8, §9): the other tests compare with the constants, so only
    /// this one sees a changed word. A new constant without a line here fails it.
    /// </summary>
    [Fact]
    public void The_texts_are_the_plans()
    {
        var texts = new Dictionary<string, string>
        {
            [nameof(CassandraErrors.Stopped)] = "Stopped waiting. Cassandra has no cancel command, so the server may still finish this request.",
            [nameof(CassandraErrors.WriteMayStillLand)] =
                "The write may still be applied, also after this message, and it can then replace a change you make now. Wait a moment and check before running it again.",
            [nameof(CassandraErrors.StoppedWrite)] = "Stopped waiting. Cassandra has no cancel command, so the server may still finish this request. "
                + "The write may still be applied, also after this message, and it can then replace a change you make now. Wait a moment and check before running it again.",
            [nameof(CassandraErrors.StoppedMayWrite)] = "Stopped waiting. Cassandra has no cancel command, so the server may still finish this request. "
                + "If it writes, the write may still be applied, also after this message, and it can then replace a change you make now. Wait a moment and check before running it again.",
            [nameof(CassandraErrors.NoTls)] = "This server did not answer with TLS. Cassandra ships with client encryption off. "
                + "Turn it on in cassandra.yaml, or choose Disable: your password and data then travel unencrypted.",
            [nameof(CassandraErrors.MayNeedTls)] = "The server closed the connection without an answer. It may accept only TLS: choose Verify full.",
            [nameof(CassandraErrors.NeedsTls)] = "This server accepts only TLS: choose Verify full.",
            [nameof(CassandraErrors.NoClientCertificate)] = "Signing in with a client certificate is not available for Cassandra yet.",
            [nameof(CassandraErrors.UnknownSignIn)] = "This server asks for a sign-in method Querithm does not support. Only user name and password work.",
            [nameof(CassandraErrors.NoUserName)] = "Sign-in failed: the server asks for a user name and password, and this connection has no user name.",
            [nameof(CassandraErrors.OtherProtocol)] = "This server does not speak version 4 of the Cassandra protocol. Querithm connects to Cassandra 4.0 and later.",
            [nameof(CassandraErrors.NotAgreed)] = "Done, but not every node has it yet. A statement that uses the change may fail until they do.",
            [nameof(CassandraErrors.AgreementUnknown)] = "Done, but Querithm could not check whether every node has it yet.",
            [nameof(CassandraErrors.PartlyWritten)] = "If the statement writes several partitions, some of them may be written.",
            [nameof(CassandraErrors.PartOfBatch)] = "Some of the batch may be applied.",
            [nameof(CassandraErrors.OnlyThisNode)] = "Querithm uses only this node. If it is down, choose another address in the connection's settings.",
            [nameof(CassandraErrors.AggregateTooLong)] = "The server has one time limit for all the rows an aggregate reads: let it read fewer, for example one partition.",
            [nameof(CassandraErrors.NotApplied)] = "Not applied: the condition was not met.",
            [nameof(CassandraErrors.NotAppliedShowsRow)] = "Not applied: the condition was not met. The result shows the current values.",
            [nameof(CassandraErrors.AppliedAnyway)] = "The statement had already run when it was cancelled: its condition was met and the write is applied.",
            [nameof(CassandraErrors.AppliedNotShown)] = "The statement ran, although its answer could not be shown: its condition was met and the write is applied.",
        };
        var constants = typeof(CassandraErrors).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).ToDictionary(f => f.Name, f => (string)f.GetRawConstantValue()!);
        Assert.Equal(constants.Keys.Order(StringComparer.Ordinal), texts.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, text) in texts) Assert.Equal((name, text), (name, constants[name]));
    }

    /// <summary>§8: a refused certificate names the two ways on, in the run's error and in the editor's dialog.</summary>
    [Theory]
    [InlineData(TlsCertReason.UntrustedRoot, "the certificate is self-signed or issued by an untrusted authority, or the server left out its intermediate certificate")]
    [InlineData(TlsCertReason.NameMismatch, "the certificate name does not match the server address")]
    public void A_refused_certificate_names_the_ways_on(TlsCertReason reason, string why)
    {
        const string advice = "Provide the server's CA certificate file under Encryption, or switch Encryption to Require to encrypt without checking the certificate.";
        var ex = new CassandraTlsException(reason, new System.Security.Authentication.AuthenticationException("refused"));
        Assert.Equal($"Connected to Cassandra, but its TLS certificate could not be verified ({why}). {advice}", Text(ex));
        var profile = new Profile { Id = "p", Name = "p", Engine = Engine.Cassandra, Host = "db.example", Auth = AuthKind.Password };
        Assert.Equal($"Connected to Cassandra at db.example:9042, but its TLS certificate could not be verified ({why}). {advice}", CassandraErrors.CertificateError(ex, profile, Engine.Cassandra)!.Message);
    }

    /// <summary>§9: the advice to choose another node belongs to a lost connection only, and comes after what the loss means.</summary>
    [Fact]
    public void Only_a_lost_connection_is_told_that_no_other_node_is_tried()
    {
        const string lost = "The connection to the server was lost before it answered.";
        Assert.Equal(lost + OneNode, Text(new CassandraConnectionLostException(lost, true)));
        Assert.Equal(lost + OneNode, Text(new InvalidOperationException("around it", new CassandraConnectionLostException(lost, false))));
        Exception[] others =
        [
            new CassandraStoppedException("Stopped.", true, new IOException("reset"), default), new CassandraTimeoutException(30, true, new IOException("reset")),
            .. new[] { 0x0000, 0x0100, 0x1000, 0x1001, 0x1003, 0x1100, 0x1200, 0x1300, 0x1500, 0x1700, 0x2000, 0x2100, 0x2200 }.Select(code => new CassandraServerException(code, "refused")),
            new CassandraConnectionLostException("The connection to the server is closed.", false) { LossWasTold = true },
            new CassandraConnectException("It could not be reached.", new CassandraConnectionLostException(lost, false)), new CassandraSignInException("Sign-in failed."),
            new CassandraValueException("No value was given for :a."), new CassandraProtocolException("junk") { MayHaveRun = true, Batch = true },
        ];
        foreach (var ex in others) Assert.DoesNotContain("this node", Text(ex), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_callers_token_stops_a_statement_like_a_cancel()
    {
        var arrived = new TaskCompletionSource();
        await using var server = Answering("INSERT", async (_, peer) => { arrived.SetResult(); await peer.StallAsync(); });
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        using var cancel = new CancellationTokenSource();
        var run = ReadAsync(Command(c, Write), cancel.Token);
        await arrived.Task.WaitAsync(Limit);
        await cancel.CancelAsync();
        Assert.IsType<CassandraStoppedException>(await Ends(run));
        Assert.Equal([CassandraErrors.StoppedMayWrite], messages);
        await Dropped(c);
    }

    [Fact]
    public async Task A_cancel_between_pages_ends_the_read_and_keeps_the_connection()
    {
        await using var server = new FakeCassandraServer { Respond = Numbers(100) };
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "SELECT n FROM t");
        await using (var r = await cmd.ExecuteReaderAsync(Bound()))
        {
            Assert.True(await r.ReadAsync(Bound()));
            cmd.Cancel();
            var ex = await Assert.ThrowsAsync<CassandraStoppedException>(() => r.ReadAsync(Bound()));
            Assert.False(ex.MayHaveRun);
            Assert.Equal(0, r.GetInt32(0)); // the row it stands on is still there
        }
        Assert.Empty(messages);
        Assert.Single(server.Statements);
        await StillUsable(c);
        // A late Cancel of a finished command does not touch the next one.
        var next = Command(c, "SELECT n FROM t");
        await using var other = await next.ExecuteReaderAsync(Bound());
        cmd.Cancel();
        var n = 0;
        while (await other.ReadAsync(Bound())) n++;
        Assert.Equal(100, n);
    }

    /// <summary>The write is decided: a Cancel that comes between its answer and the reading of it does not hide what happened.</summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)] // Core: its next step runs on the cancelled token, so the row is never asked for
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    public async Task A_cancel_after_a_conditional_write_was_answered_still_tells_the_answer(bool token, bool applied, bool read)
    {
        await using var server = Answering("INSERT", (_, peer) => peer.RowsAsync([("[applied]", "0004")], [[[applied ? (byte)1 : (byte)0]]]));
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "INSERT INTO t (k) VALUES (5) IF NOT EXISTS");
        cmd.Writes = true;
        using var cancel = new CancellationTokenSource();
        await using (var r = await cmd.ExecuteReaderAsync(cancel.Token))
        {
            if (token) await cancel.CancelAsync(); else cmd.Cancel();
            if (read)
            {
                Assert.True(await r.ReadAsync(cancel.Token));
                Assert.Equal(applied, r.GetBoolean(0));
                Assert.False(await r.ReadAsync(cancel.Token));
            }
        }
        Assert.Equal([applied ? CassandraErrors.AppliedAnyway : CassandraErrors.NotApplied], messages);
        await StillUsable(c);
    }

    /// <summary>
    /// The Cancel closes the connection after the answer was read: the answer no longer counts. With both, the run would say that
    /// the write is applied and, for the closed connection, that it may or may not be.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cancel_that_closes_the_connection_leaves_no_answer(bool applied)
    {
        await using var server = Answering("INSERT", (_, peer) => peer.RowsAsync([("[applied]", "0004")], [[[applied ? (byte)1 : (byte)0]]]));
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "INSERT INTO t (k) VALUES (1) IF NOT EXISTS");
        cmd.Writes = true;
        c.AnswerRead = cmd.Cancel;
        var ex = await Assert.ThrowsAsync<CassandraStoppedException>(() => cmd.ExecuteReaderAsync(Bound()));
        Assert.True(ex.MayHaveRun);
        Assert.True(CassandraErrors.OutcomeKnown(ex)); // the text below is all that is said
        Assert.Equal(ConnectionState.Closed, c.State);
        Assert.Equal([CassandraErrors.StoppedWrite], messages);
    }

    /// <summary>The caller could not show the answer (its window is gone): that error asks for the statement to be run again, so what it did is said.</summary>
    [Theory]
    [InlineData(true, false, new[] { CassandraErrors.AppliedNotShown })]
    [InlineData(true, true, new string[0])]
    [InlineData(false, false, new[] { CassandraErrors.NotApplied })]
    public async Task An_applied_write_whose_answer_was_not_taken_says_so(bool applied, bool taken, string[] told)
    {
        await using var server = Answering("INSERT", (_, peer) => peer.RowsAsync([("[applied]", "0004")], [[[applied ? (byte)1 : (byte)0]]]));
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        await using (var r = await Command(c, "INSERT INTO t (k) VALUES (5) IF NOT EXISTS").ExecuteReaderAsync(Bound()))
        {
            Assert.True(await r.ReadAsync(Bound()));
            if (taken) Assert.False(await r.NextResultAsync(Bound()));
        }
        Assert.Equal(told, messages);
    }

    /// <summary>
    /// The server's error and the Cancel at the same moment: the run says "cancelled" and drops the error, so what it says of the
    /// write is told as a message. A read has nothing to tell.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_refusal_that_meets_a_cancel_still_says_what_may_stand(bool writes, bool token)
    {
        await using var server = Answering("X", (_, peer) => peer.ErrorAsync(CqlError.Overloaded, "Too many requests."));
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        using var cancel = new CancellationTokenSource();
        var cmd = Command(c, "X");
        cmd.Writes = writes;
        c.AnswerRead = token ? cancel.Cancel : cmd.Cancel;
        var ex = await Assert.ThrowsAsync<CassandraServerException>(() => cmd.ExecuteReaderAsync(cancel.Token));
        Assert.Equal(writes ? ["Too many requests. " + CassandraErrors.PartlyWritten] : [], messages);
        Assert.True(CassandraErrors.OutcomeKnown(ex));
    }

    /// <summary>The sizes for an aggregate's page end early: as after any other reply that makes no sense, the connection is dropped, and nothing of the user's was sent.</summary>
    [Fact]
    public async Task Estimates_that_end_early_drop_the_connection()
    {
        await using var server = Answering("SELECT mean_partition_size", (_, peer) =>
            peer.SendAsync(Result, new Body().Int(2).Int(1).Int(2).String("system").String("size_estimates").String("mean_partition_size").Hex("0002").String("partitions_count").Hex("0002").Int(3)));
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "SELECT count(*) FROM ks.t");
        cmd.AggregateOf = ("ks", "t");
        var ex = await Assert.ThrowsAsync<CassandraProtocolException>(() => ReadAsync(cmd));
        Assert.False(ex.MayHaveRun);
        Assert.Empty(server.Statements);
        await Dropped(c);
    }

    /// <summary>§9: an answer that makes no sense says no more about a batch than none.</summary>
    [Theory]
    [InlineData(true, " Some of the batch may be applied.")]
    [InlineData(false, "")]
    public async Task An_unreadable_reply_to_a_batch_says_that_part_of_it_may_stand(bool batch, string more)
    {
        await using var server = Answering("BEGIN", (_, peer) => peer.SendAsync(Result, new Body().Int(99)));
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "BEGIN BATCH INSERT INTO t (k) VALUES (1) APPLY BATCH");
        (cmd.Writes, cmd.Batch) = (true, batch);
        var ex = await Assert.ThrowsAsync<CassandraProtocolException>(() => ReadAsync(cmd));
        Assert.StartsWith("The server sent a reply Querithm cannot read (", Text(ex));
        Assert.EndsWith(")." + more, Text(ex));
        Assert.True(CassandraErrors.Unanswered(ex));
        await Dropped(c);
    }

    /// <summary>§9: part of a batch may stand when its answer never came.</summary>
    [Theory]
    [InlineData(true, "The connection to the server was lost before it answered. Some of the batch may be applied." + OneNode)]
    [InlineData(false, "The connection to the server was lost before it answered." + OneNode)]
    public async Task A_batch_cut_by_a_lost_connection_may_be_half_done(bool batch, string message)
    {
        await using var server = Answering("BEGIN", (_, peer) => { peer.Drop(); return Task.CompletedTask; });
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "BEGIN BATCH INSERT INTO t (k) VALUES (1); INSERT INTO t (k) VALUES (2) APPLY BATCH");
        (cmd.Writes, cmd.Batch) = (true, batch);
        var ex = await Assert.ThrowsAsync<CassandraConnectionLostException>(() => ReadAsync(cmd));
        Assert.Equal((message, true, true, false), (Text(ex), ex.MayHaveRun, CassandraErrors.Unanswered(ex), CassandraErrors.OutcomeKnown(ex)));
        Assert.Single(server.Statements);
    }

    /// <summary>Cancel while the sizes for an aggregate's page are read: nothing of the user's had left, so nothing is said to go on.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancel_or_a_timeout_while_an_aggregates_page_is_chosen_ends_the_statement(bool timeout)
    {
        var arrived = new TaskCompletionSource();
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (!q.Text.Contains("size_estimates", StringComparison.Ordinal)) return false;
                arrived.SetResult();
                await peer.StallAsync();
                return true;
            },
        };
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "SELECT count(*) FROM ks.t", timeoutS: timeout ? 1 : 0);
        cmd.AggregateOf = ("ks", "t");
        var run = ReadAsync(cmd);
        await arrived.Task.WaitAsync(Limit);
        if (!timeout) cmd.Cancel();
        var ex = Assert.IsAssignableFrom<CassandraStoppedException>(await Ends(run));
        Assert.Equal((timeout, false), (ex is CassandraTimeoutException, ex.MayHaveRun));
        Assert.Empty(messages);
        Assert.Empty(server.Statements);
        await Dropped(c);
    }

    /// <summary>The same moment, and the connection is closed by something else than the statement's Cancel: the pool, or a run that would not stop.</summary>
    [Fact]
    public async Task A_connection_closed_as_the_answer_comes_leaves_no_answer()
    {
        await using var server = Answering("INSERT", (_, peer) => peer.RowsAsync([("[applied]", "0004")], [[[1]]]));
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        c.AnswerRead = c.Break;
        var ex = await Assert.ThrowsAsync<CassandraConnectionLostException>(() => Command(c, "INSERT INTO t (k) VALUES (1) IF NOT EXISTS").ExecuteReaderAsync(Bound()));
        Assert.True(ex.MayHaveRun);
        Assert.Equal(ConnectionState.Closed, c.State);
        Assert.Empty(messages);
    }

    /// <summary>A SELECT can give a column that name: it is no lightweight transaction, and a Cancel ends its reading.</summary>
    [Fact]
    public async Task A_read_with_a_column_named_applied_is_a_read()
    {
        await using var server = Answering("SELECT", (_, peer) => peer.RowsAsync([("[applied]", "0004")], [[[0]], [[1]]]));
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "SELECT ok AS \"[applied]\" FROM t");
        cmd.Writes = false;
        await using (var r = await cmd.ExecuteReaderAsync(Bound()))
        {
            Assert.True(await r.ReadAsync(Bound()));
            cmd.Cancel();
            await Assert.ThrowsAsync<CassandraStoppedException>(() => r.ReadAsync(Bound()));
        }
        Assert.Empty(messages);
        await StillUsable(c);
    }

    [Fact]
    public async Task A_cancel_while_a_page_is_on_its_way_drops_the_connection()
    {
        var pages = 0;
        var arrived = new TaskCompletionSource();
        await using var server = new FakeCassandraServer();
        server.Respond = async (q, peer) =>
        {
            if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal) || pages++ == 0) return await Numbers(100)(q, peer);
            arrived.SetResult();
            await peer.StallAsync();
            return true;
        };
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "SELECT n FROM t");
        var run = ReadAsync(cmd);
        await arrived.Task.WaitAsync(Limit);
        cmd.Cancel();
        Assert.IsType<CassandraStoppedException>(await Ends(run));
        Assert.Equal([CassandraErrors.Stopped], messages); // a second page is a read, whatever nobody said
        await Dropped(c);
    }

    [Fact]
    public async Task A_statement_cancelled_before_it_left_ran_nothing()
    {
        await using var server = new FakeCassandraServer();
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, Write);
        cmd.Cancel();
        var early = await Assert.ThrowsAsync<CassandraStoppedException>(() => ReadAsync(cmd));
        Assert.Equal((false, true), (CassandraErrors.Unanswered(early), CassandraErrors.OutcomeKnown(early)));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        Assert.False((await Assert.ThrowsAsync<CassandraStoppedException>(() => ReadAsync(Command(c, Write), cancelled.Token))).MayHaveRun);
        Assert.Empty(messages);
        Assert.Empty(server.Statements);
        await StillUsable(c);
    }

    [Fact]
    public async Task The_command_timeout_ends_a_statement_the_same_way()
    {
        await using var server = Answering("INSERT", (_, peer) => peer.StallAsync());
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var ex = Assert.IsType<CassandraTimeoutException>(await Ends(ReadAsync(Command(c, Write, timeoutS: 1))));
        Assert.Equal(("The statement ran longer than the query timeout (1 s) and was stopped.", true), (Text(ex), CassandraErrors.IsCancel(ex)));
        Assert.Equal([CassandraErrors.StoppedMayWrite], messages);
        await Dropped(c);
        Assert.Equal([Write], server.Statements);
    }

    /// <summary>The user scrolling, or a slow reader, is not the server being slow.</summary>
    [Fact]
    public async Task The_timeout_counts_only_the_time_spent_waiting_for_the_server()
    {
        await using var server = new FakeCassandraServer { Respond = Numbers(15) };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var timeoutS = (int)TestTime.Of(TimeSpan.FromSeconds(2)).TotalSeconds;
        await using var r = await Command(c, "SELECT n FROM t", timeoutS: timeoutS).ExecuteReaderAsync(Bound());
        Assert.True(await r.ReadAsync(Bound()));
        await Task.Delay(TimeSpan.FromSeconds(timeoutS + 0.3));
        var n = 1;
        while (await r.ReadAsync(Bound())) n++;
        Assert.Equal(15, n);
    }

    [Fact]
    public async Task Closing_the_connection_ends_the_wait_at_once()
    {
        var arrived = new TaskCompletionSource();
        await using var server = Answering("INSERT", async (_, peer) => { arrived.SetResult(); await peer.StallAsync(); });
        var (c, _) = await OpenAsync(server);
        var run = ReadAsync(Command(c, Write));
        await arrived.Task.WaitAsync(Limit);
        var second = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(Command(c, Write)));
        Assert.Equal("The connection is already running a statement.", second.Message);
        c.Close();
        Assert.IsType<CassandraConnectionLostException>(await Ends(run));
        await c.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => c.OpenAsync(Bound()));
        Assert.Single(server.Statements);
    }

    /// <summary>Which keyspace the connection is in is then unknown, and the pool would hand it to a tab on the old one.</summary>
    [Fact]
    public async Task An_answer_to_USE_that_is_none_drops_the_connection()
    {
        await using var server = Answering("USE", (_, peer) => peer.VoidAsync());
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        await Assert.ThrowsAsync<CassandraProtocolException>(() => c.ChangeDatabaseAsync("b", Bound()));
        await Dropped(c);
    }

    [Fact]
    public async Task An_answer_to_USE_that_names_another_keyspace_drops_the_connection()
    {
        await using var server = new FakeCassandraServer();
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        await c.ChangeDatabaseAsync("a", Bound());
        server.Respond = async (q, peer) =>
        {
            if (!q.Text.StartsWith("USE", StringComparison.Ordinal)) return false;
            await peer.SendAsync(Result, new Body().Int(3).String("zzz"));
            return true;
        };
        await Assert.ThrowsAsync<CassandraProtocolException>(() => c.ChangeDatabaseAsync("b", Bound()));
        await Dropped(c);
        Assert.Equal("a", c.Database); // where the tab's next connection starts
    }

    /// <summary>The reply is matched to the request that was sent, not to the last one that was written.</summary>
    [Fact]
    public async Task A_request_written_meanwhile_does_not_take_the_reply()
    {
        await using var server = new FakeCassandraServer();
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var sent = c.Request(CqlOpcode.Query);
        sent.LongString("SELECT release_version FROM system.local\n");
        CassandraConnection.WriteParameters(sent, CqlConsistency.LocalOne, null, null, 100, null);
        c.Request(CqlOpcode.Query);
        using (var reply = await c.ExchangeAsync(sent, null, false, null, Bound())) Assert.Equal((CqlOpcode.Result, sent.StreamId), (reply.Opcode, reply.StreamId));
        await StillUsable(c);
    }

    // ---------------------------------------------------------------- prepared statements

    static CassandraCommand WithValue(CassandraConnection c, string value = "1")
    {
        var cmd = Command(c, "INSERT INTO t (k) VALUES (:k)");
        var p = cmd.CreateParameter();
        (p.ParameterName, p.Value, cmd.HasQuestionMarks) = (":k", value, false);
        cmd.Parameters.Add(p);
        return cmd;
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task A_statement_the_server_forgot_is_prepared_once_more(int times, bool runs)
    {
        var forgot = 0;
        byte id = 0;
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (q.Opcode == Prepare) { await peer.PreparedAsync([++id], ("k", "0009")); return true; }
                if (q.Opcode != Execute || forgot++ >= times) return false;
                await peer.ErrorAsync(CqlError.Unprepared, "Prepared query with ID … not found", b => b.ShortBytes(q.PreparedId));
                return true;
            },
        };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        if (runs) await ReadAsync(WithValue(c));
        else Assert.Equal(CqlError.Unprepared, (await Assert.ThrowsAsync<CassandraServerException>(() => ReadAsync(WithValue(c)))).Code);
        Assert.Equal([(Prepare, 0), (Execute, 1), (Prepare, 0), (Execute, 2)], server.Requests.TakeLast(4).Select(q => (q.Opcode, q.Opcode == Execute ? q.PreparedId[0] : 0)));
        await StillUsable(c);
    }

    [Theory]
    [InlineData("0009", "000d")]
    [InlineData("003000016b00017500010001610009", "003000016b00017500010001620009")] // the type u, dropped and created again with other fields
    public async Task A_marker_of_another_type_after_preparing_again_is_not_sent_the_old_value(string before, string after)
    {
        var prepared = 0;
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (q.Opcode == Prepare) { await peer.PreparedAsync([1], ("k", prepared++ == 0 ? before : after)); return true; }
                if (q.Opcode != Execute) return false;
                await peer.ErrorAsync(CqlError.Unprepared, "x", b => b.ShortBytes(q.PreparedId));
                return true;
            },
        };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        Assert.Equal("The table's columns changed while the statement ran. Run it again.", Text(await Assert.ThrowsAsync<CassandraValueException>(() => ReadAsync(WithValue(c, before.Length > 4 ? "{a: 1}" : "1")))));
        Assert.Single(server.Requests, q => q.Opcode == Execute);
        await StillUsable(c);
    }

    // ---------------------------------------------------------------- schema agreement

    [Fact]
    public async Task Nodes_that_do_not_agree_after_a_schema_change_are_told_of()
    {
        await using var server = Answering("CREATE", (_, peer) => peer.SchemaChangeAsync());
        server.Peers.Add((IPAddress.Parse("192.0.2.7"), Guid.NewGuid()));
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        c.AgreementLimit = TimeSpan.FromMilliseconds(500);
        Assert.Empty(await ReadAsync(Command(c, "CREATE TABLE t (k int PRIMARY KEY)")));
        Assert.Equal([CassandraErrors.NotAgreed], messages);
        Assert.Single(server.Statements);
        await StillUsable(c);
        Assert.Equal(TimeSpan.FromSeconds(10), new CassandraConnection(Settings(server)).AgreementLimit);
    }

    /// <summary>A Cancel without a token to go with it: the check has no request of the command's to close.</summary>
    [Fact]
    public async Task A_cancel_ends_the_wait_for_the_nodes_and_keeps_the_connection()
    {
        CassandraCommand cmd = null!;
        await using var server = new FakeCassandraServer();
        server.Peers.Add((IPAddress.Parse("192.0.2.7"), Guid.NewGuid()));
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        c.AgreementLimit = Limit * 4;
        var looks = 0;
        server.Respond = async (q, peer) =>
        {
            if (q.Text.StartsWith("SELECT schema_version FROM system.peers", StringComparison.Ordinal) && ++looks == 2) cmd.Cancel();
            if (!q.Text.StartsWith("CREATE", StringComparison.Ordinal)) return false;
            await peer.SchemaChangeAsync();
            return true;
        };
        cmd = Command(c, "CREATE TABLE t (k int PRIMARY KEY)");
        Assert.Empty(await ReadAsync(cmd).WaitAsync(Limit));
        Assert.Equal([CassandraErrors.AgreementUnknown], messages);
        Assert.Equal(2, looks);
        await StillUsable(c);
    }

    [Theory]
    [InlineData("drop")]
    [InlineData("error")]
    [InlineData("hang-up")]
    [InlineData("garbage")]
    [InlineData("cancel")]
    [InlineData("silence")]
    public async Task A_check_that_fails_does_not_fail_the_schema_change(string how)
    {
        using var cancel = new CancellationTokenSource();
        await using var server = new FakeCassandraServer();
        server.Peers.Add((IPAddress.Parse("192.0.2.7"), Guid.NewGuid()));
        server.Respond = async (q, peer) =>
        {
            if (q.Text.StartsWith("CREATE", StringComparison.Ordinal)) { await peer.SchemaChangeAsync(); return true; }
            if (!q.Text.StartsWith("SELECT schema_version FROM system.peers", StringComparison.Ordinal)) return false;
            if (how == "drop") peer.Drop();
            else if (how == "error") await peer.ErrorAsync(CqlError.ReadTimeout, "x");
            else if (how == "hang-up") await peer.ErrorAsync(CqlError.Protocol, "x"); // after which a server hangs up
            else if (how == "garbage") await peer.RawAsync(Peer.Frame(Result, q.Stream, RowsBody([("schema_version", "000c")], [[new byte[16]]]).ToArray()[..^8]));
            else
            {
                if (how == "cancel") await cancel.CancelAsync();
                await peer.StallAsync();
            }
            return true;
        };
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        Assert.Equal(TimeSpan.FromSeconds(5), c.AgreementGrace);
        if (how == "silence") c.AgreementLimit = c.AgreementGrace = TimeSpan.FromMilliseconds(300);
        await using (var r = await Command(c, "CREATE TABLE t (k int PRIMARY KEY)").ExecuteReaderAsync(cancel.Token)) Assert.Equal(0, r.FieldCount);
        Assert.Equal([CassandraErrors.AgreementUnknown], messages);
        Assert.Single(server.Statements);
        Assert.Equal(how == "error" ? ConnectionState.Open : ConnectionState.Closed, c.State);
        if (how == "error") return;
        // The next statement of the run: only a loss (or a server that fell silent), which the warning did not name, is told here, with what to do.
        var next = await Assert.ThrowsAsync<CassandraConnectionLostException>(() => Command(c, "INSERT INTO t (k) VALUES (1)").ExecuteReaderAsync());
        Assert.False(next.MayHaveRun);
        Assert.Equal("The connection to the server is closed." + (how is "drop" or "silence" ? OneNode : ""), Text(next));
    }
}
