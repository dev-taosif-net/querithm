// Spike S0, docs/plans/redis.md §10. Throwaway: one mode per question, run as `dotnet run -- <work folder> <mode> [server prefix]`.
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

var work = args[0];
var mode = args[1];
var servers = Server.All(work).Where(s => args.Length < 3 || s.Name.StartsWith(args[2], StringComparison.Ordinal)).ToArray();
Func<Server, StringBuilder, Task> ask = mode switch
{
    "types" => Q.TypesAsync,
    "quotes" => Q.QuotesAsync,
    "signin" => Q.SignInAsync,
    "wrongport" => Q.WrongPortAsync,
    "role" => Q.RoleAsync,
    "select" => Q.SelectAsync,
    "touch" => Q.TouchAsync,
    "start" => Q.StartAsync,
    "load" => Q.LoadAsync,
    "big" => Q.BigAsync,
    "cancel" => Q.CancelAsync,
    "lose" => Q.LoseAsync,
    "scan" => Q.ScanAsync,
    "stall" => Q.StallAsync,
    "inline" => Q.InlineAsync,
    "misc" => Q.MiscAsync,
    "valid" => Q.ValidAsync,
    "again" => Q.AgainAsync,
    _ => throw new ArgumentException(mode),
};
// The modes that take times run one server after the other, so that they do not disturb each other.
var timed = mode is "start" or "load" or "big" or "cancel" or "scan";
var tasks = new List<Task>();
foreach (var s in servers)
{
    var t = Task.Run(async () =>
    {
        var log = new StringBuilder($"== {s.Name} / {mode}\n");
        try { await ask(s, log); }
        catch (Exception e) { log.Append("FAILED ").AppendLine(e.ToString()); }
        lock (Console.Out) Console.Write(log);
    });
    if (timed) await t;
    tasks.Add(t);
}
await Task.WhenAll(tasks);

static class Q
{
    static byte[] U(string s) => Encoding.UTF8.GetBytes(s);
    static string One(string s) => s.TrimEnd('\n').Replace("\n", " | ");
    /// <summary>redis-cli 6.2 puts no line break before a nested value of a map; the content is the same.</summary>
    static string Flat(string s) { while (s.Contains("=> \n ")) s = s.Replace("=> \n ", "=> \n"); return s.Replace("=> \n", "=> "); }
    static string Cut(string s, int n = 150) => s.Length <= n ? s : s[..n] + "…";

    /// <summary>What redis-cli in the container prints for each group of lines, as on a terminal, in RESP3.</summary>
    static async Task<string[]> CliAsync(Server s, List<byte[][]> groups)
    {
        var psi = new ProcessStartInfo("docker") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.Latin1 };
        psi.Environment["REDISCLI_AUTH"] = s.Password ?? "";
        string[] a = ["exec", "-i", .. s.Password == null ? Array.Empty<string>() : ["-e", "REDISCLI_AUTH"], s.Container,
            s.Name.StartsWith("valkey", StringComparison.Ordinal) ? "valkey-cli" : "redis-cli", "-3", "--no-raw",
            .. s.Tls ? new[] { "--tls", "--cacert", "/etc/s0/ca.crt" } : [], .. s.User == null ? Array.Empty<string>() : ["--user", s.User]];
        foreach (var x in a) psi.ArgumentList.Add(x);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        var ms = new MemoryStream();
        for (var i = 0; i < groups.Count; i++)
        {
            foreach (var line in groups[i]) { ms.Write(line); ms.WriteByte((byte)'\n'); }
            ms.Write(U($"ECHO @@{i}@@\n"));
        }
        try { await p.StandardInput.BaseStream.WriteAsync(ms.ToArray()); p.StandardInput.Close(); } catch (IOException) { }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await p.WaitForExitAsync(limit.Token); } catch (OperationCanceledException) { p.Kill(); }
        var text = await stdout;
        var err = await stderr;
        var result = new string[groups.Count];
        var at = 0;
        for (var i = 0; i < groups.Count; i++)
        {
            var mark = $"\"@@{i}@@\"\n";
            var end = text.IndexOf(mark, at, StringComparison.Ordinal);
            if (end < 0) { result[i] = "<redis-cli ended: " + One(text[at..] + err) + ">"; at = text.Length; continue; }
            result[i] = text[at..end];
            at = end + mark.Length;
        }
        return result;
    }

    static async Task<string> OursAsync(Conn c, byte[][] lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            var parsed = Line.Split(line);
            if (parsed == null) { sb.Append("Invalid argument(s)\n"); continue; }
            if (parsed.Length == 0) continue;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await c.SendRawAsync(Conn.Encode([parsed]), limit.Token);
            sb.Append(Out.Tty(await c.In.ReadAsync(limit.Token)));
        }
        return sb.ToString();
    }

    static async Task RunAsync(Conn c, params string[] lines)
    {
        foreach (var l in lines)
        {
            var r = await OursAsync(c, [U(l)]);
            if (r.StartsWith("(error)", StringComparison.Ordinal) || r.StartsWith("Invalid", StringComparison.Ordinal)) throw new InvalidOperationException($"{Cut(l)} -> {r}");
        }
    }

    // ---- question 1
    public static async Task TypesAsync(Server s, StringBuilder log)
    {
        using var c = await Conn.OpenAsync(s, 3);
        await RunAsync(c, "FLUSHDB", "SELECT 0", "FLUSHDB", "SET c 1",
            "SET s:text hello", "SET s:empty \"\"", "SET s:bin \"\\x00\\xff\\xfe\\r\\n\\\"\\\\\\a\\b\\t\"", "SET s:utf8 \"বাংলা é 😀\"", "SET s:num 007",
            "RPUSH l a \"\" \"\\x00\\x01\" \"line\\nbreak\"", "RPUSH long " + string.Join(' ', Enumerable.Range(1, 120)),
            "HSET h f1 v1 f2 \"\" \"\\xff\" \"\\x00\"", "HSET many " + string.Join(' ', Enumerable.Range(1, 24).Select(i => $"f{i} v{i}")),
            "SADD st a b c", "ZADD z 1 a 2.5 b 1e300 c +inf d -inf e 0.1 f 3 g 12345678901234567890 h",
            "XADD x 1-1 f v", "XADD x 1-2 f v g \"\\xff\"", "GEOADD g 13.361389 38.115556 Palermo 15.087269 37.502669 Catania");
        string[][] groups =
        [
            ["GET s:text"], ["GET s:empty"], ["GET s:bin"], ["GET s:utf8"], ["GET s:num"], ["GET none"], ["STRLEN s:bin"],
            ["LRANGE l 0 -1"], ["LRANGE none 0 -1"], ["LRANGE long 0 -1"], ["LPOP none"], ["LPOP none 2"],
            ["HGETALL h"], ["HGETALL none"], ["HGETALL many"], ["HMGET h f1 none f2"], ["HRANDFIELD none"], ["MGET s:text none l"],
            ["SMEMBERS st"], ["SMEMBERS none"], ["SISMEMBER st a"], ["SMISMEMBER st a q"],
            ["ZRANGE z 0 -1"], ["ZRANGE z 0 -1 WITHSCORES"], ["ZSCORE z a"], ["ZSCORE z b"], ["ZSCORE z c"], ["ZSCORE z d"], ["ZSCORE z e"], ["ZSCORE z f"], ["ZSCORE z h"], ["ZSCORE z none"], ["ZPOPMIN none"],
            ["XRANGE x - +"], ["XREAD COUNT 5 STREAMS x 0"], ["XREAD COUNT 5 STREAMS none 0"], ["XINFO STREAM x"], ["XLEN x"],
            ["GEOPOS g Palermo none"], ["GEODIST g Palermo Catania km"], ["GEOSEARCH g FROMLONLAT 15 37 BYRADIUS 200 km ASC WITHCOORD WITHDIST"],
            ["SCAN 0 COUNT 100"], ["HSCAN h 0"], ["SSCAN st 0"], ["ZSCAN z 0"],
            ["TYPE l"], ["TTL s:text"], ["TTL none"], ["OBJECT ENCODING l"], ["OBJECT HELP"],
            ["CONFIG GET maxmemory*"], ["CONFIG GET none"], ["COMMAND INFO get nosuch"], ["COMMAND GETKEYS MSET a 1 b 2"], ["COMMAND COUNT"], ["ACL WHOAMI"], ["ACL CAT"], ["INFO keyspace"], ["MEMORY DOCTOR"],
            ["LPUSH s:text x"], ["NOSUCH a b"], ["GET"], ["INCR s:text"], ["PING"], ["PING \"a b\""], ["ECHO \"\""],
            ["EVAL \"return {1,'a',{2,{3,{}}},false,'z'}\" 0"], ["EVAL \"return {}\" 0"], ["EVAL \"return nil\" 0"], ["EVAL \"return {ok='fine'}\" 0"], ["EVAL \"return {err='MY bad'}\" 0"], ["EVAL \"return 3.99\" 0"],
            ["EVAL \"redis.setresp(3); return {double=3.25}\" 0"], ["EVAL \"redis.setresp(3); return {map={a=1}}\" 0"], ["EVAL \"redis.setresp(3); return {map={a={set={x=true}}}}\" 0"],
            ["EVAL \"redis.setresp(3); return {map={a={map={b={1,2,{3}}}}}}\" 0"], ["EVAL \"redis.setresp(3); return {set={x=true}}\" 0"], ["EVAL \"redis.setresp(3); return true\" 0"], ["EVAL \"redis.setresp(3); return false\" 0"],
            ["DEBUG PROTOCOL string"], ["DEBUG PROTOCOL integer"], ["DEBUG PROTOCOL double"], ["DEBUG PROTOCOL null"], ["DEBUG PROTOCOL array"], ["DEBUG PROTOCOL set"], ["DEBUG PROTOCOL map"],
            ["DEBUG PROTOCOL push"], ["DEBUG PROTOCOL verbatim"], ["DEBUG PROTOCOL true"], ["DEBUG PROTOCOL false"],
            ["MULTI", "SET c 0", "INCR c", "LPUSH c x", "HGETALL h", "GET none", "GET s:empty", "EXEC"], ["MULTI", "SET c 1", "DISCARD"], ["MULTI", "NOSUCH", "SET c 2", "EXEC"], ["MULTI", "EXEC"], ["EXEC"],
        ];
        var bytes = groups.Select(g => g.Select(U).ToArray()).ToList();
        var theirs = await CliAsync(s, bytes);
        var same = 0;
        for (var i = 0; i < groups.Length; i++)
        {
            var ours = await OursAsync(c, bytes[i]);
            if (ours == theirs[i] || Flat(ours) == Flat(theirs[i]) || (groups[i][0].StartsWith("INFO", StringComparison.Ordinal) || groups[i][0].StartsWith("MEMORY", StringComparison.Ordinal)) && ours.Replace("\r", "").Trim() == theirs[i].Replace("\r", "").Trim()) same++;
            else log.AppendLine($"  DIFF {Cut(groups[i][0], 70)}\n    ours   {Cut(One(ours), 260)}\n    theirs {Cut(One(theirs[i]), 260)}");
        }
        log.AppendLine($"  {same} of {groups.Length} groups equal; pushes dropped {c.In.Pushes}, attributes dropped {c.In.Attributes}");

        // Alone, because redis-cli may not survive it.
        byte[][] attrib = [U("DEBUG PROTOCOL attrib")];
        log.AppendLine($"  attributes: ours {One(await OursAsync(c, attrib))}; redis-cli {Cut(One((await CliAsync(s, [attrib]))[0]))}");
        byte[][] big = [U("DEBUG PROTOCOL bignum")];
        log.AppendLine($"  big number: ours {One(await OursAsync(c, big))}; redis-cli {Cut(One((await CliAsync(s, [big]))[0]))}");
        // EXEC after a watched key changed: a null reply.
        using var other = await Conn.OpenAsync(s);
        await c.CallAsync("WATCH", "c");
        await other.CallAsync("SET", "c", "9");
        await c.CallAsync("MULTI");
        await c.CallAsync("SET", "c", "10");
        log.AppendLine($"  EXEC after a watched key changed: {One(Out.Tty(await c.CallAsync("EXEC")))}");
        // A quoted Lua script over several lines, one argument.
        log.AppendLine($"  a quoted argument over three lines: {One(await OursAsync(c, [U("EVAL \"local a = 1\nlocal b = 2\nreturn a + b\" 0")]))}");
    }

    // ---- question 10
    static List<byte[]> QuoteLines(out int byHand)
    {
        string[] hand =
        [
            "a", "a b", "  a   b  ", "a\tb", "\"\"", "''", "\"\" ''", "\"a b\" c", "'a b' c", "\"a\"b", "'a'b", "a\"b\"", "a'b'", "a\"b c\"d", "\"a", "'a", "a\"", "a'", "\"a\\\"", "'a\\'", "'a\\'b'", "\"a\\\"b\"",
            "\"\\n\\r\\t\\b\\a\"", "'\\n\\r'", "\"\\x41\\x00\\xff\"", "\"\\x4\"", "\"\\xg1\"", "\"\\X41\"", "\\x41", "a\\ b", "\\\"a", "\"\\\\\"", "\"\\", "'\\\\'", "'it\\'s'", "\"it's\"", "'say \"x\"'", "a;b", "a ; b", "#a", "a #b", "-- a", "/* a */", "$1", "`a b`",
            "é", "\"é\"", "বাংলা 'বা ং'", "😀", "\"a\"\t\"b\"", "\"a\"\"b\"", "'a''b'", "'a' 'b'", "{\"a\":1}", "'{\"a\": \"b c\"}'", "\"{\\\"a\\\": 1}\"", "a=b", "*", "a\vb", "a\fb", "\"\\q\"", "\"\\0\"",
        ];
        var rnd = new Random(20261226);
        string[] parts = ["\"", "\"", "'", "'", "\\", "\\", " ", " ", "\t", "a", "x", "4", "1", "n", "f", "\\x", "\\\"", "\\'", "é", ";", "#", "\\x0"];
        var lines = hand.Select(U).ToList();
        while (lines.Count < 3000)
        {
            var ms = new MemoryStream();
            for (var i = rnd.Next(1, 14); i > 0; i--)
                if (rnd.Next(20) == 0) ms.WriteByte((byte)rnd.Next(128, 256)); else ms.Write(U(parts[rnd.Next(parts.Length)]));
            lines.Add(ms.ToArray());
        }
        byHand = hand.Length;
        return lines;
    }

    /// <summary>The server's own splitter as the oracle: each line goes to it as an inline command, with no client program between.</summary>
    public static async Task InlineAsync(Server s, StringBuilder log)
    {
        var lines = QuoteLines(out _);
        using var ours = await Conn.OpenAsync(s);
        int same = 0, shown = 0, stricter = 0, other = 0;
        var c = await Conn.OpenAsync(s);
        try
        {
            foreach (var line in lines)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await c.SendRawAsync([.. "EVAL \"return ARGV\" 0 "u8, .. line, 13, 10], limit.Token);
                string server;
                try { server = Out.Tty(await c.In.ReadAsync(limit.Token)); }
                catch (Exception e) when (e is IOException or EndOfStreamException) { server = "closed\n"; }
                if (server == "closed\n" || server.Contains("unbalanced", StringComparison.OrdinalIgnoreCase))
                {
                    server = "Invalid argument(s)\n"; // the server closes the connection after this error
                    c.Dispose();
                    c = await Conn.OpenAsync(s);
                }
                var mine = await OursAsync(ours, [[.. "EVAL \"return ARGV\" 0 "u8, .. line]]);
                if (mine == server) { same++; continue; }
                if (mine.StartsWith("Invalid", StringComparison.Ordinal)) stricter++; else other++;
                if (shown++ < 3 || !mine.StartsWith("Invalid", StringComparison.Ordinal)) log.AppendLine($"  DIFF {Out.Quoted(line)}\n    ours   {One(mine)}\n    server {Cut(One(server))}");
            }
        }
        finally { c.Dispose(); }
        log.AppendLine($"  inline: {same} of {lines.Count} equal; refused by us and taken by the server {stricter}; other differences {other}");
    }

    /// <summary>Lines that are all valid: arguments of any bytes, written in one of the three ways, against the server's inline splitter.</summary>
    public static async Task ValidAsync(Server s, StringBuilder log)
    {
        var rnd = new Random(20261228);
        using var c = await Conn.OpenAsync(s);
        int same = 0, other = 0, args = 0;
        for (var n = 0; n < 3000; n++)
        {
            var line = new MemoryStream();
            line.Write("EVAL \"return ARGV\" 0"u8);
            var want = new List<byte[]>();
            for (var k = rnd.Next(1, 6); k > 0; k--)
            {
                var arg = new byte[rnd.Next(0, 12)];
                for (var i = 0; i < arg.Length; i++) arg[i] = rnd.Next(3) == 0 ? (byte)rnd.Next(256) : (byte)rnd.Next(32, 127);
                line.Write(U(new[] { " ", "  ", "\t" }[rnd.Next(3)]));
                var way = rnd.Next(3);
                if (way == 2) { arg = [.. arg.Where(b => b is > 32 and < 127 and not (byte)'"' and not (byte)'\'')]; if (arg.Length == 0) arg = [(byte)'x']; line.Write(arg); }
                else if (way == 1) { arg = [.. arg.Where(b => b is not (0 or 10 or 13 or 92 or 255))]; line.WriteByte((byte)'\''); foreach (var b in arg) { if (b == '\'') line.WriteByte((byte)'\\'); line.WriteByte(b); } line.WriteByte((byte)'\''); }
                else line.Write(U(Out.Quoted(arg)));
                want.Add(arg);
                args++;
            }
            var bytes = line.ToArray();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await c.SendRawAsync([.. bytes, 13, 10], limit.Token);
            var got = await c.In.ReadAsync(limit.Token);
            var ours = Line.Split(bytes)?.Skip(3).ToList();
            var ok = ours != null && got.Items != null && ours.Count == want.Count && got.Items.Count == want.Count
                && want.Zip(ours).All(x => x.First.AsSpan().SequenceEqual(x.Second)) && want.Zip(got.Items).All(x => x.First.AsSpan().SequenceEqual(x.Second.Bytes));
            if (ok) same++; else if (other++ < 4) log.AppendLine($"  DIFF {Out.Quoted(bytes)}\n    server {Cut(One(Out.Tty(got)))}");
        }
        log.AppendLine($"  valid lines: {same} of 3000 give the same {args} arguments as written, by our splitter and by the server's; {other} differ");
    }

    /// <summary>What the review of the answers asked for: the socket closed with no token, and a large GET with nothing before it in the process.</summary>
    public static async Task AgainAsync(Server s, StringBuilder log)
    {
        using var other = await Conn.OpenAsync(s, 2);
        async Task Close(string what, params string[] cmd)
        {
            var times = new List<double>();
            for (var i = 0; i < 20; i++)
            {
                using var a = await Conn.OpenAsync(s, 2);
                await a.SendAsync([cmd]);
                var read = a.In.ReadAsync(CancellationToken.None).AsTask();
                await Task.Delay(50);
                if (read.IsCompleted) { log.AppendLine($"  {what}: ended before the close: {Cut(One(Out.Tty(await read)), 80)}"); return; }
                var w = Stopwatch.StartNew();
                a.Abort();
                try { await read.WaitAsync(TimeSpan.FromSeconds(10)); } catch (TimeoutException) { log.AppendLine($"  {what}: STILL WAITING 10 s after the close"); return; } catch (Exception) { }
                times.Add(w.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            log.AppendLine($"  {what}, socket closed and no token, 20 times: median {times.At(.5):0.00} ms, max {times[^1]:0.00} ms");
        }
        await Close("BLPOP none 0", "BLPOP", "none", "0");
        await Close("WAIT 1 0", "WAIT", "1", "0");
        await Close("BLMOVE none none2 LEFT LEFT 0", "BLMOVE", "none", "none2", "LEFT", "LEFT", "0");
        await other.CallAsync("SETRANGE", "z50", (50 * 1024 * 1024 - 1).ToString(), "x"); // made on the server, so nothing large was in this process
        GC.Collect();
        using var me = Process.GetCurrentProcess();
        long start = me.WorkingSet64, heap = GC.GetTotalMemory(true), allocated = GC.GetTotalAllocatedBytes(true);
        var got = await other.CallAsync("GET", "z50");
        me.Refresh();
        log.AppendLine($"  GET of {got.Bytes!.Length / 1048576} MB alone: working set {start / 1048576} -> {me.WorkingSet64 / 1048576} MB (peak {me.PeakWorkingSet64 / 1048576}), allocated {(GC.GetTotalAllocatedBytes(true) - allocated) / 1048576} MB, heap before {heap / 1048576} MB");
        await other.CallAsync("UNLINK", "z50");
    }

    // ---- the two questions by hand, and what the plan's design needs to know
    public static async Task MiscAsync(Server s, StringBuilder log)
    {
        using var c = await Conn.OpenAsync(s, 7);
        await RunAsync(c, "FLUSHDB", "SET a 1", "HSET h f v");
        async Task Show(params string[] cmd) => log.AppendLine($"  {string.Join(' ', cmd)}: {Cut(One(Out.Tty(await c.CallAsync(cmd))), 260)}");
        await Show("SCAN", "0", "COUNT", "100", "TYPE", "nosuchtype");
        await Show("SCAN", "0", "COUNT", "100", "TYPE", "HASH");
        await Show("SCAN", "0", "COUNT", "100", "TYPE", "ReJSON-RL");
        await Show("MODULE", "LIST");
        await Show("COMMAND", "COUNT");
        await Show("COMMAND", "INFO", "JSON.GET");
        await Show("COMMAND", "DOCS", "JSON.GET");
        await Show("COMMAND", "DOCS", "GET");
        var w = Stopwatch.StartNew();
        var at = c.In.BytesRead;
        var docs = await c.CallAsync("COMMAND", "DOCS");
        if (!docs.IsError)
        {
            var names = docs.Items!.Where((_, i) => i % 2 == 0).Select(n => n.Text).ToList();
            log.AppendLine($"  COMMAND DOCS, all: {names.Count} commands, {(c.In.BytesRead - at) / 1024} KB, {w.Ms()}; with a dot in the name (modules): {names.Count(n => n.Contains('.'))}");
        }
        await Show("JSON.SET", "j", "$", "{\"a\":1}");
        await Show("TYPE", "j");
        await Show("SCAN", "0", "COUNT", "100", "TYPE", "ReJSON-RL");
        await Show("CONFIG", "GET", "databases");
        // A second sign-in attempt on the same connection, and the reader without SELECT.
        using var ro = await Conn.OpenAsync(s.AsReader(), hello: false);
        log.AppendLine($"  ro, HELLO alone: {Cut(One(Out.Tty(await ro.CallAsync("HELLO", "3", "AUTH", "ro", s.Ro, "SETNAME", "querithm"))), 120)}");
        // BLPOP waits in MULTI and in a script?
        await Show("BLPOP", "none", "0.05");
        using var m = await Conn.OpenAsync(s, 7);
        w.Restart();
        log.AppendLine($"  BLPOP none 0 inside MULTI: {One(await OursAsync(m, [U("MULTI"), U("BLPOP none 0"), U("EXEC")]))} after {w.Ms()}");
    }

    public static async Task QuotesAsync(Server s, StringBuilder log)
    {
        var lines = QuoteLines(out var byHand);
        var groups = lines.Select(l => new[] { (byte[])[.. "EVAL \"return ARGV\" 0 "u8, .. l] }).ToList();
        var theirs = await CliAsync(s, groups);
        using var c = await Conn.OpenAsync(s);
        int same = 0, refused = 0, shown = 0, stricter = 0;
        for (var i = 0; i < groups.Count; i++)
        {
            var ours = await OursAsync(c, groups[i]);
            if (ours.StartsWith("Invalid", StringComparison.Ordinal)) refused++;
            if (ours == theirs[i]) same++;
            else if (ours.StartsWith("Invalid", StringComparison.Ordinal) && !theirs[i].StartsWith("Invalid", StringComparison.Ordinal))
            {
                if (stricter++ < 6) log.AppendLine($"  STRICTER {Out.Quoted(lines[i])}\n    theirs {Cut(One(theirs[i]))}");
            }
            else if (shown++ < 6) log.AppendLine($"  DIFF {Out.Quoted(lines[i])}\n    ours   {One(ours)}\n    theirs {Cut(One(theirs[i]))}");
        }
        log.AppendLine($"  {same} of {groups.Count} lines equal ({byHand} by hand, the rest random; {refused} refused by us); {stricter} more are refused by us and accepted by the server's own client");
    }

    // ---- question 2
    public static async Task SignInAsync(Server s, StringBuilder log)
    {
        async Task Try(string what, Func<Task<string>> f)
        {
            try { log.AppendLine($"  {what}: {Cut(await f(), 230)}"); }
            catch (Exception e) { log.AppendLine($"  {what}: {e.GetType().Name}: {Cut(One(e.Message), 210)}"); }
        }
        async Task<string> Open(Server x)
        {
            using var c = await Conn.OpenAsync(x, 2);
            var items = c.Hello.Items!;
            var hello = string.Join(", ", Enumerable.Range(0, items.Count / 2).Select(i => $"{items[2 * i].Text}={items[2 * i + 1].Text}{(items[2 * i + 1].Items == null ? "" : "[]")}"));
            return $"user {(await c.CallAsync("ACL", "WHOAMI")).Text}; {hello}";
        }
        await Try("one write: HELLO 3 with sign-in, SETNAME, SELECT 2", () => Open(s));
        await Try("the same as ACL user ro", () => Open(s.AsReader()));
        await Try("wrong password", () => Open(s with { User = s.User ?? "default", Password = "wrong" }));
        await Try("no sign-in", async () =>
        {
            using var c = await Conn.OpenAsync(s, hello: false);
            var hello = await c.CallAsync("HELLO", "3");
            var ping = await c.CallAsync("PING");
            return $"HELLO 3 -> {(hello.IsError ? hello.Text : "accepted")}; PING -> {ping.Text}";
        });
        await Try("a password where none is needed (default user)", () => Open(s with { User = null, Password = s.Password ?? "anything" }));
        var times = new List<double>();
        for (var i = 0; i < 30; i++) { var w = Stopwatch.StartNew(); using var c = await Conn.OpenAsync(s); times.Add(w.Elapsed.TotalMilliseconds); }
        times.Sort();
        log.AppendLine($"  open a connection, 30 times: median {times.At(.5):0.0} ms, p95 {times.At(.95):0.0} ms");
        if (!s.Tls) return;
        async Task<string> Tls(string? ca, string host)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", s.Port);
            using var ssl = new System.Net.Security.SslStream(tcp.GetStream());
            await ssl.AuthenticateAsClientAsync(Conn.TlsOptions(ca, host));
            return $"accepted, {ssl.SslProtocol}, {ssl.NegotiatedCipherSuite}";
        }
        var pem = Path.Combine(s.Work, "ca.crt");
        await Try("TLS, our CA, right name", () => Tls(pem, "localhost"));
        await Try("TLS, our CA, wrong name", () => Tls(pem, "db.example.test"));
        await Try("TLS, system CAs only", () => Tls(null, "localhost"));
    }

    // ---- question 6
    public static async Task WrongPortAsync(Server s, StringBuilder log)
    {
        async Task<string> Once()
        {
            var w = Stopwatch.StartNew();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", s.Port, limit.Token);
            try
            {
                if (s.Tls)
                {
                    await tcp.GetStream().WriteAsync(Conn.Encode([Conn.Bytes("HELLO", "3")]), limit.Token);
                    var buf = new byte[200];
                    var n = await tcp.GetStream().ReadAsync(buf, limit.Token);
                    return (n == 0 ? "closed without an answer" : $"{n} bytes: {Out.Quoted(buf[..Math.Min(n, 60)])}") + (w.ElapsedMilliseconds < 1000 ? " (at once)" : $" (after {w.ElapsedMilliseconds / 1000} s)");
                }
                using var ssl = new System.Net.Security.SslStream(tcp.GetStream());
                await ssl.AuthenticateAsClientAsync(Conn.TlsOptions(null, "localhost"), limit.Token);
                return "accepted?";
            }
            catch (OperationCanceledException) { return "no answer in 8 s"; }
            catch (Exception e) { return $"{e.GetType().Name}: {Cut(One(e.Message), 160)}{(w.ElapsedMilliseconds < 1000 ? " (at once)" : $" (after {w.ElapsedMilliseconds / 1000} s)")}"; }
        }
        var all = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Once()));
        foreach (var g in all.GroupBy(x => x).OrderByDescending(g => g.Count())) log.AppendLine($"  {(s.Tls ? "plain HELLO to the TLS port" : "TLS greeting to the plain port")}, {g.Count()} of 40: {g.Key}");
        if (s.Tls) return;
        // The probe that could name the cause: a plain PING on a second connection.
        var p = Stopwatch.StartNew();
        using var plain = await Conn.OpenAsync(s, hello: false);
        log.AppendLine($"  plain PING without sign-in on a second connection: {(await plain.CallAsync("PING")).Text} after {p.Ms()}");
    }

    // ---- question 11
    public static async Task RoleAsync(Server s, StringBuilder log)
    {
        using var admin = await Conn.OpenAsync(s);
        await RunAsync(admin, "SELECT 0", "SET app:1 v", "SET other:1 v", "HSET app:h f v");
        using var c = await Conn.OpenAsync(s.AsReader());
        string[][] cmds =
        [
            ["SELECT", "0"], ["PING"], ["GET", "app:1"], ["GET", "other:1"], ["GET", "app:none"], ["HGETALL", "app:h"], ["TYPE", "app:1"], ["TYPE", "other:1"], ["TTL", "app:1"], ["MEMORY", "USAGE", "app:1"], ["OBJECT", "ENCODING", "app:1"],
            ["SCAN", "0", "COUNT", "1000", "MATCH", "*:1"], ["DBSIZE"], ["KEYS", "app:*"], ["INFO", "server"], ["CONFIG", "GET", "databases"], ["COMMAND", "COUNT"], ["COMMAND", "DOCS", "get"], ["ACL", "WHOAMI"], ["ACL", "GETUSER", "ro"],
            ["CLIENT", "ID"], ["CLIENT", "INFO"], ["CLIENT", "SETNAME", "x"], ["CLIENT", "NO-TOUCH", "ON"], ["CLIENT", "UNBLOCK", "1"], ["XREAD", "BLOCK", "1", "STREAMS", "app:none", "$"], ["SET", "app:1", "w"], ["MULTI"], ["EXEC"], ["EVAL_RO", "return 1", "0"],
        ];
        foreach (var cmd in cmds)
        {
            var r = await c.CallAsync(cmd);
            log.AppendLine($"  {string.Join(' ', cmd),-34} {Cut(One(Out.Tty(r)), 120)}");
        }
        await c.CallAsync("SELECT", "0");
    }

    static async Task<string> DbAsync(Conn c)
    {
        var info = (await c.CallAsync("CLIENT", "INFO")).Text;
        var at = info.IndexOf(" db=", StringComparison.Ordinal);
        return at < 0 ? "?" : info[(at + 4)..].Split(' ')[0];
    }

    // ---- question 7
    public static async Task SelectAsync(Server s, StringBuilder log)
    {
        using var c = await Conn.OpenAsync(s);
        async Task Case(string what, params string[] lines)
        {
            await c.CallAsync("SELECT", "0");
            var r = await OursAsync(c, [.. lines.Select(U)]);
            log.AppendLine($"  {what}: db {await DbAsync(c)} afterwards; replies {Cut(One(r), 170)}");
        }
        await Case("SELECT 5", "SELECT 5");
        await Case("SELECT 99", "SELECT 99");
        await Case("SELECT in MULTI … EXEC", "MULTI", "SELECT 5", "CLIENT INFO", "EXEC");
        await Case("SELECT 5, SELECT 99 in EXEC", "MULTI", "SELECT 5", "SELECT 99", "EXEC");
        await Case("SELECT in MULTI … DISCARD", "MULTI", "SELECT 5", "DISCARD");
        await Case("SELECT in an aborted EXEC", "MULTI", "SELECT 5", "NOSUCH", "EXEC");
        await Case("SELECT in a script", "EVAL \"redis.call('SELECT','5') return redis.call('DBSIZE')\" 0");
        await Case("SELECT in a script that then fails", "EVAL \"redis.call('SELECT','5') return redis.call('NOSUCH')\" 0");
        await Case("SELECT in a script in EXEC", "MULTI", "EVAL \"return redis.call('SELECT','5')\" 0", "EXEC");
        await Case("SELECT in a function", "FUNCTION LOAD REPLACE \"#!lua name=s0\\nredis.register_function('s0sel', function(k,a) return redis.call('SELECT','7') end)\"", "FCALL s0sel 0");
        log.AppendLine("  what a script may not call:");
        foreach (var cmd in new[] { "'MULTI'", "'AUTH','x'", "'HELLO','3'", "'RESET'", "'QUIT'", "'SUBSCRIBE','c'", "'MONITOR'", "'BLPOP','none','0'", "'CLIENT','REPLY','OFF'", "'WATCH','a'", "'EVAL','return 1','0'", "'SHUTDOWN'", "'DEBUG','SLEEP','0'", "'CONFIG','GET','maxmemory'", "'FLUSHDB'" })
        {
            await c.CallAsync("SELECT", "9");
            var r = await c.CallAsync("EVAL", $"return redis.call({cmd})", "0");
            log.AppendLine($"    {cmd,-26} {Cut(One(Out.Tty(r)), 120)}");
        }
    }

    // ---- question 8
    public static async Task TouchAsync(Server s, StringBuilder log)
    {
        using var c = await Conn.OpenAsync(s, 4);
        using var watch = await Conn.OpenAsync(s, 4);
        await RunAsync(c, "FLUSHDB");
        string[][] cmds =
        [
            ["TYPE", "K"], ["TTL", "K"], ["PTTL", "K"], ["EXISTS", "K"], ["MEMORY", "USAGE", "K"], ["OBJECT", "ENCODING", "K"], ["OBJECT", "IDLETIME", "K"], ["HLEN", "K"], ["HSCAN", "K", "0"], ["HGETALL", "K"], ["HGET", "K", "f"], ["DUMP", "K"],
            ["SCAN", "0", "COUNT", "1000"], ["SCAN", "0", "COUNT", "1000", "TYPE", "hash"], ["HTTL", "K", "FIELDS", "1", "f"], ["EVAL", "return redis.call('HGETALL', KEYS[1])", "1", "K"],
        ];
        foreach (var quiet in new[] { false, true })
        {
            if (quiet)
            {
                var r = await c.CallAsync("CLIENT", "NO-TOUCH", "ON");
                if (r.IsError) { log.AppendLine($"  CLIENT NO-TOUCH: {Cut(r.Text, 120)}"); return; }
            }
            for (var i = 0; i < cmds.Length; i++) await RunAsync(c, $"DEL k{i}", $"HSET k{i} f v");
            await Task.Delay(4000);
            var used = new List<string>();
            var not = new List<string>();
            for (var i = 0; i < cmds.Length; i++)
            {
                var r = await c.CallAsync([.. cmds[i].Select(a => a == "K" ? $"k{i}" : a)]);
                var idle = (await watch.CallAsync("OBJECT", "IDLETIME", $"k{i}")).Integer;
                var name = string.Join(' ', cmds[i].Take(cmds[i][0] is "MEMORY" or "OBJECT" ? 2 : 1)) + (cmds[i].Contains("TYPE") && cmds[i][0] == "SCAN" ? " … TYPE" : "") + (r.IsError ? " (error)" : "");
                (idle < 3 ? used : not).Add(name);
            }
            log.AppendLine($"  {(quiet ? "NO-TOUCH ON" : "as it is")}: marks as used: {(used.Count == 0 ? "none" : string.Join(", ", used))}; does not: {string.Join(", ", not)}");
        }
        log.AppendLine($"  NO-TOUCH OFF: {(await c.CallAsync("CLIENT", "NO-TOUCH", "OFF")).Text}");
    }

    static async Task<string> DockerAsync(params string[] a)
    {
        var psi = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var x in a) psi.ArgumentList.Add(x);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return ((await o) + (await e)).Trim();
    }

    // ---- question 12
    public static async Task StartAsync(Server s, StringBuilder log)
    {
        await DockerAsync("stop", "-t", "5", s.Container);
        var w = Stopwatch.StartNew();
        await DockerAsync("start", s.Container);
        while (true)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { using var c = await Conn.OpenAsync(s, ct: limit.Token); break; }
            catch (Exception) when (w.Elapsed < TimeSpan.FromSeconds(60)) { await Task.Delay(50); }
        }
        log.AppendLine($"  docker start to the first sign-in: {w.ElapsedMilliseconds} ms; memory {await DockerAsync("stats", "--no-stream", "--format", "{{.MemUsage}}", s.Container)}");
    }

    static async Task PipelineAsync(Conn c, int batches, Func<int, IEnumerable<string[]>> make)
    {
        for (var b = 0; b < batches; b++)
        {
            var cmds = make(b).ToList();
            await c.SendAsync(cmds);
            for (var i = 0; i < cmds.Count; i++)
            {
                var r = await c.In.ReadAsync(CancellationToken.None);
                if (r.IsError) throw new InvalidOperationException(r.Text);
            }
        }
    }

    // ---- question 12, and the data of 3, 4 and 9
    public static async Task LoadAsync(Server s, StringBuilder log)
    {
        using var c = await Conn.OpenAsync(s, 1);
        await RunAsync(c, "FLUSHALL");
        var w = Stopwatch.StartNew();
        await PipelineAsync(c, 1000, b => Enumerable.Range(b * 1000, 1000).Select(i => new[] { "SET", $"user:{i % 5000}:{i}", $"value-{i}" }));
        log.AppendLine($"  1M keys by SET, 1,000 in a write: {w.Elapsed.TotalSeconds:0.0} s; DBSIZE {(await c.CallAsync("DBSIZE")).Integer}");
        await c.CallAsync("SELECT", "2");
        w.Restart();
        await PipelineAsync(c, 1000, b => [["RPUSH", "biglist", .. Enumerable.Range(b * 1000, 1000).Select(i => $"item-{i:0000000}-abcdefgh")]]);
        await PipelineAsync(c, 1000, b => [["HSET", "bighash", .. Enumerable.Range(b * 1000, 1000).SelectMany(i => new[] { $"field-{i:0000000}", $"value-{i:0000000}" })]]);
        log.AppendLine($"  a list and a hash of 1M: {w.Elapsed.TotalSeconds:0.0} s; memory {await DockerAsync("stats", "--no-stream", "--format", "{{.MemUsage}}", s.Container)}");
    }

    static async Task<(double First, double All, long Bytes, long Count)> StreamAsync(Conn c, long stopAfter, params string[] cmd)
    {
        var w = Stopwatch.StartNew();
        var before = c.In.BytesRead;
        await c.SendAsync([cmd]);
        var (head, count) = await c.In.HeadAsync(CancellationToken.None);
        if (head.IsError) throw new InvalidOperationException(head.Text);
        double first = 0;
        var n = Math.Min(count, stopAfter);
        for (long i = 0; i < n; i++)
        {
            await c.In.ReadAsync(CancellationToken.None, 1);
            if (i == 999) first = w.Elapsed.TotalMilliseconds;
        }
        return (first, w.Elapsed.TotalMilliseconds, c.In.BytesRead - before, count);
    }

    // ---- question 3
    public static async Task BigAsync(Server s, StringBuilder log)
    {
        using var c = await Conn.OpenAsync(s, 2);
        await StreamAsync(c, long.MaxValue, "LRANGE", "biglist", "0", "9999"); // warm-up
        foreach (var cmd in new[] { new[] { "LRANGE", "biglist", "0", "-1" }, ["HGETALL", "bighash"] })
        {
            var runs = new List<(double First, double All, long Bytes, long Count)>();
            GC.Collect();
            using var me = Process.GetCurrentProcess();
            var start = me.WorkingSet64;
            long peakHeap = 0;
            using var stop = new CancellationTokenSource();
            var sampler = Task.Run(async () => { while (!stop.IsCancellationRequested) { peakHeap = Math.Max(peakHeap, GC.GetTotalMemory(false)); await Task.Delay(5); } });
            for (var i = 0; i < 5; i++) runs.Add(await StreamAsync(c, long.MaxValue, cmd));
            stop.Cancel();
            await sampler;
            me.Refresh();
            var f = runs.Select(r => r.First).Order().ToList();
            var a = runs.Select(r => r.All).Order().ToList();
            log.AppendLine($"  {cmd[0]} of {runs[0].Count} items, {runs[0].Bytes / 1048576.0:0.0} MB, 5 runs: first 1,000 items median {f[2]:0} ms (max {f[4]:0}), all median {a[2]:0} ms (max {a[4]:0}); peak managed heap {peakHeap / 1048576.0:0.0} MB, working set {start / 1048576} -> {me.WorkingSet64 / 1048576} MB");
        }
        // The row limit: 10,000 rows shown, the rest read and dropped, against a new connection.
        var opens = new List<double>();
        for (var i = 0; i < 20; i++) { var w = Stopwatch.StartNew(); using var x = await Conn.OpenAsync(s, 2); opens.Add(w.Elapsed.TotalMilliseconds); }
        opens.Sort();
        var sb = new StringBuilder();
        foreach (var total in new[] { 20_000, 60_000, 110_000, 260_000, 510_000, 1_000_000 })
        {
            var drains = new List<double>();
            long bytes = 0;
            for (var i = 0; i < 5; i++)
            {
                await StreamAsync(c, 10_000, "LRANGE", "biglist", "0", (total - 1).ToString());
                var at = c.In.BytesRead;
                var w = Stopwatch.StartNew();
                for (var k = 10_000; k < total; k++) await c.In.ReadAsync(CancellationToken.None, 1);
                drains.Add(w.Elapsed.TotalMilliseconds);
                bytes = c.In.BytesRead - at;
            }
            drains.Sort();
            sb.Append($" {bytes / 1048576.0:0.0} MB {drains[2]:0} ms;");
        }
        log.AppendLine($"  drop the rest, median of 5:{sb} a new connection median {opens.At(.5):0.0} ms, p95 {opens.At(.95):0.0} ms");
        // One large value.
        await c.CallAsync("SET", "bigvalue", new string('v', 50 * 1024 * 1024));
        var v = Stopwatch.StartNew();
        var got = await c.CallAsync("GET", "bigvalue");
        log.AppendLine($"  GET of a value of {got.Bytes!.Length / 1048576} MB: {v.ElapsedMilliseconds} ms");
        await c.CallAsync("UNLINK", "bigvalue");
    }

    // ---- question 4
    public static async Task CancelAsync(Server s, StringBuilder log)
    {
        using var other = await Conn.OpenAsync(s, 2);
        var limitName = s.Name.Contains("6.2", StringComparison.Ordinal) ? "lua-time-limit" : "busy-reply-threshold";
        await other.CallAsync("CONFIG", "SET", limitName, "1000");
        async Task Case(string what, int db, int waitMs, params string[] cmd)
        {
            using var a = await Conn.OpenAsync(s, db);
            var id = (await a.CallAsync("CLIENT", "ID")).Integer;
            using var cancel = new CancellationTokenSource();
            await a.SendAsync([cmd]);
            var read = a.In.ReadAsync(cancel.Token).AsTask();
            await Task.Delay(waitMs);
            var early = read.IsCompleted;
            var w = Stopwatch.StartNew();
            cancel.Cancel();
            a.Abort();
            try { await read; } catch (Exception) { }
            var ended = w.Elapsed.TotalMilliseconds;
            var ping = await other.CallAsync("PING");
            var answered = w.Elapsed.TotalMilliseconds;
            var extra = "";
            if (ping.IsError)
            {
                extra = $" ({Cut(ping.Text, 70)})";
                var opened = Stopwatch.StartNew();
                try { using var x = await Conn.OpenAsync(s, 2); extra += "; a new connection: opened"; } catch (Exception e) { extra += $"; a new connection: {Cut(One(e.Message), 60)}"; }
                var kill = await other.CallAsync("SCRIPT", "KILL");
                extra += $"; SCRIPT KILL: {Cut(kill.Text, 90)}";
                while ((await other.CallAsync("PING")).IsError && w.ElapsedMilliseconds < 30_000) await Task.Delay(50);
                extra += $"; server free after {w.ElapsedMilliseconds} ms";
            }
            var gone = -1.0;
            while (w.ElapsedMilliseconds < 35_000)
            {
                var list = (await other.CallAsync("CLIENT", "LIST")).Text;
                if (!list.Contains($"id={id} ", StringComparison.Ordinal)) { gone = w.Elapsed.TotalMilliseconds; break; }
                await Task.Delay(20);
            }
            log.AppendLine($"  {what}{(early ? " (HAD ENDED BEFORE THE CANCEL)" : "")}: our call ended after {ended:0.0} ms; another client's PING answered after {answered:0} ms{extra}; connection gone on the server after {(gone < 0 ? "more than 35 s" : $"{gone:0} ms")}");
        }
        await Case("KEYS * on 1M keys", 1, 20, "KEYS", "*");
        await Case("BLPOP none 0", 2, 200, "BLPOP", "none", "0");
        await Case("XREAD BLOCK 0", 2, 200, "XREAD", "BLOCK", "0", "STREAMS", "none", "$");
        await Case("EVAL, endless, nothing written", 2, 200, "EVAL", "while true do end", "0");
        await Case("EVAL, long, has written", 2, 200, "EVAL", "redis.call('SET','w','1') local i = 0 while i < 400000000 do i = i + 1 end return i", "0");
        await other.CallAsync("CONFIG", "SET", limitName, "5000");
    }

    // ---- question 5
    public static async Task LoseAsync(Server s, StringBuilder log)
    {
        var Rounds = int.Parse(Environment.GetEnvironmentVariable("S0_ROUNDS") ?? "300");
        var clock = Stopwatch.StartNew();
        var old = Environment.GetEnvironmentVariable("S0_OLD") == "1"; // the first version of the wait, which hung twice
        using var push = await Conn.OpenAsync(s, 5);
        using var side = await Conn.OpenAsync(s, 5);
        await push.CallAsync("DEL", "q");
        static void Spin(double ms) { var w = Stopwatch.StartNew(); while (w.Elapsed.TotalMilliseconds < ms) { } }
        foreach (var unblock in new[] { false, true })
        {
            var rnd = new Random(7);
            int firstLine = 0, got = 0, kept = 0, lost = 0, ended = 0, late = 0;
            for (var i = 0; i < Rounds; i++)
            {
                using var a = await Conn.OpenAsync(s, 5);
                var id = (await a.CallAsync("CLIENT", "ID")).Integer.ToString();
                using var cancel = new CancellationTokenSource();
                await a.SendAsync([["BLPOP", "q", "0"]]);
                var read = a.In.ReadAsync(cancel.Token).AsTask();
                var waited = Stopwatch.StartNew();
                while (true)
                {
                    var list = (await side.CallAsync("CLIENT", "LIST", "TYPE", "NORMAL")).Text;
                    if (list.Split('\n').Any(l => (old ? l.StartsWith($"id={id} ", StringComparison.Ordinal) : l.Contains($"id={id} ", StringComparison.Ordinal)) && l.Contains("cmd=blpop", StringComparison.Ordinal))) { if (list.StartsWith($"txt:id={id} ", StringComparison.Ordinal)) firstLine++; break; }
                    if (waited.ElapsedMilliseconds > 3000) throw new TimeoutException($"round {i}, unblock {unblock}: client {id} never shown as waiting; our read {read.Status} {(read.IsCompletedSuccessfully ? Out.Tty(read.Result) : "")}\n{list}");
                }
                double d1 = rnd.NextDouble() * 2, d2 = rnd.NextDouble() * 2;
                var pushing = Task.Run(async () => { Spin(d1); await push.CallAsync("RPUSH", "q", "x"); });
                Reply? reply = null;
                Spin(d2);
                var before = read.IsCompleted;
                if (unblock)
                {
                    await side.CallAsync("CLIENT", "UNBLOCK", id);
                    reply = await read.WaitAsync(TimeSpan.FromSeconds(5));
                }
                else
                {
                    cancel.Cancel();
                    a.Abort();
                    try { reply = await read; } catch (Exception) { }
                }
                await pushing;
                var left = (await push.CallAsync("LLEN", "q")).Integer;
                await push.CallAsync("DEL", "q");
                if (reply is { IsNull: false }) { got++; if (!before) late++; }
                else if (left == 1) kept++;
                else lost++;
                if (reply is { IsNull: true }) ended++;
            }
            log.AppendLine($"  [{clock.Elapsed.TotalSeconds:0.0} s] {(unblock ? "CLIENT UNBLOCK, then read the reply" : "close the socket")}: {Rounds} rounds, element read by us {got} ({late} of them after the cancel), still in the list {kept}, LOST {lost}, our client on the first line {firstLine} times{(unblock ? $", wait ended by the server {ended}" : "")}");
        }
    }

    /// <summary>The lost-element check hung twice on Redis 8 over TLS: does a BLPOP ever not arrive, or an id come back wrong?</summary>
    public static async Task StallAsync(Server s, StringBuilder log)
    {
        var clock = Stopwatch.StartNew();
        int rounds = 0, stalls = 0;
        var slowest = 0.0;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(w => Task.Run(async () =>
        {
            using var side = await Conn.OpenAsync(s, 5);
            while (clock.ElapsedMilliseconds < 45_000 && Volatile.Read(ref stalls) < 5 && Volatile.Read(ref rounds) < 3000) // each round leaves a port in TIME_WAIT
            {
                using var a = await Conn.OpenAsync(s, 5);
                var idReply = await a.CallAsync("CLIENT", "ID");
                using var cancel = new CancellationTokenSource();
                await a.SendAsync([["BLPOP", $"stall{w}", "0"]]);
                var read = a.In.ReadAsync(cancel.Token).AsTask();
                var waited = Stopwatch.StartNew();
                while (true)
                {
                    var list = (await side.CallAsync("CLIENT", "LIST", "ID", idReply.Integer.ToString())).Text;
                    if (list.Contains("cmd=blpop", StringComparison.Ordinal)) break;
                    if (waited.ElapsedMilliseconds < 3000) continue;
                    Interlocked.Increment(ref stalls);
                    lock (log) log.AppendLine($"  STALL in round {rounds}: CLIENT ID said {One(Out.Tty(idReply))}; hello id {string.Join(' ', a.Hello.Items!.Where(x => x.Type == ':').Select(x => x.Integer))}; our read {read.Status}; the server says {Cut(One(list), 420)}");
                    break;
                }
                lock (log) { rounds++; slowest = Math.Max(slowest, waited.Elapsed.TotalMilliseconds); }
                cancel.Cancel();
                a.Abort();
                try { await read; } catch (Exception) { }
            }
        })));
        log.AppendLine($"  {rounds} rounds in {clock.Elapsed.TotalSeconds:0} s, stalls {stalls}, slowest wait until the server showed the command {slowest:0} ms");
    }

    // ---- question 9
    public static async Task ScanAsync(Server s, StringBuilder log)
    {
        using var c = await Conn.OpenAsync(s, 6);
        if (s.Name.Contains("6.2", StringComparison.Ordinal)) await c.CallAsync("SELECT", "1"); // 1M keys are enough here
        else if ((await c.CallAsync("DBSIZE")).Integer < 10_000_000)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(100));
            var w = Stopwatch.StartNew();
            await c.SendAsync([["DEBUG", "POPULATE", "10000000", "key", "10"]], limit.Token);
            var r = await c.In.ReadAsync(limit.Token);
            log.AppendLine($"  10M keys by DEBUG POPULATE: {r.Text} in {w.Elapsed.TotalSeconds:0.0} s");
        }
        log.AppendLine($"  {(await c.CallAsync("DBSIZE")).Integer} keys; memory {await DockerAsync("stats", "--no-stream", "--format", "{{.MemUsage}}", s.Container)}");
        using var pinger = await Conn.OpenAsync(s, 2);
        async Task<List<double>> Pings(Func<bool> more)
        {
            var t = new List<double>();
            while (more()) { var w = Stopwatch.StartNew(); await pinger.CallAsync("PING"); t.Add(w.Elapsed.TotalMilliseconds); }
            t.Sort();
            return t;
        }
        var until = Stopwatch.StartNew();
        var idle = await Pings(() => until.ElapsedMilliseconds < 2000);
        log.AppendLine($"  another client's PING, server idle: median {idle.At(.5):0.00}, p99 {idle.At(.99):0.00}, max {idle[^1]:0.00} ms");
        foreach (var count in new[] { "10", "100", "1000", "10000", "100000" })
        {
            var cursor = "0";
            long keys = 0, calls = 0;
            var w = Stopwatch.StartNew();
            var pings = Task.Run(() => Pings(() => w.ElapsedMilliseconds < 3000));
            while (w.ElapsedMilliseconds < 3000)
            {
                var r = await c.CallAsync("SCAN", cursor, "MATCH", "*nosuchkey*", "COUNT", count);
                cursor = r.Items![0].Text;
                calls++;
                keys += long.Parse(count);
                // a cursor of "0" starts again: the walk is what is measured
            }
            var took = w.Elapsed.TotalSeconds;
            var p = await pings;
            log.AppendLine($"  SCAN COUNT {count,-6} rare pattern, 3 s: {calls / took:0} calls/s, about {keys / took / 1e6:0.00}M keys/s, so 300 ms look at about {keys / took * .3 / 1000:0}K keys; PING median {p.At(.5):0.00}, p99 {p.At(.99):0.00}, max {p[^1]:0.00} ms");
        }
        // The browser's first page: 1,000 keys and their types.
        foreach (var count in new[] { "100", "1000" })
        {
            var pages = new List<double>();
            for (var i = 0; i < 10; i++)
            {
                var w = Stopwatch.StartNew();
                var cursor = "0";
                var keys = new List<string>();
                do
                {
                    var r = await c.CallAsync("SCAN", cursor, "COUNT", count);
                    cursor = r.Items![0].Text;
                    keys.AddRange(r.Items[1].Items!.Select(k => k.Text));
                } while (keys.Count < 1000 && cursor != "0");
                await c.SendAsync(keys.Select(k => new[] { "TYPE", k }));
                foreach (var _ in keys) await c.In.ReadAsync(CancellationToken.None);
                pages.Add(w.Elapsed.TotalMilliseconds);
            }
            pages.Sort();
            log.AppendLine($"  a page of 1,000 keys with types, COUNT {count}: median {pages.At(.5):0.0} ms, max {pages[^1]:0.0} ms");
        }
    }
}
