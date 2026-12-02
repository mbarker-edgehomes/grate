using grate.Configuration;
using grate.Exceptions;
using grate.Migration;

namespace Basic_tests;

public class ManagedSchemaGuard_
{
    private static readonly string[] App = ["app"];

    [Theory]
    [InlineData("CREATE TABLE app.widget (id int)")]
    [InlineData("CREATE TABLE #widget (id int)")]
    [InlineData("CREATE OR ALTER VIEW app.widget AS SELECT * FROM vendor.widget")]
    [InlineData("SELECT * FROM vendor.widget")]
    [InlineData("INSERT INTO app.widget SELECT * FROM vendor.widget")]
    [InlineData("CREATE UNIQUE CLUSTERED INDEX ix ON app.widget (id)")]
    [InlineData("CREATE TRIGGER app.tr ON app.widget AFTER INSERT AS SELECT 1")]
    [InlineData("CREATE TABLE app.widget (id int REFERENCES app.other(id) ON DELETE CASCADE)")]
    [InlineData("GRANT SELECT ON TABLE app.widget TO app_user")]
    [InlineData("GRANT USAGE ON SCHEMA app TO app_user")]
    [InlineData("CREATE TRIGGER app.tr ON app.widget AFTER INSERT, UPDATE AS BEGIN SELECT 1; END")]
    [InlineData("MERGE INTO app.widget AS t USING app.src AS s ON t.id = s.id WHEN NOT MATCHED THEN INSERT (id) VALUES (1)")]
    [InlineData("INSERT IGNORE INTO app.widget (id) VALUES (1)")]
    [InlineData("TRUNCATE ONLY app.widget")]
    [InlineData("DROP INDEX app.idx")]
    [InlineData("ALTER TABLE app.widget RENAME TO widget2")]
    [InlineData("EXECUTE IMMEDIATE 'CREATE TABLE vendor.widget (id int)'")]
    [InlineData("# CREATE TABLE vendor.widget (id int)\nCREATE TABLE app.widget (id int)")]
    [InlineData("-- CREATE TABLE vendor.widget (id int)\nCREATE TABLE app.widget (id int)")]
    [InlineData("CREATE TABLE app.widget (note varchar(100))\n-- vendor.secret stays quoted\nSELECT 'CREATE TABLE vendor.widget'")]
    [InlineData("EXEC('CREATE TABLE vendor.widget (id int)')")]
    public void Allows_scripts_that_stay_inside_the_managed_schemas(string sql)
    {
        var error = Record.Exception(() => ManagedSchemaGuard.ThrowIfOutside("01.sql", sql, App));
        Assert.Null(error);
    }

    [Theory]
    [InlineData("CREATE TABLE vendor.widget (id int)")]
    [InlineData("CREATE TABLE [vendor].[widget] (id int)")]
    [InlineData("ALTER TABLE catalog.vendor.widget ADD note int")]
    [InlineData("DROP TABLE IF EXISTS vendor.widget")]
    [InlineData("INSERT INTO vendor.widget (id) VALUES (1)")]
    [InlineData("UPDATE vendor.widget SET id = 1")]
    [InlineData("DELETE FROM vendor.widget")]
    [InlineData("DELETE vendor.widget")]
    [InlineData("MERGE INTO vendor.widget AS t USING app.widget AS s ON t.id = s.id WHEN MATCHED THEN DELETE;")]
    [InlineData("TRUNCATE TABLE vendor.widget")]
    [InlineData("EXEC vendor.usp_change")]
    [InlineData("CREATE INDEX ix ON vendor.widget (id)")]
    [InlineData("CREATE TRIGGER tr ON vendor.widget AFTER INSERT AS SELECT 1")]
    [InlineData("CREATE TRIGGER app.tr ON vendor.widget AFTER INSERT AS SELECT 1")]
    [InlineData("CREATE SCHEMA vendor")]
    [InlineData("ALTER SCHEMA vendor TRANSFER app.widget")]
    [InlineData("GRANT SELECT ON vendor.widget TO reader")]
    [InlineData("REPLACE INTO vendor.widget VALUES (1)")]
    [InlineData("ALTER TABLE app.widget SET SCHEMA vendor")]
    [InlineData("ALTER TABLE app.part SWITCH TO vendor.staging")]
    [InlineData("RENAME TABLE app.widget TO vendor.widget")]
    [InlineData("ALTER TABLE app.widget RENAME TO vendor.widget")]
    [InlineData("CREATE UNLOGGED TABLE vendor.widget (id int)")]
    [InlineData("REFRESH MATERIALIZED VIEW vendor.widget")]
    [InlineData("CREATE POLICY p ON vendor.widget FOR SELECT USING (true)")]
    public void Rejects_changes_outside_the_managed_schemas(string sql)
    {
        var error = Assert.Throws<ManagedSchemaException>(() => ManagedSchemaGuard.ThrowIfOutside("01.sql", sql, App));
        Assert.Contains("vendor", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("01.sql", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CREATE TABLE widget (id int)")]
    [InlineData("INSERT INTO widget (id) VALUES (1)")]
    [InlineData("CREATE INDEX ix ON widget (id)")]
    [InlineData("CREATE TRIGGER tr ON app.widget AFTER INSERT AS SELECT 1")]
    public void Rejects_unqualified_changes(string sql)
    {
        var error = Assert.Throws<ManagedSchemaException>(() => ManagedSchemaGuard.ThrowIfOutside("01.sql", sql, App));
        Assert.Contains("unqualified", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Empty_managed_schema_list_keeps_the_previous_behavior()
    {
        var error = Record.Exception(() => ManagedSchemaGuard.ThrowIfOutside("01.sql", "DROP TABLE vendor.widget", []));
        Assert.Null(error);
    }

    [Fact]
    public void Matches_schema_names_without_case()
    {
        var error = Record.Exception(() => ManagedSchemaGuard.ThrowIfOutside("01.sql", "CREATE TABLE App.widget (id int)", ["app"]));
        Assert.Null(error);
    }

    [Fact]
    public void Refuses_to_drop_or_restore_the_whole_database()
    {
        var drop = Assert.Throws<ManagedSchemaException>(() => ManagedSchemaGuard.ThrowIfReplacesDatabase(new GrateConfiguration
        {
            ManagedSchemas = App,
            Drop = true
        }));
        Assert.Contains("drop", drop.Message, StringComparison.OrdinalIgnoreCase);

        var restore = Assert.Throws<ManagedSchemaException>(() => ManagedSchemaGuard.ThrowIfReplacesDatabase(new GrateConfiguration
        {
            ManagedSchemas = App,
            Restore = "copy.bak"
        }));
        Assert.Contains("restore", restore.Message, StringComparison.OrdinalIgnoreCase);

        var unrestricted = Record.Exception(() => ManagedSchemaGuard.ThrowIfReplacesDatabase(new GrateConfiguration { Drop = true, Restore = "copy.bak" }));
        Assert.Null(unrestricted);
    }
}
