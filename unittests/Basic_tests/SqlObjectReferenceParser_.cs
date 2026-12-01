using grate.Migration;

namespace Basic_tests;

public class SqlObjectReferenceParser_
{
    [Fact]
    public void Reads_a_schema_qualified_view()
    {
        var references = SqlObjectReferenceParser.Parse("CREATE OR ALTER VIEW [dbo].[grate_drift] AS SELECT 1 AS col");

        var reference = Assert.Single(references);
        Assert.Equal(SqlObjectKind.View, reference.Kind);
        Assert.Equal("dbo", reference.Schema);
        Assert.True(reference.SchemaQuoted);
        Assert.Equal("grate_drift", reference.Name);
        Assert.True(reference.NameQuoted);
    }

    [Fact]
    public void Reads_procedure_function_and_trigger_names()
    {
        const string sql = """
            CREATE OR REPLACE FUNCTION app.fn_one() RETURNS int AS $$ SELECT 1; $$ LANGUAGE sql;
            CREATE PROCEDURE app.usp_one AS SELECT 1;
            ALTER TRIGGER app.tr_one ON app.widget;
            """;

        var references = SqlObjectReferenceParser.Parse(sql);

        Assert.Equal(3, references.Count);
        Assert.Equal(SqlObjectKind.Function, references[0].Kind);
        Assert.Equal("fn_one", references[0].Name);
        Assert.Equal(SqlObjectKind.Procedure, references[1].Kind);
        Assert.Equal("usp_one", references[1].Name);
        Assert.Equal(SqlObjectKind.Trigger, references[2].Kind);
        Assert.Equal("tr_one", references[2].Name);
    }

    [Fact]
    public void Keeps_the_last_two_parts_of_a_three_part_name()
    {
        var references = SqlObjectReferenceParser.Parse("CREATE VIEW catalog.dbo.widget AS SELECT 1 AS col");

        var reference = Assert.Single(references);
        Assert.Equal("dbo", reference.Schema);
        Assert.Equal("widget", reference.Name);
        Assert.False(reference.NameQuoted);
    }

    [Fact]
    public void Reads_a_definer_procedure()
    {
        var references = SqlObjectReferenceParser.Parse(
            "CREATE DEFINER=`root`@`localhost` PROCEDURE `usp_Get` AS SELECT 1");

        var reference = Assert.Single(references);
        Assert.Equal(SqlObjectKind.Procedure, reference.Kind);
        Assert.Equal("usp_Get", reference.Name);
        Assert.True(reference.NameQuoted);
        Assert.Null(reference.Schema);
    }

    [Theory]
    [InlineData("CREATE OR REPLACE EDITIONABLE PROCEDURE app.usp_one AS BEGIN NULL; END;", SqlObjectKind.Procedure)]
    [InlineData("CREATE OR REPLACE FORCE NONEDITIONABLE VIEW app.usp_one AS SELECT 1 FROM DUAL", SqlObjectKind.View)]
    [InlineData("CREATE RECURSIVE VIEW app.usp_one (n) AS SELECT 1", SqlObjectKind.View)]
    [InlineData("CREATE CONSTRAINT TRIGGER usp_one AFTER INSERT ON app.t FOR EACH ROW EXECUTE FUNCTION f()", SqlObjectKind.Trigger)]
    [InlineData("CREATE AGGREGATE FUNCTION app.usp_one(x INT) RETURNS INT BEGIN RETURN 1; END", SqlObjectKind.Function)]
    public void Skips_provider_modifiers_before_the_object_kind(string sql, SqlObjectKind kind)
    {
        var reference = Assert.Single(SqlObjectReferenceParser.Parse(sql));
        Assert.Equal(kind, reference.Kind);
        Assert.Equal("usp_one", reference.Name);
    }

    [Fact]
    public void Ignores_comments_strings_and_unrelated_statements()
    {
        const string sql = """
            -- create view hidden as select 1
            /* create procedure hidden as select 1 */
            CREATE TABLE widget (id int);
            SELECT 'create view also_hidden as select 1';
            CREATE INDEX ix_widget ON widget(id);
            """;

        Assert.Empty(SqlObjectReferenceParser.Parse(sql));
    }

    [Fact]
    public void Ignores_a_create_statement_inside_a_dollar_quote()
    {
        const string sql = """
            CREATE FUNCTION app.fn_body() RETURNS int AS $$
            BEGIN
                EXECUTE 'create view should_not_match as select 1';
            END;
            $$ LANGUAGE plpgsql;
            """;

        var reference = Assert.Single(SqlObjectReferenceParser.Parse(sql));
        Assert.Equal(SqlObjectKind.Function, reference.Kind);
        Assert.Equal("fn_body", reference.Name);
    }

    [Fact]
    public void Returns_one_reference_when_the_same_object_is_created_and_altered()
    {
        const string sql = """
            CREATE PROC dbo.usp_widget AS SELECT 1
            GO
            ALTER PROC dbo.usp_widget AS SELECT 2
            """;

        var reference = Assert.Single(SqlObjectReferenceParser.Parse(sql));
        Assert.Equal(SqlObjectKind.Procedure, reference.Kind);
        Assert.Equal("usp_widget", reference.Name);
        Assert.Equal("dbo", reference.Schema);
    }

    [Theory]
    [InlineData(false, SqlIdentifierCasing.Lower, "GRATE_DRIFT", "grate_drift")]
    [InlineData(false, SqlIdentifierCasing.Upper, "grate_drift", "GRATE_DRIFT")]
    [InlineData(true, SqlIdentifierCasing.Lower, "Grate_Drift", "Grate_Drift")]
    [InlineData(false, SqlIdentifierCasing.Preserve, "Grate_Drift", "Grate_Drift")]
    public void Resolves_identifier_casing(bool quoted, SqlIdentifierCasing casing, string name, string expected)
    {
        Assert.Equal(expected, SqlObjectReference.Resolve(name, quoted, casing));
    }
}
