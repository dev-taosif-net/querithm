using static Querithm.Providers.Postgres.PostgresScripter;

namespace Querithm.Tests;

/// <summary>
/// External review 2026-12-03 item 5: a PostgreSQL domain scripted as CREATE. CREATE DOMAIN takes no NOT VALID, so a CHECK
/// added NOT VALID follows as ALTER DOMAIN … ADD CONSTRAINT … NOT VALID; a named NOT NULL (PostgreSQL 17 keeps it in
/// pg_constraint) keeps its name. The server side runs in <c>PgMetadataDepthIntegrationTests</c> (QUERITHM_IT=1).
/// </summary>
public class PgDomainScriptTests
{
    [Fact]
    public void Validated_constraints_go_into_CREATE_DOMAIN_as_before()
    {
        // PostgreSQL 16: no NOT NULL row, typnotnull says it.
        Assert.Equal("CREATE DOMAIN public.money AS numeric(12,2) DEFAULT 0 NOT NULL\n    CONSTRAINT money_pos CHECK ((VALUE >= (0)::numeric));",
            DomainScript("public.money", "numeric(12,2)", "0", notNull: true, [new("money_pos", false, true, "CHECK ((VALUE >= (0)::numeric))")]));
        Assert.Equal("CREATE DOMAIN s.d AS text;", DomainScript("s.d", "text", null, notNull: false, []));
    }

    [Fact]
    public void A_NOT_VALID_check_is_added_after_the_CREATE_with_ALTER_DOMAIN()
    {
        var sql = DomainScript("public.qty", "integer", null, notNull: false,
        [
            new("qty_max", false, true, "CHECK ((VALUE < 1000))"),
            new("Qty pos", false, false, "CHECK ((VALUE > 0))"),
        ]);
        Assert.Equal(
            "CREATE DOMAIN public.qty AS integer\n    CONSTRAINT qty_max CHECK ((VALUE < 1000));\n"
            + "ALTER DOMAIN public.qty ADD CONSTRAINT \"Qty pos\" CHECK ((VALUE > 0)) NOT VALID;", sql);
        Assert.DoesNotContain("NOT VALID\n", sql.Split(';')[0]); // never inside the CREATE
    }

    [Fact]
    public void A_named_NOT_NULL_keeps_its_name_and_is_written_once()
    {
        // PostgreSQL 17+: the NOT NULL is a pg_constraint row and typnotnull is set as well.
        Assert.Equal("CREATE DOMAIN public.code AS text\n    CONSTRAINT code_required NOT NULL\n    CONSTRAINT code_len CHECK ((length(VALUE) = 3));",
            DomainScript("public.code", "text", null, notNull: true,
            [
                new("code_required", true, true, "NOT NULL"),
                new("code_len", false, true, "CHECK ((length(VALUE) = 3))"),
            ]));
    }
}
