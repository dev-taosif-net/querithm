using Querithm.Contract;

namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>
/// The proof read last. A result asks for its statement's twice, once for the refusal and once for its columns, with the same
/// text and snapshot; another tab's between them costs one more reading, nothing else.
/// </summary>
public sealed class LastProof<T> where T : class
{
    sealed record Entry(string Text, SchemaSnapshot? Snapshot, string? More, T Proof);
    volatile Entry? _last;

    public T Get(string text, SchemaSnapshot? snapshot, string? more, Func<T> read)
    {
        if (_last is { } e && ReferenceEquals(e.Snapshot, snapshot) && e.More == more && e.Text == text) return e.Proof;
        var proof = read();
        _last = new Entry(text, snapshot, more, proof);
        return proof;
    }
}
