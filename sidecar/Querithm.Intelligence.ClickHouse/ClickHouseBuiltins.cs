using System.Collections.Concurrent;
using System.Text;
using Querithm.Contract;

namespace Querithm.Intelligence.ClickHouse;

/// <summary>One row of the server's <c>system.functions</c>, the columns it has (older servers lack the documentation ones: "").</summary>
public sealed record ClickHouseFunctionRow(
    string Name, bool IsAggregate, bool CaseInsensitive, string AliasTo, string Syntax, string Arguments, string ReturnedValue, string Description);

/// <summary>
/// Phase D5: ClickHouse's built-in functions for tier-2 signature help, read from the server itself (<c>system.functions</c>)
/// instead of a bundled list — the set changes with every release. The provider reads them once per server version and
/// sidecar process (<see cref="Store"/>, keyed by the snapshot's <see cref="SchemaSnapshot.ServerVersion"/>), during a
/// metadata refresh, never when a session opens; completion only looks them up (<see cref="For"/>). Without them (not read
/// yet, the read failed or was refused) completion simply has no built-ins.
/// <para>
/// Each overload in <c>syntax</c> (one per line, <c>name(a, b[, c])</c>) becomes one routine in the shape of
/// <c>PgCompletionRules.BuiltinRoutines</c>: schema "", each parameter's text as its name (an optional one in brackets),
/// the description, aggregate marker and returned value as <see cref="SnapObject.ReturnType"/>. An alias takes its target's
/// overloads. A case-insensitive function is also listed in upper and lower case (names compare exactly in ClickHouse's rules,
/// so <c>COUNT(</c> finds it). Bounded: at most <see cref="MaxFunctions"/> rows, three overloads each, short texts.
/// </para>
/// </summary>
public static class ClickHouseBuiltins
{
    /// <summary>Rows read at most (26.8 has about 1 900).</summary>
    public const int MaxFunctions = 6000;
    /// <summary>Server versions kept at most: a sidecar talks to a few; a version past this is not cached (completion goes without).</summary>
    public const int MaxVersions = 16;
    /// <summary>After a failed read, how long a refresh waits before trying the same version again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    const int MaxOverloads = 3;
    const int MaxParams = 24;
    const int MaxParamText = 80;
    const int MaxDoc = 600;

    static readonly ConcurrentDictionary<string, IReadOnlyList<SnapObject>> ByVersion = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, DateTime> FailedAt = new(StringComparer.Ordinal);

    /// <summary>The built-ins of <paramref name="serverVersion"/> (as the snapshot names it), or null when not read.</summary>
    public static IReadOnlyList<SnapObject>? For(string? serverVersion) =>
        serverVersion != null && ByVersion.TryGetValue(serverVersion, out var list) ? list : null;

    /// <summary>Whether a refresh should read them for <paramref name="serverVersion"/>: not cached, and no failure in the last <see cref="RetryAfter"/>.</summary>
    public static bool Wanted(string serverVersion, DateTime utcNow) =>
        !ByVersion.ContainsKey(serverVersion) && ByVersion.Count < MaxVersions
        && !(FailedAt.TryGetValue(serverVersion, out var at) && utcNow - at < RetryAfter);

    /// <summary>Keeps the routines read for <paramref name="serverVersion"/> (the first read wins; nothing past <see cref="MaxVersions"/>).</summary>
    public static void Store(string serverVersion, IReadOnlyList<SnapObject> routines)
    {
        if (ByVersion.Count >= MaxVersions) return;
        ByVersion.TryAdd(serverVersion, routines);
        FailedAt.TryRemove(serverVersion, out _);
    }

    /// <summary>A read that failed: not tried again for <see cref="RetryAfter"/>.</summary>
    public static void Failed(string serverVersion, DateTime utcNow)
    {
        if (FailedAt.Count >= 4 * MaxVersions) FailedAt.Clear(); // bounded: at worst a version is asked again sooner
        FailedAt[serverVersion] = utcNow;
    }

    /// <summary>Tests: forgets every version.</summary>
    internal static void Reset()
    {
        ByVersion.Clear();
        FailedAt.Clear();
    }

    /// <summary>The routines of <paramref name="rows"/> (see the class).</summary>
    public static IReadOnlyList<SnapObject> Parse(IEnumerable<ClickHouseFunctionRow> rows)
    {
        var all = rows.Take(MaxFunctions).Where(r => r.Name.Length is > 0 and <= 128).ToList();
        var byName = new Dictionary<string, ClickHouseFunctionRow>(StringComparer.Ordinal);
        foreach (var r in all) byName.TryAdd(r.Name, r);
        var list = new List<SnapObject>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in all)
        {
            if (!names.Add(r.Name)) continue;
            var source = r.AliasTo.Length > 0 && r.Syntax.Length == 0 && byName.TryGetValue(r.AliasTo, out var target) ? target : r;
            var overloads = Overloads(source);
            var doc = Doc(source, r.AliasTo.Length > 0 ? r.AliasTo : null);
            var spellings = new List<string> { r.Name };
            if (r.CaseInsensitive)
            {
                foreach (var s in new[] { r.Name.ToUpperInvariant(), r.Name.ToLowerInvariant() })
                    if (!spellings.Contains(s) && !byName.ContainsKey(s)) spellings.Add(s);
            }
            foreach (var spelling in spellings)
                foreach (var ps in overloads)
                    list.Add(new SnapObject
                    {
                        Schema = "", Name = spelling, Kind = ObjectKind.Func, ReturnType = doc,
                        Params = ps.Select((p, i) => new SnapParam { Name = p, Type = "", Ordinal = i + 1 }).ToArray(),
                    });
        }
        return list;
    }

    /// <summary>The parameter lists of each overload line of <c>syntax</c> that calls the function; "…" when the server gives none.</summary>
    internal static List<string[]> Overloads(ClickHouseFunctionRow r)
    {
        var result = new List<string[]>();
        foreach (var raw in r.Syntax.Split('\n'))
        {
            var line = raw.Trim().Trim('`').Trim();
            if (!line.StartsWith(r.Name, StringComparison.OrdinalIgnoreCase)) continue;
            var open = r.Name.Length;
            while (open < line.Length && line[open] == ' ') open++;
            if (open >= line.Length || line[open] != '(') continue;
            var ps = Parameters(line, open);
            if (ps == null || result.Any(x => x.SequenceEqual(ps))) continue;
            result.Add(ps);
            if (result.Count == MaxOverloads) break;
        }
        if (result.Count == 0) result.Add(["…"]);
        return result;
    }

    /// <summary>
    /// <c>(value, INTERVAL x unit[, origin[, time_zone]])</c> → value, INTERVAL x unit, [origin], [time_zone]: split on the
    /// commas outside parentheses; a parameter that starts inside brackets is optional. Null when the parentheses never close.
    /// </summary>
    internal static string[]? Parameters(string line, int open)
    {
        var ps = new List<string>();
        var sb = new StringBuilder();
        int paren = 0, optional = 0;
        var startsOptional = false;
        void Flush()
        {
            var text = sb.ToString().Trim();
            sb.Clear();
            if (text.Length == 0 || ps.Count >= MaxParams) return;
            if (text.Length > MaxParamText) text = text[..MaxParamText] + "…";
            ps.Add(startsOptional ? "[" + text + "]" : text);
        }
        for (var i = open + 1; i < line.Length; i++)
        {
            var ch = line[i];
            if (paren == 0 && ch == ')')
            {
                Flush();
                return [.. ps];
            }
            if (paren == 0 && ch == '[') { optional++; continue; }
            if (paren == 0 && ch == ']') { optional = Math.Max(0, optional - 1); continue; }
            if (paren == 0 && ch == ',') { Flush(); continue; }
            if (ch == '(') paren++;
            else if (ch == ')') paren--;
            if (sb.Length == 0 && char.IsWhiteSpace(ch)) continue;
            if (sb.Length == 0) startsOptional = optional > 0;
            sb.Append(ch);
        }
        return null;
    }

    /// <summary>The first paragraph of the description, the returned value and the arguments, as plain short text.</summary>
    static string Doc(ClickHouseFunctionRow r, string? aliasOf)
    {
        var parts = new List<string>();
        if (aliasOf != null) parts.Add($"Alias of {aliasOf}.");
        if (r.IsAggregate) parts.Add("Aggregate function.");
        var description = Plain(FirstParagraph(r.Description));
        if (description.Length > 0) parts.Add(description);
        var returns = Plain(r.ReturnedValue);
        if (returns.Length > 0) parts.Add("Returns: " + returns);
        var args = Plain(r.Arguments);
        if (args.Length > 0) parts.Add("Arguments: " + args);
        var doc = string.Join(" ", parts);
        return doc.Length > MaxDoc ? doc[..MaxDoc] + "…" : doc;
    }

    static string FirstParagraph(string text)
    {
        var t = text.Trim();
        var end = t.IndexOf("\n\n", StringComparison.Ordinal);
        return end > 0 ? t[..end] : t;
    }

    /// <summary>Markdown links <c>[`String`](/reference/…)</c> as their text, no backticks, whitespace collapsed (documentation text, not SQL).</summary>
    internal static string Plain(string markdown)
    {
        var sb = new StringBuilder(Math.Min(markdown.Length, 2 * MaxDoc));
        for (var i = 0; i < markdown.Length && sb.Length < 2 * MaxDoc; i++)
        {
            var ch = markdown[i];
            if (ch == '[')
            {
                var close = markdown.IndexOf(']', i + 1);
                if (close > i && close + 1 < markdown.Length && markdown[close + 1] == '(')
                {
                    var end = markdown.IndexOf(')', close + 2);
                    if (end > close)
                    {
                        sb.Append(markdown, i + 1, close - i - 1);
                        i = end;
                        continue;
                    }
                }
            }
            sb.Append(ch);
        }
        var text = sb.Replace("`", "").ToString();
        var collapsed = new StringBuilder(text.Length);
        var space = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) { space = collapsed.Length > 0; continue; }
            if (space) collapsed.Append(' ');
            space = false;
            collapsed.Append(ch);
        }
        return collapsed.ToString();
    }
}
