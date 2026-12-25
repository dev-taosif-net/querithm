using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;

namespace Querithm.Tests.Security;

/// <summary>
/// The masking of <see cref="SecretRedactionTests"/> against the clock: a text made to be slow costs one pass. Run alone, like
/// every test with a time limit: beside the other tests, one second of work took 5 to 53 s (2026-12-25). In the run that was
/// measured (5 s), the garbage collector's stops of the whole process were 3.3 s of it.
/// </summary>
[Collection("timing")]
public class SecretRedactionTimingTests
{
    /// <summary>A message and a secret of one repeated character: one pass, not one per place.</summary>
    [Fact]
    public async Task A_repeated_character_is_masked_in_one_pass()
    {
        var redaction = new Redaction("", [new string('a', 10_000), new string('a', 20_000) + "b"]);
        var masked = await Task.Run(() => redaction.Mask(new string('a', 1_000_000) + " end")).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        Assert.Equal("*** end", masked);
    }

    /// <summary>100,000 values without commas are one run to the redactor, and each of them is a secret: every string once, not once per string before it.</summary>
    [Fact]
    public async Task A_long_secret_list_without_commas_is_masked_in_one_pass()
    {
        var cql = "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (" + string.Concat(Enumerable.Range(0, 100_000).Select(i => $"'pw{i}'\n")) + ")";
        var text = await Task.Run(() => new CassandraLanguageService().RedactSecrets(cql).Text).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(20)));
        Assert.DoesNotContain("pw", text, StringComparison.Ordinal);
    }

    [Theory, MemberData(nameof(SecretRedactionTests.Engines), MemberType = typeof(SecretRedactionTests))]
    public async Task Thousands_of_INSERTs_without_a_semicolon_are_masked_in_one_pass(Engine engine)
    {
        foreach (var line in new[] { "INSERT INTO users (id, password) SELECT 1, 'pw-one'\n", "INSERT INTO users (id, password) SELECT 1, ('pw-one'\n", "INSERT INTO users (id, password) VALUES (1, 'pw-one'\n",
            "REPLACE t (id, password) VALUES (1, 'pw-one'\n", "REPLACE t (id, password) SELECT 1, ('pw-one'\n", "INSERT (id, password) VALUES (1, 'pw-one'\n" })
        {
            var text = string.Concat(Enumerable.Repeat(line, 20_000));
            var r = await Task.Run(() => SecretRedactionTests.Languages[engine].RedactSecrets(text)).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(20))); // took minutes: each list was read to the end of the text
            Assert.DoesNotContain("pw-one", r.Text, StringComparison.Ordinal);
        }
    }

    /// <summary>A name in a value that names a secret again, twenty thousand times: nothing is read twice.</summary>
    [Theory, MemberData(nameof(SecretRedactionTests.Engines), MemberType = typeof(SecretRedactionTests))]
    public async Task What_repeats_itself_is_masked_in_one_pass(Engine engine)
    {
        var slow = new List<string>();
        foreach (var unit in new[] { "pwd.", "password IN (", "password = f(", "password = (SELECT ", "password = CASE WHEN ", "password = CASE WHEN 1 THEN ", "CASE WHEN 1 THEN ", "@pwd (", "@pwd a ", "password DEFAULT ", "password = 'x' + ", "encrypt('x', ", "SELECT encrypt(", "'x' AS password, ", "('x', ", "sp_addlogin 'x', ", "sp_addlogin 'x' + f(", "password = CASE WHEN 1 THEN (SELECT ", "'x' = password = ", "INSERT INTO t (password) WITH (", "password = ['x', ", "password = CASE THEN(1)+", "THEN(1)+", "_password 'x' + ", "SELECT REPLACE(password, a, b) FROM t UNION ", "SELECT INSERT(password, a, b, c) FROM t UNION ", "password = f((SELECT " })
        {
            var text = "UPDATE t SET password = " + string.Concat(Enumerable.Repeat(unit, 20_000));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await Task.Run(() => SecretRedactionTests.Languages[engine].RedactSecrets(text)).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(60)));
            if (watch.Elapsed > TestTime.Of(TimeSpan.FromSeconds(10))) slow.Add($"{unit} {watch.Elapsed.TotalSeconds:F1} s");
        }
        Assert.Empty(slow);
    }
}
