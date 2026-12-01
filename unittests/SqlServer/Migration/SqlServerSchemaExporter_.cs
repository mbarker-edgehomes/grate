using Dapper;
using grate;
using grate.SqlServer.Infrastructure;
using Microsoft.Data.SqlClient;
using SqlServer.TestInfrastructure;
using TestCommon.TestInfrastructure;

namespace SqlServer.Migration;

[Collection(nameof(SqlServerGrateTestContext))]
public class SqlServerSchemaExporter_(SqlServerGrateTestContext context, ITestOutputHelper output)
{
    [Fact]
    public async Task Round_trip_recreates_tables_views_procedures_and_related_objects()
    {
        var source = "e" + Guid.NewGuid().ToString("N");
        var destination = "e" + Guid.NewGuid().ToString("N");
        var scriptPath = Path.Combine(Path.GetTempPath(), source + ".sql");
        var emptyPath = Path.Combine(Path.GetTempPath(), destination + "-empty.sql");
        var salesPath = Path.Combine(Path.GetTempPath(), source + "-sales.sql");
        var missingPath = Path.Combine(Path.GetTempPath(), source + "-missing.sql");
        string? script = null;
        var cancellation = TestContext.Current.CancellationToken;

        try
        {
            await CreateDatabase(source);
            await CreateDatabase(destination);
            var sourceConnection = context.External.ConnectionString(source);
            var destinationConnection = context.External.ConnectionString(destination);
            await ExecuteBatches(sourceConnection, SampleSchema);

            var empty = await Run("export-schema", "--connectionstring", destinationConnection, "--output", emptyPath);
            Assert.True(empty.Exit == 0, empty.Error);
            var emptyScript = await File.ReadAllTextAsync(emptyPath, cancellation);
            Assert.DoesNotContain("CREATE TABLE", emptyScript, StringComparison.Ordinal);
            Assert.Contains("Exported by grate", emptyScript, StringComparison.Ordinal);

            var exported = await Run("export-schema", "--connectionstring", sourceConnection, "--output", scriptPath);
            Assert.True(exported.Exit == 0, exported.Error);
            script = await File.ReadAllTextAsync(scriptPath, cancellation);
            var plusOne = script.IndexOf("FUNCTION dbo.plus_one", StringComparison.OrdinalIgnoreCase);
            var addTwo = script.IndexOf("FUNCTION dbo.add_two", StringComparison.OrdinalIgnoreCase);
            Assert.True(plusOne >= 0 && addTwo > plusOne, "add_two must be scripted after plus_one.");
            Assert.Contains("CREATE TABLE [dbo].[customer]", script, StringComparison.Ordinal);
            Assert.Contains("IDENTITY(1, 1)", script, StringComparison.Ordinal);
            Assert.Contains("COLLATE Latin1_General_BIN2", script, StringComparison.Ordinal);
            Assert.Contains("ON DELETE CASCADE", script, StringComparison.Ordinal);
            Assert.Contains("SYSTEM_VERSIONING", script, StringComparison.Ordinal);
            Assert.DoesNotContain("CREATE TABLE [dbo].[employee_history]", script, StringComparison.Ordinal);

            await ExecuteBatches(destinationConnection, script);

            Assert.Equal(1, await Scalar<int>(destinationConnection, "SELECT CONVERT(int, IDENT_SEED('dbo.customer'))"));
            Assert.Equal(1, await Scalar<int>(destinationConnection, "SELECT CONVERT(int, IDENT_INCR('dbo.customer'))"));
            Assert.Equal("Latin1_General_BIN2", await Scalar<string>(destinationConnection, """
                SELECT c.collation_name
                FROM sys.columns AS c
                INNER JOIN sys.tables AS t ON t.object_id = c.object_id
                WHERE t.name = N'customer' AND c.name = N'note'
                """));
            Assert.Equal(await Scalar<string>(destinationConnection, "SELECT collation_name FROM sys.databases WHERE database_id = DB_ID()"),
                await Scalar<string>(destinationConnection, """
                    SELECT c.collation_name
                    FROM sys.columns AS c
                    INNER JOIN sys.tables AS t ON t.object_id = c.object_id
                    WHERE t.name = N'customer' AND c.name = N'name'
                    """));
            Assert.Equal(10, await Scalar<int>(destinationConnection, "SELECT CONVERT(int, start_value) FROM sys.sequences WHERE name = N'order_seq'"));
            Assert.Equal(5, await Scalar<int>(destinationConnection, "SELECT CONVERT(int, increment) FROM sys.sequences WHERE name = N'order_seq'"));
            Assert.True(await Scalar<bool>(destinationConnection, "SELECT is_cached FROM sys.sequences WHERE name = N'order_seq'"));
            Assert.Equal(12, await Scalar<int>(destinationConnection, """
                SELECT t.max_length
                FROM sys.types AS t
                INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
                WHERE s.name = N'sales' AND t.name = N'order_code'
                """));
            Assert.Equal(1, await Scalar<int>(destinationConnection, """
                SELECT COUNT(*)
                FROM sys.indexes AS i
                INNER JOIN sys.table_types AS tt ON tt.type_table_object_id = i.object_id
                INNER JOIN sys.schemas AS s ON s.schema_id = tt.schema_id
                WHERE s.name = N'sales' AND tt.name = N'line_item' AND i.is_primary_key = 1
                """));
            Assert.Equal(1, await Scalar<int>(destinationConnection, "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_customer_name' AND has_filter = 1"));
            Assert.Equal(1, await Scalar<int>(destinationConnection, "SELECT COUNT(*) FROM sys.indexes WHERE name = N'IX_customer_names'"));
            Assert.Equal("CASCADE", await Scalar<string>(destinationConnection, "SELECT delete_referential_action_desc FROM sys.foreign_keys WHERE name = N'FK_order_customer'"));
            Assert.True(await Scalar<bool>(destinationConnection, """
                SELECT cc.is_persisted
                FROM sys.computed_columns AS cc
                INNER JOIN sys.tables AS t ON t.object_id = cc.object_id
                INNER JOIN sys.schemas AS s ON s.schema_id = t.schema_id
                WHERE s.name = N'sales' AND t.name = N'order' AND cc.name = N'total'
                """));
            Assert.Equal(1, await Scalar<int>(destinationConnection, "SELECT COUNT(*) FROM sys.check_constraints WHERE name = N'CK_order_qty'"));
            Assert.Equal(2, await Scalar<int>(destinationConnection, "SELECT temporal_type FROM sys.tables WHERE name = N'employee'"));
            Assert.Equal(1, await Scalar<int>(destinationConnection, "SELECT COUNT(*) FROM sys.tables WHERE name = N'employee_history'"));
            Assert.Equal(1, await Scalar<int>(destinationConnection, """
                SELECT COUNT(*)
                FROM sys.views AS v
                INNER JOIN sys.schemas AS s ON s.schema_id = v.schema_id
                WHERE s.name = N'sales' AND v.name = N'aaa'
                """));
            Assert.Equal(1, await Scalar<int>(destinationConnection, """
                SELECT COUNT(*)
                FROM sys.procedures AS p
                INNER JOIN sys.schemas AS s ON s.schema_id = p.schema_id
                WHERE s.name = N'sales' AND p.name = N'get_customer'
                """));
            Assert.Equal(1, await Scalar<int>(destinationConnection, "SELECT COUNT(*) FROM sys.objects WHERE name = N'add_two' AND type = 'FN'"));
            Assert.Equal(1, await Scalar<int>(destinationConnection, "SELECT COUNT(*) FROM sys.triggers WHERE name = N'tr_order'"));
            Assert.Contains("order", await Scalar<string>(destinationConnection, "SELECT base_object_name FROM sys.synonyms WHERE name = N'orders'"), StringComparison.OrdinalIgnoreCase);

            var sales = await Run(
                "export-schema",
                "--connectionstring", sourceConnection,
                "--output", salesPath,
                "--schema", "sales");
            Assert.True(sales.Exit == 0, sales.Error);
            var salesScript = await File.ReadAllTextAsync(salesPath, cancellation);
            Assert.Contains("CREATE SCHEMA [sales]", salesScript, StringComparison.Ordinal);
            Assert.Contains("get_customer", salesScript, StringComparison.Ordinal);
            Assert.DoesNotContain("CREATE TABLE [dbo].[customer]", salesScript, StringComparison.Ordinal);
            Assert.DoesNotContain("FUNCTION dbo.add_two", salesScript, StringComparison.OrdinalIgnoreCase);

            var missing = await Run(
                "export-schema",
                "--connectionstring", sourceConnection,
                "--output", missingPath,
                "--schema", "missing");
            Assert.True(missing.Exit == 0, missing.Error);
            var missingScript = await File.ReadAllTextAsync(missingPath, cancellation);
            Assert.DoesNotContain("CREATE TABLE", missingScript, StringComparison.Ordinal);
            Assert.DoesNotContain("CREATE SCHEMA", missingScript, StringComparison.Ordinal);
        }
        catch
        {
            if (script is not null)
            {
                output.WriteLine(script);
            }

            throw;
        }
        finally
        {
            await TryDrop(source);
            await TryDrop(destination);
            TryDelete(scriptPath);
            TryDelete(emptyPath);
            TryDelete(salesPath);
            TryDelete(missingPath);
        }
    }

    private async Task CreateDatabase(string name)
    {
        using var admin = context.External.CreateAdminDbConnection();
        await admin.ExecuteAsync(context.Syntax.CreateDatabase(name, null));
    }

    private async Task TryDrop(string name)
    {
        try
        {
            await context.DropDatabase(name);
        }
        catch (Exception exception)
        {
            output.WriteLine($"Dropping {name} failed: {exception.Message}");
        }
    }

    private static async Task ExecuteBatches(string connectionString, string script)
    {
        var splitter = new SqlServerStatementSplitter();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var batch in splitter.Split(script))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            command.CommandTimeout = 120;
            try
            {
                await command.ExecuteNonQueryAsync();
            }
            catch (SqlException exception)
            {
                throw new InvalidOperationException(
                    $"Batch failed: {exception.Message}{Environment.NewLine}{batch}",
                    exception);
            }
        }
    }

    private static async Task<T> Scalar<T>(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        return (await connection.ExecuteScalarAsync<T>(sql))!;
    }

    private static async Task<(int Exit, string Error)> Run(params string[] arguments)
    {
        var error = new StringWriter();
        var previousOut = Console.Out;
        var previousError = Console.Error;
        Console.SetOut(TextWriter.Null);
        Console.SetError(error);
        try
        {
            return (await Program.Main(arguments), error.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    private const string SampleSchema =
        """
        CREATE SCHEMA sales;
        GO
        CREATE SEQUENCE sales.order_seq AS int START WITH 10 INCREMENT BY 5;
        GO
        CREATE TYPE sales.order_code FROM varchar(12) NULL;
        GO
        CREATE TYPE sales.line_item AS TABLE
        (
            sku varchar(20) NOT NULL,
            qty int NOT NULL,
            PRIMARY KEY (sku)
        );
        GO
        CREATE TABLE dbo.customer
        (
            id int IDENTITY(1,1) NOT NULL,
            name nvarchar(100) NOT NULL,
            code sales.order_code NULL,
            note nvarchar(20) COLLATE Latin1_General_BIN2 NULL,
            created datetime2(3) NOT NULL CONSTRAINT DF_customer_created DEFAULT (SYSUTCDATETIME()),
            active bit NOT NULL CONSTRAINT DF_customer_active DEFAULT (1),
            CONSTRAINT PK_customer PRIMARY KEY CLUSTERED (id),
            CONSTRAINT UQ_customer_code UNIQUE (code),
            CONSTRAINT CK_customer_name CHECK (LEN(name) > 0)
        );
        GO
        CREATE UNIQUE INDEX UX_customer_name ON dbo.customer(name) WHERE name <> N'';
        GO
        CREATE TABLE sales.[order]
        (
            id int NOT NULL CONSTRAINT DF_order_id DEFAULT (NEXT VALUE FOR sales.order_seq),
            customer_id int NOT NULL,
            qty int NOT NULL,
            price decimal(10,2) NOT NULL,
            total AS (qty * price) PERSISTED,
            CONSTRAINT PK_order PRIMARY KEY CLUSTERED (id),
            CONSTRAINT CK_order_qty CHECK (qty > 0),
            CONSTRAINT FK_order_customer FOREIGN KEY (customer_id) REFERENCES dbo.customer (id) ON DELETE CASCADE
        );
        GO
        CREATE TABLE dbo.employee
        (
            id int NOT NULL CONSTRAINT PK_employee PRIMARY KEY,
            name nvarchar(50) NOT NULL,
            valid_from datetime2 GENERATED ALWAYS AS ROW START NOT NULL,
            valid_to datetime2 GENERATED ALWAYS AS ROW END NOT NULL,
            PERIOD FOR SYSTEM_TIME (valid_from, valid_to)
        ) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.employee_history));
        GO
        SET NUMERIC_ROUNDABORT OFF;
        GO
        SET ANSI_NULLS, ANSI_PADDING, ANSI_WARNINGS, CONCAT_NULL_YIELDS_NULL, ARITHABORT, QUOTED_IDENTIFIER ON;
        GO
        CREATE VIEW dbo.customer_names
        WITH SCHEMABINDING
        AS
        SELECT id, name
        FROM dbo.customer;
        GO
        CREATE UNIQUE CLUSTERED INDEX IX_customer_names ON dbo.customer_names(id);
        GO
        CREATE VIEW sales.aaa
        AS
        SELECT id, name
        FROM dbo.customer_names;
        GO
        CREATE FUNCTION dbo.plus_one(@n int)
        RETURNS int
        AS
        BEGIN
            RETURN @n + 1;
        END;
        GO
        CREATE FUNCTION dbo.add_two(@n int)
        RETURNS int
        AS
        BEGIN
            RETURN dbo.plus_one(dbo.plus_one(@n));
        END;
        GO
        CREATE PROCEDURE sales.get_customer
            @id int
        AS
        BEGIN
            SET NOCOUNT ON;
            SELECT name FROM dbo.customer WHERE id = @id;
        END;
        GO
        CREATE TRIGGER sales.tr_order
        ON sales.[order]
        AFTER INSERT
        AS
        BEGIN
            SET NOCOUNT ON;
        END;
        GO
        CREATE SYNONYM dbo.orders FOR sales.[order];
        GO
        """;
}
