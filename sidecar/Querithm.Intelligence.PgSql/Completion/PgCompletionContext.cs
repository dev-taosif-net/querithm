namespace Querithm.Intelligence.PgSql.Completion;

/// <summary>
/// Where the cursor is: the outer script or a dollar-quoted body (nested bodies too), the statement around it, and the
/// word being typed. Null when the cursor is inside a string, comment or a dollar-quoted literal that is not code.
/// </summary>
sealed class PgCompletionContext
{
    public required PgDocument Doc { get; init; }
    /// <summary>The code tokens of the region the cursor is in (only a body's are read: the whole script's are never needed).</summary>
    public List<Tok> Code => _code ??= Doc.CodeOf(_region);
    List<Tok>? _code;
    List<PgToken> _region = [];
    public bool InBody { get; init; }
    /// <summary>In a body: the tokens of the CREATE FUNCTION / PROCEDURE / DO statement that holds it.</summary>
    public List<Tok> Header { get; init; } = [];
    /// <summary>The statement around the cursor (all of it: a FROM after the cursor counts).</summary>
    public required List<Tok> Statement { get; init; }
    /// <summary>The statement's tokens before the word being typed.</summary>
    public required List<Tok> Before { get; init; }
    /// <summary>
    /// A routine written as one statement (MySQL / MariaDB stored programs, SQLite triggers: no dollar-quoted body) whose
    /// BEGIN … END holds the cursor: the whole routine, while <see cref="Statement"/> is the statement inside it (completion
    /// audit M12). Empty elsewhere.
    /// </summary>
    public List<Tok> Routine { get; init; } = [];
    /// <summary>
    /// Where a dialect cuts a unit into statements (Oracle's PL/SQL units, <see cref="PgCompletionRules.StartsUnit"/>): the
    /// unit's code from its first statement through the one at the cursor. Empty when the statement is a unit of its own.
    /// </summary>
    public List<Tok> Unit { get; init; } = [];
    public required int WordStart { get; init; }
    public string Prefix { get; init; } = "";

    static readonly HashSet<string> BodyBoundary = new(["BEGIN", "DECLARE", "LOOP", "THEN", "ELSE", "ELSIF", "ELSEIF", "EXCEPTION"], StringComparer.OrdinalIgnoreCase);

    public static PgCompletionContext? At(PgDocument doc, int offset)
    {
        var raw = doc.Raw;
        List<PgToken>? outerRaw = null;
        PgToken? dollar = null;
        while (true)
        {
            var i = Containing(raw, offset);
            if (i < 0) break;
            var t = raw[i];
            var inside = offset > t.Offset && (offset < t.Offset + t.Length || (offset == t.Offset + t.Length && Open(t)));
            if (!inside) break;
            if (t.Kind == PgTokenKind.DollarString)
            {
                if (offset <= t.Offset + PgDocument.TagLength(t) || !PgDocument.IsBody(raw, i)) return null;
                outerRaw = raw;
                dollar = t;
                raw = doc.Body(t);
                continue;
            }
            if (t.Kind is PgTokenKind.String or PgTokenKind.Comment) return null;
            break;
        }
        // The word being typed: the token starting before the cursor and reaching it (tokens never overlap). Converting the
        // whole script's tokens to find it cost a 1 MB script about 8 % of each request (§14 #5f).
        var at = Containing(raw, offset);
        var word = at >= 0 && offset <= raw[at].Offset + raw[at].Length && raw[at].Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent ? raw[at] : (PgToken?)null;
        var wordStart = word?.Offset ?? offset;
        var prefix = word is { } w ? doc.Text[w.Offset..offset].Trim('"') : "";
        var index = -1;
        var statement = dollar == null ? OuterStatement(doc, wordStart, out index) : BodyStatement(doc.CodeOf(raw), wordStart);
        var header = dollar is { } d && outerRaw != null
            ? (ReferenceEquals(outerRaw, doc.Raw) ? OuterStatement(doc, d.Offset, out _) : BodyStatement(doc.CodeOf(outerRaw), d.Offset)).Where(x => x.Offset != d.Offset).ToList()
            : [];
        List<Tok> routine = [];
        if (dollar == null && !PgCompletionRules.Current.DollarBodiesAreCode && IsRoutine(statement) && statement.Any(t => t.Is("BEGIN") && t.End <= wordStart))
        {
            // The routine with its ';' (OuterStatement drops them): they end its DECLAREs and the statements inside it
            // (review 2026-12-02: without them DECLARE a INT; DECLARE b INT read as one entry, and BodyStatement merged
            // the statements before the cursor into the one at it).
            routine = index >= 0 ? PgDocument.Code(doc.Statements[index]) : statement;
            statement = BodyStatement(routine, wordStart);
        }
        return new PgCompletionContext
        {
            Doc = doc, _region = raw, InBody = dollar != null, Header = header, Statement = statement, Routine = routine,
            Unit = dollar == null && index >= 0 ? UnitOf(doc, index) : [],
            Before = statement.Where(x => x.End <= wordStart && x.Offset < wordStart).ToList(), WordStart = wordStart, Prefix = prefix,
        };
    }

    /// <summary>An unterminated string, quoted name or block comment, or a line comment, still holds the end of the text.</summary>
    static bool Open(PgToken t) => t.Kind switch
    {
        PgTokenKind.Comment => t.Text.StartsWith("--", StringComparison.Ordinal) || !t.Text.EndsWith("*/", StringComparison.Ordinal),
        PgTokenKind.String => PgCompletionRules.Current.StringOpen?.Invoke(t) ?? (t.Text.Length < 2 || !t.Text.EndsWith('\'') || t.Text.Length == 2 && t.Text[0] != '\''),
        PgTokenKind.DollarString => !PgDocument.Terminated(t),
        _ => false,
    };

    /// <summary>The last token starting before <paramref name="offset"/>.</summary>
    static int Containing(List<PgToken> raw, int offset)
    {
        int lo = 0, hi = raw.Count - 1, found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (raw[mid].Offset < offset) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found;
    }

    /// <summary>CREATE [OR REPLACE] [DEFINER = …] PROCEDURE | FUNCTION | TRIGGER | EVENT …: a routine written as one statement.</summary>
    internal static bool IsRoutine(List<Tok> s)
    {
        if (s.Count < 3 || !s[0].Is("CREATE")) return false;
        for (var i = 1; i < Math.Min(s.Count, 16); i++)
        {
            if (s[i].Is("PROCEDURE") || s[i].Is("FUNCTION") || s[i].Is("TRIGGER") || s[i].Is("EVENT")) return true;
            if (s[i].IsP("(") || s[i].Is("TABLE") || s[i].Is("VIEW") || s[i].Is("INDEX")) return false;
        }
        return false;
    }

    /// <summary>The code of the unit statement <paramref name="index"/> belongs to, from its first statement through it.</summary>
    static List<Tok> UnitOf(PgDocument doc, int index)
    {
        var first = index;
        while (first > 0 && !doc.StartsUnit(first)) first--;
        if (first == index) return [];
        var list = new List<Tok>();
        // Without the zero-length ';' a dialect adds where it cut the unit (Oracle, after each block word): the unit reads
        // as it was written.
        for (var k = first; k <= index; k++) list.AddRange(PgDocument.Code(doc.Statements[k]).Where(t => t.Length > 0));
        return list;
    }

    static List<Tok> OuterStatement(PgDocument doc, int offset, out int index)
    {
        List<PgToken>? pick = null;
        index = -1;
        var k = -1;
        foreach (var s in doc.Statements)
        {
            k++;
            var first = s.FirstOrDefault(t => !t.IsTrivia);
            if (first.Text == null) continue;
            if (pick == null || first.Offset < offset) { pick = s; index = k; }
            else break;
        }
        var code = PgDocument.Code(pick ?? []);
        // A ';' right before the cursor ends that statement: a new one starts here.
        return code.Count > 0 && code[^1].IsP(";") && code[^1].End <= offset ? [] : code.Where(t => !t.IsP(";")).ToList();
    }

    /// <summary>
    /// The statement around <paramref name="offset"/> inside a PL/pgSQL body: between ';' and block words (BEGIN, LOOP,
    /// THEN, …) at the top level; a CASE … END expression keeps its THEN / ELSE.
    /// </summary>
    public static List<Tok> BodyStatement(List<Tok> code, int offset)
    {
        int start = 0, end = code.Count, depth = 0, caseDepth = 0;
        for (var i = 0; i < code.Count; i++)
        {
            var t = code[i];
            if (t.IsP("(")) { depth++; continue; }
            if (t.IsP(")")) { depth = Math.Max(0, depth - 1); continue; }
            if (depth > 0) continue;
            if (t.Is("CASE")) caseDepth++;
            else if (t.Is("END") && caseDepth > 0 && !(i + 1 < code.Count && (code[i + 1].Is("IF") || code[i + 1].Is("LOOP")))) caseDepth--;
            var boundary = t.IsP(";") || (caseDepth == 0 && t.Kind == PgTokenKind.Word && BodyBoundary.Contains(t.Text)) || t.IsP(">>");
            if (t.IsP(";")) caseDepth = 0;
            if (!boundary) continue;
            if (t.End <= offset) start = i + 1;
            else { end = i; break; }
        }
        return code.GetRange(start, Math.Max(0, end - start));
    }
}
