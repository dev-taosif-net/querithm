using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Querithm.Contract;

namespace Querithm.Intelligence.Checks;

/// <summary>
/// What lang.check found in each statement of a document's last request, so that a keystroke checks the statement it is in and
/// not the 200,000 characters around it again. A statement's answer depends on its text, the schema and what the rest of the
/// script does to names (<see cref="Context"/>): with another schema or context nothing is taken from here. A text is kept
/// as a hash of 128 bits, never as itself, and only the statements of the last request are.
/// </summary>
public sealed class CheckCache
{
    /// <summary>One statement's warnings, at offsets from its start; <paramref name="Closed"/>: it ends with its separator; <paramref name="Nearest"/>: nearest names were looked for.</summary>
    public sealed record Kept(IReadOnlyList<(int Start, int End, Diagnostic Diagnostic)> Found, bool Closed, bool Nearest = false);

    const int MaxDocuments = 64;
    static readonly ConcurrentDictionary<string, CheckCache> Documents = new(StringComparer.Ordinal);

    readonly SchemaSnapshot _snapshot;
    readonly Dictionary<UInt128, Kept> _next = [];
    Dictionary<UInt128, Kept> _known;
    readonly string _docId;
    /// <summary>The answer this request began from; let go of when it is saved, or every answer would hold the one before it.</summary>
    CheckCache? _before;
    /// <summary>Statements kept of requests that were never answered in full.</summary>
    const int MaxPartial = 50_000;

    public string Context { get; }

    CheckCache(string docId, SchemaSnapshot snapshot, string context, CheckCache? before)
    {
        (_docId, _snapshot, Context, _before) = (docId, snapshot, context, before);
        _known = before != null && ReferenceEquals(before._snapshot, snapshot) && before.Context == context ? before._next : [];
    }

    /// <summary>For one request: it reads what the request before it left, and leaves its own statements (<see cref="Save"/>).</summary>
    public static CheckCache For(string docId, SchemaSnapshot snapshot, string context) =>
        new(docId, snapshot, context, Documents.GetValueOrDefault(docId));

    static UInt128 Key(ReadOnlySpan<char> statement, bool nearest, string? under)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(MemoryMarshal.AsBytes(statement), hash);
        var key = MemoryMarshal.Read<UInt128>(hash) ^ (nearest ? UInt128.One : UInt128.Zero);
        if (under == null) return key;
        SHA256.HashData(MemoryMarshal.AsBytes(under.AsSpan()), hash);
        return key ^ UInt128.RotateLeft(MemoryMarshal.Read<UInt128>(hash), 1);
    }

    /// <param name="nearest">Nearest names may be looked for: an answer without them is another one.</param>
    /// <param name="under">What else the answer depends on, besides the text and the cache's own context; null: nothing.</param>
    public Kept Get(ReadOnlySpan<char> statement, bool nearest, Func<Kept> read, string? under = null)
    {
        var key = Key(statement, nearest, under);
        if (_next.TryGetValue(key, out var kept)) return kept; // the same statement twice in the script
        if (!_known.TryGetValue(key, out kept)) kept = read();
        return _next[key] = kept;
    }

    /// <summary>
    /// The request was cancelled or ran out of time: what it did find is kept beside what was known, so that the next one goes on
    /// from there instead of doing the same work again. Not over a newer request's answer, nor for a document closed meanwhile.
    /// </summary>
    public void SavePartial()
    {
        if (_next.Count + _known.Count <= MaxPartial) foreach (var (key, kept) in _known) _next.TryAdd(key, kept);
        var before = Release();
        if (before != null) Documents.TryUpdate(_docId, this, before);
        else if (Documents.Count < MaxDocuments) Documents.TryAdd(_docId, this);
    }

    CheckCache? Release()
    {
        var before = _before;
        (_before, _known) = (null, []);
        return before;
    }

    /// <summary>The request was answered in full: the next one may take its statements.</summary>
    public void Save()
    {
        if (Documents.Count >= MaxDocuments && !Documents.ContainsKey(_docId)) Documents.Clear();
        Release();
        Documents[_docId] = this;
    }

    public static void Forget(string docId) => Documents.TryRemove(docId, out _);

    /// <summary>Tests: the statements kept for a document.</summary>
    internal static int Held(string docId) => Documents.TryGetValue(docId, out var d) ? d._next.Count : 0;
}
