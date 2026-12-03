using Querithm.Contract;

namespace Querithm.Tests.Integration;

/// <summary>
/// Completion audit Phase 1 item 7 (metadata depth) against the MySQL 8.4, MySQL 9.7 and MariaDB 11.8 fixtures
/// (QUERITHM_IT=1): table, column and routine descriptions, indexes in the snapshot, and a changed description seen by
/// an incremental refresh.
/// </summary>
public sealed class MySqlMetadataDepthTests
{
    static async Task Ok(MySqlIntegrationTests.Host h, string sid, string sql)
    {
        var (done, _, id) = await MySqlIntegrationTests.Run(h, sid, sql);
        Assert.True(done.State == ExecState.Done, string.Join("\n", h.Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id).Select(m => m.Message)) + done.Error?.Message + "\n" + sql);
    }

    static async Task<SchemaSnapshot> RefreshAsync(MySqlIntegrationTests.Host h, Profile p, string db, bool full)
    {
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = db, Full = full });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, db);
        return h.Services.Metadata.Store.Load(p.Id, db);
    }

    [IntegrationTheory]
    [MemberData(nameof(MySqlIntegrationTests.Products), MemberType = typeof(MySqlIntegrationTests))]
    public async Task Descriptions_and_indexes_reach_the_snapshot_and_a_changed_one_is_read_again(string product)
    {
        var (h, p, sid) = await MySqlIntegrationTests.OpenAsync(product);
        await using var _ = h;
        var db = p.DatabaseDefault!;
        await Ok(h, sid, """
            DROP TABLE IF EXISTS q_d_orders; DROP VIEW IF EXISTS q_d_v; DROP FUNCTION IF EXISTS q_d_f;
            CREATE TABLE q_d_orders (id INT PRIMARY KEY, code VARCHAR(10) NOT NULL COMMENT 'Customer-facing code', amount DECIMAL(12,2), UNIQUE KEY q_d_code (code))
              COMMENT = 'One row per order';
            CREATE VIEW q_d_v AS SELECT id FROM q_d_orders;
            CREATE FUNCTION q_d_f(n INT) RETURNS INT DETERMINISTIC COMMENT 'Returns n' RETURN n;
            """);
        var snap = await RefreshAsync(h, p, db, full: true);
        var orders = snap.Objects.Single(o => o.Name == "q_d_orders");
        Assert.Equal("One row per order", orders.Comment);
        Assert.Equal("Customer-facing code", orders.Columns!.Single(c => c.Name == "code").Comment);
        Assert.Null(orders.Columns!.Single(c => c.Name == "amount").Comment);
        Assert.True(orders.Indexes![0].IsPrimary);
        Assert.Contains(orders.Indexes, i => i.Name == "q_d_code" && i.IsUnique && i.Columns.SequenceEqual(["code"]));
        Assert.Null(snap.Objects.Single(o => o.Name == "q_d_v").Comment); // a view's TABLE_COMMENT is the word VIEW
        Assert.Equal("Returns n", snap.Objects.Single(o => o.Name == "q_d_f").Comment);

        await Ok(h, sid, "ALTER TABLE q_d_orders COMMENT = 'Changed'");
        snap = await RefreshAsync(h, p, db, full: false);
        Assert.Equal("Changed", snap.Objects.Single(o => o.Name == "q_d_orders").Comment);
        await Ok(h, sid, "ALTER TABLE q_d_orders MODIFY amount DECIMAL(12,2) COMMENT 'Gross'");
        snap = await RefreshAsync(h, p, db, full: false);
        Assert.Equal("Gross", snap.Objects.Single(o => o.Name == "q_d_orders").Columns!.Single(c => c.Name == "amount").Comment);
    }
}
