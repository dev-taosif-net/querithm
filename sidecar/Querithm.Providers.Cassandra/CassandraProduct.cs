using System.Globalization;

namespace Querithm.Providers.Cassandra;

/// <summary>
/// What answered: Apache Cassandra, or one of the products that speak its protocol and that no fixture of Querithm proves
/// (docs/plans/cassandra.md §2). Those connect with <see cref="Notice"/>.
/// </summary>
internal sealed record CassandraProduct(string Name, string Version)
{
    public const string Cassandra = "Apache Cassandra";

    public bool IsCassandra => Name == Cassandra;

    /// <summary>Major and minor version, or null when the server's text does not start with them.</summary>
    public (int Major, int Minor)? Number
    {
        get
        {
            var parts = Version.Split('.', '-');
            return parts.Length >= 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ? (major, minor) : null;
        }
    }

    public string? Notice => IsCassandra ? null : $"This server is {Name}. Querithm is tested with {Cassandra} only, so some things may not work here.";

    /// <summary>Why this server cannot be used, or null (O2: Cassandra 4.0 and later). Another product's version number says nothing about Cassandra's.</summary>
    public string? Refusal => IsCassandra && Number is { Major: < 4 } ? $"This server runs Cassandra {CassandraErrors.Shorten(Version, 40)}. Querithm connects to Cassandra 4.0 and later." : null;

    /// <summary>
    /// Told by what the product says of itself: the SUPPORTED reply, <c>system.local</c>'s columns, and the hosted services'
    /// host names. An unknown product that says nothing reads as Apache Cassandra.
    /// </summary>
    public static CassandraProduct Detect(string host, IReadOnlyDictionary<string, string[]> supported, IReadOnlyDictionary<string, string?> local)
    {
        var version = CassandraErrors.Shorten(local.GetValueOrDefault("release_version") ?? "", 100);
        host = host.TrimEnd('.');
        bool HostIn(string domain) => host.EndsWith(domain, StringComparison.OrdinalIgnoreCase);
        var name =
            supported.Keys.Any(k => k.StartsWith("SCYLLA_", StringComparison.OrdinalIgnoreCase)) ? "ScyllaDB"
            : (supported.TryGetValue("PRODUCT_TYPE", out var types) && types.Contains("DATASTAX_APOLLO", StringComparer.OrdinalIgnoreCase)) || HostIn(".astra.datastax.com") ? "DataStax Astra DB"
            : local.GetValueOrDefault("dse_version") is { Length: > 0 } ? "DataStax Enterprise"
            : local.GetValueOrDefault("cluster_name") == "Amazon Keyspaces" || (HostIn(".amazonaws.com") && host.StartsWith("cassandra", StringComparison.OrdinalIgnoreCase)) ? "Amazon Keyspaces"
            : HostIn(".cosmos.azure.com") ? "Azure Cosmos DB for Apache Cassandra"
            : Cassandra;
        return new(name, version);
    }
}
