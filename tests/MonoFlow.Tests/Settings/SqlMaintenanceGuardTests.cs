using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed class SqlMaintenanceGuardTests
{
    [Fact]
    public void Splits_multiple_statements_and_ignores_semicolons_in_strings_and_comments()
    {
        var statements = SqlMaintenanceGuard.Parse("""
            UPDATE roles SET name='a;b' WHERE id='x';
            -- ; inside a line comment
            /* ; inside a /* nested */ block comment */
            DELETE FROM roles WHERE id='y';
            """);
        Assert.Equal(2, statements.Count);
        Assert.Equal(SqlMaintenanceKind.Update, statements[0].Kind);
        Assert.Equal("roles", statements[0].Table);
        Assert.Equal(SqlMaintenanceKind.Delete, statements[1].Kind);
        Assert.Equal("roles", statements[1].Table);
    }

    [Fact]
    public void Dollar_quoted_bodies_are_not_split()
    {
        var statements = SqlMaintenanceGuard.Parse("UPDATE roles SET name=$tag$a;b$tag$ WHERE id='x'; DELETE FROM roles WHERE id='y'");
        Assert.Equal(2, statements.Count);
        Assert.Contains("$tag$a;b$tag$", statements[0].Sql);
    }

    [Fact]
    public void Requires_a_top_level_where_for_every_statement()
    {
        var missing = Assert.Throws<RuleViolation>(() => SqlMaintenanceGuard.Parse("UPDATE roles SET name='x';"));
        Assert.Equal("sql_where_required", missing.Code);
        var subquery = Assert.Throws<RuleViolation>(() => SqlMaintenanceGuard.Parse("UPDATE roles SET name=(SELECT name FROM roles WHERE id='x')"));
        Assert.Equal("sql_where_required", subquery.Code);
        var literal = Assert.Throws<RuleViolation>(() => SqlMaintenanceGuard.Parse("UPDATE roles SET name='WHERE x'"));
        Assert.Equal("sql_where_required", literal.Code);
    }

    [Fact]
    public void Allows_other_statements_and_ignores_transaction_control()
    {
        var statements = SqlMaintenanceGuard.Parse("""
            begin;
            SET CONSTRAINTS shipment_items_order_product_fk DEFERRED;
            SELECT * FROM roles WHERE id='x';
            INSERT INTO roles(id) VALUES('z');
            UPDATE roles SET name='x' WHERE id='y';
            COMMIT;
            """);
        Assert.Equal(4, statements.Count);
        Assert.Equal(SqlMaintenanceKind.Other, statements[0].Kind);
        Assert.Equal("", statements[0].Table);
        Assert.Equal(SqlMaintenanceKind.Other, statements[1].Kind);
        Assert.Equal(SqlMaintenanceKind.Other, statements[2].Kind);
        Assert.Equal(SqlMaintenanceKind.Update, statements[3].Kind);
        Assert.Equal("roles", statements[3].Table);
        Assert.Equal([1, 2, 3, 4], statements.Select(x => x.Index));
    }

    [Fact]
    public void Other_statements_do_not_require_a_where()
    {
        Assert.Equal(SqlMaintenanceKind.Other, Assert.Single(SqlMaintenanceGuard.Parse("TRUNCATE roles")).Kind);
        Assert.Equal(SqlMaintenanceKind.Other, Assert.Single(SqlMaintenanceGuard.Parse("DO $$ BEGIN NULL; END $$")).Kind);
    }

    [Fact]
    public void Extracts_qualified_only_and_quoted_tables()
    {
        Assert.Equal("public.roles", SqlMaintenanceGuard.Parse("UPDATE public.roles SET name='x' WHERE id='y'")[0].Table);
        Assert.Equal("roles", SqlMaintenanceGuard.Parse("UPDATE ONLY roles SET name='x' WHERE id='y'")[0].Table);
        Assert.Equal("roles", SqlMaintenanceGuard.Parse("DELETE FROM ONLY roles WHERE id='y'")[0].Table);
        Assert.Equal("roles", SqlMaintenanceGuard.Parse("UPDATE \"roles\" SET name='x' WHERE id='y'")[0].Table);
    }

    [Fact]
    public void Ignores_empty_and_comment_only_segments()
    {
        var statements = SqlMaintenanceGuard.Parse("-- only a comment\n;;\nUPDATE roles SET name='x' WHERE id='y';;");
        Assert.Single(statements);
        Assert.Equal(1, statements[0].Index);
        var empty = Assert.Throws<RuleViolation>(() => SqlMaintenanceGuard.Parse("-- only a comment"));
        Assert.Equal("sql_empty", empty.Code);
    }

    [Fact]
    public void Rejects_unclosed_strings_and_comments()
    {
        var text = Assert.Throws<RuleViolation>(() => SqlMaintenanceGuard.Parse("UPDATE roles SET name='x WHERE id=y"));
        Assert.Equal("sql_unclosed", text.Code);
        var comment = Assert.Throws<RuleViolation>(() => SqlMaintenanceGuard.Parse("/* open UPDATE roles SET name='x' WHERE id='y'"));
        Assert.Equal("sql_unclosed", comment.Code);
    }

    [Fact]
    public void Handles_escape_strings_and_windows_paths()
    {
        var escaped = SqlMaintenanceGuard.Parse("UPDATE roles SET name=E'a\\'b' WHERE id='x'");
        Assert.Single(escaped);
        var path = SqlMaintenanceGuard.Parse("UPDATE roles SET name='C:\\' WHERE id='x'");
        Assert.Single(path);
    }
}
