#if ALL_DATABASES || SQLSERVER_ONLY
using System.CommandLine;
using System.Text;
using grate.SqlServer.Migration;
using Microsoft.Data.SqlClient;

namespace grate.Commands;

internal sealed class ExportSchemaCommand : Command
{
    public ExportSchemaCommand() : base("export-schema", "Script a SQL Server database as T-SQL CREATE statements.")
    {
        var connectionString = new Option<string>("--connectionstring", "-c", "-cs", "--connstring")
        {
            Description = "SQL Server connection string for the database to script.",
            Required = true
        };
        var output = new Option<string?>("--output")
        {
            Description = "File that receives the script. Omit to write the script to standard output."
        };
        var schema = new Option<string[]>("--schema")
        {
            Description = "User schema to include. Repeat to include more than one. Omit to export every user schema.",
            Arity = ArgumentArity.ZeroOrMore
        };
        var accessToken = new Option<string?>("--accesstoken")
        {
            Description = "Access token to be used for logging in to SQL Server / Azure SQL Database."
        };
        var managedSchema = new Option<string[]>("--managedschema")
        {
            Description = "Schema to include. Repeat for each schema. Combined with --schema. Omit both to export every user schema.",
            Arity = ArgumentArity.ZeroOrMore
        };

        Options.Add(connectionString);
        Options.Add(output);
        Options.Add(schema);
        Options.Add(managedSchema);
        Options.Add(accessToken);

        SetAction(async (result, cancellationToken) =>
        {
            var selected = (result.GetValue(schema) ?? [])
                .Concat(result.GetValue(managedSchema) ?? [])
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var token = result.GetValue(accessToken);
            var options = selected.Length > 0 || !string.IsNullOrWhiteSpace(token)
                ? new SqlServerSchemaExportOptions
                {
                    Schemas = selected.Length > 0 ? selected : null,
                    AccessToken = string.IsNullOrWhiteSpace(token) ? null : token
                }
                : null;
            var destination = result.GetValue(output);

            try
            {
                if (string.IsNullOrWhiteSpace(destination))
                {
                    await SqlServerSchemaExporter.ExportAsync(
                        result.GetValue(connectionString)!,
                        result.InvocationConfiguration.Output,
                        options,
                        cancellationToken);
                    return 0;
                }

                await using var stream = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.Read);
                await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                await SqlServerSchemaExporter.ExportAsync(
                    result.GetValue(connectionString)!,
                    writer,
                    options,
                    cancellationToken);
                return 0;
            }
            catch (Exception error) when (error is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or InvalidOperationException
                or SqlException)
            {
                result.InvocationConfiguration.Error.WriteLine($"Schema export failed: {error.Message}");
                return 1;
            }
        });
    }
}
#endif
