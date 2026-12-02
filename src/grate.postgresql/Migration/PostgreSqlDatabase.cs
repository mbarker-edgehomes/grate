using System.Data.Common;
using grate.Configuration;
using grate.Exceptions;
using grate.Infrastructure;
using grate.Infrastructure.Npgsql;
using grate.Migration;
using grate.postgresql.Infrastructure;
using grate.PostgreSql.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;
namespace grate.PostgreSql.Migration;

public record PostgreSqlDatabase : AnsiSqlDatabase
{
    public override string MasterDatabaseName => "postgres";
    public override string DatabaseType => Type;
    public PostgreSqlDatabase(ILogger<PostgreSqlDatabase> logger)
        : base(logger, Syntax)
    { }

    public static string Type => "postgresql";
    public static ISyntax Syntax { get; } = new PostgreSqlSyntax();

    public override bool SupportsDdlTransactions => true;
    public override bool SupportsSchemas => true;

    public override async Task<IReadOnlyList<string>> ListUserSchemas()
    {
        return await QueryStrings(
            """
            SELECT nspname
            FROM pg_namespace
            WHERE nspname <> 'information_schema'
              AND nspname NOT LIKE 'pg_%'
            ORDER BY nspname
            """);
    }
    protected override DbConnection GetSqlConnection(string? connectionString) => new NpgsqlConnection(connectionString);

    public override Task RestoreDatabase(string backupPath)
    {
        throw new NotImplementedException("Restoring a database from file is not currently supported for  Postgresql.");
    }

    public override IEnumerable<string> GetStatements(string sql)
        => ReflectionNpgsqlQueryParser.Split(sql);


    protected override Task<string?> ReadObjectDefinition(SqlObjectReference reference)
    {
        var name = reference.ResolvedName(SqlIdentifierCasing.Lower);
        var schema = reference.ResolvedSchema(SqlIdentifierCasing.Lower);
        var sql = reference.Kind switch
        {
            SqlObjectKind.View => """
                SELECT pg_get_viewdef(c.oid, true)
                FROM pg_class AS c
                INNER JOIN pg_namespace AS n ON n.oid = c.relnamespace
                WHERE c.relkind = 'v'
                  AND c.relname = @name
                  AND n.nspname = COALESCE(@schema, current_schema())
                """,
            SqlObjectKind.Procedure => FunctionDefinitionSql("p"),
            SqlObjectKind.Function => FunctionDefinitionSql("f"),
            SqlObjectKind.Trigger => """
                SELECT pg_get_triggerdef(t.oid, true)
                FROM pg_trigger AS t
                INNER JOIN pg_class AS c ON c.oid = t.tgrelid
                INNER JOIN pg_namespace AS n ON n.oid = c.relnamespace
                WHERE NOT t.tgisinternal
                  AND t.tgname = @name
                  AND n.nspname = COALESCE(@schema, current_schema())
                ORDER BY c.relname, t.oid
                """,
            _ => null
        };

        if (sql is null)
        {
            return Task.FromResult<string?>(null);
        }

        return ReadText(sql, new { name, schema });
    }

    private static string FunctionDefinitionSql(string prokind) => $"""
        SELECT pg_get_functiondef(p.oid)
        FROM pg_proc AS p
        INNER JOIN pg_namespace AS n ON n.oid = p.pronamespace
        WHERE p.proname = @name
          AND n.nspname = COALESCE(@schema, current_schema())
          AND p.prokind = '{prokind}'
        ORDER BY pg_get_function_identity_arguments(p.oid)
        """;

    public override void ThrowScriptFailed(MigrationsFolder folder, string file, string? scriptText, Exception exception)
    {
        throw new PostgreSqlScriptFailed(folder, file, scriptText, exception);
    }
}
